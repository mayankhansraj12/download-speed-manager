// Checksums: reading what people copy, what servers say in headers, and hashing a file in one pass.
import { createHash } from "node:crypto";
import { open, stat } from "node:fs/promises";

// name, bytes, label. SHA-256 first: it is the one shown, and the fastest on processors with SHA instructions.
const KNOWN = [
  ["sha256", 32, "SHA-256"],
  ["sha512", 64, "SHA-512"],
  ["sha384", 48, "SHA-384"],
  ["sha1", 20, "SHA-1"],
  ["md5", 16, "MD5"],
];
export const SUPPORTED = "SHA-256, SHA-512, SHA-384, SHA-1 and MD5";
const BLOCK = 1024 * 1024;
const NOT_ONE = `That isn't a checksum this app can read. It reads ${SUPPORTED}, as the letters and digits a website shows.`;

const bytesOf = (algorithm) => KNOWN.find(([name]) => name === algorithm)?.[1];
export const labelOf = (algorithm) => KNOWN.find(([name]) => name === algorithm)?.[2] ?? algorithm.toUpperCase();
/** MD5 and SHA-1: a match shows the file arrived undamaged, not that nobody made a second file with the same value. */
export const isLegacy = (algorithm) => algorithm === "md5" || algorithm === "sha1";

/** "SHA-256", "sha2-256", "SHA256" give "sha256"; "SHA" gives "sha1", as in the Digest header. Null when unknown. */
export function algorithmName(token) {
  let name = String(token).trim().toLowerCase().replace(/[-_]/g, "");
  if (name === "sha") return "sha1";
  if (name.startsWith("sha2") && name.length > 6) name = `sha${name.slice(4)}`;
  return bytesOf(name) ? name : null;
}

const isHex = (text) => /^[0-9a-f]+$/i.test(text);

function fromBase64(algorithm, value) {
  if (value.length > 100 || !/^[A-Za-z0-9+/]+={0,2}$/.test(value)) return null;
  const bytes = Buffer.from(value, "base64");
  return bytes.length === bytesOf(algorithm) && bytes.toString("base64") === value ? `${algorithm}:${bytes.toString("hex")}` : null;
}

/** The saved form ("sha256:9f86…") or null. */
export function fromSaved(saved) {
  const [algorithm, hex, extra] = String(saved ?? "").split(":");
  return extra === undefined && bytesOf(algorithm) * 2 === hex?.length && /^[0-9a-f]+$/.test(hex) ? `${algorithm}:${hex}` : null;
}

function parseLine(line) {
  let s = line;
  let algorithm = null;
  const tagged = /^([A-Za-z0-9-]+)\s*\((.+)\)\s*=\s*([0-9A-Fa-f]+)$/.exec(s);
  const prefixed = /^([A-Za-z][A-Za-z0-9_]*(?:-[0-9]+)?)\s*[:=-]\s*(\S.*)$/.exec(s);
  const unsupported = (kind) => ({ problem: `This app can't check ${kind} checksums. It checks ${SUPPORTED}.` });
  if (tagged) {
    algorithm = algorithmName(tagged[1]);
    if (!algorithm) return unsupported(tagged[1]);
    s = tagged[3];
  } else if (prefixed) {
    const named = algorithmName(prefixed[1]);
    if (named) [algorithm, s] = [named, prefixed[2].trim()];
    else if (prefixed[1].length >= 3 && !isHex(prefixed[1]) && /^:?[0-9A-Za-z+/=]{16,}:?$/.test(prefixed[2])) return unsupported(prefixed[1]);
  }
  s = s.replace(/^:+|:+$/g, ""); // an HTTP digest's value stands between colons
  const word = /^[0-9A-Fa-f]{2}(?:[ :][0-9A-Fa-f]{2}){15,}$/.test(s) ? s.replace(/[ :]/g, "") : s.split(/[ \t]/, 1)[0];
  if (word && isHex(word)) {
    algorithm ??= KNOWN.find(([, bytes]) => bytes * 2 === word.length)?.[0] ?? null;
    if (algorithm && bytesOf(algorithm) * 2 === word.length) return { checksum: `${algorithm}:${word.toLowerCase()}` };
    const [label, length] = algorithm ? [labelOf(algorithm), bytesOf(algorithm) * 2] : ["SHA-256", 64];
    return { problem: `${label} checksums have ${length} letters and digits; this has ${word.length}. Copy all of it.` };
  }
  const decoded = algorithm ? fromBase64(algorithm, word) : null;
  return decoded ? { checksum: decoded } : { problem: NOT_ONE };
}

/**
 * Read a checksum the way people copy one: plain hex, with its kind ("sha256:9f86…", "SHA-256=…"), a line of a checksum
 * file ("9f86…  name.iso", "SHA256 (name.iso) = 9f86…"), hex in pairs, or base64 with its kind ("sha256-n4bQ…=").
 * Returns { checksum, problem }: the saved form or null, and why not (null for empty text).
 */
export function parseChecksum(text) {
  const lines = String(text ?? "").split("\n").map((l) => l.trim().replace(/^["'`]+|["'`]+$/g, "").trim()).filter(Boolean).slice(0, 8);
  if (!lines.length) return { checksum: null, problem: null };
  const found = new Set();
  let firstProblem = null;
  for (const line of lines) {
    const { checksum, problem } = line.length > 512 ? { problem: NOT_ONE } : parseLine(line);
    if (checksum) found.add(checksum);
    else firstProblem ??= problem;
  }
  if (found.size === 1) return { checksum: [...found][0], problem: null };
  return { checksum: null, problem: found.size > 1 ? "That is more than one checksum. Paste the one for this file." : firstProblem ?? NOT_ONE };
}

/**
 * The checksum a reply's headers give for the whole file, or null. Repr-Digest, Digest and x-goog-hash describe the whole
 * file also in a reply that carries one part; Content-Digest and Content-MD5 describe what the reply carries, so they
 * count only when that is the whole file (`whole`).
 */
export function fromHeaders(headers, whole) {
  const found = [];
  const take = (name) => {
    const value = headers[name];
    for (const item of String(Array.isArray(value) ? value.join(",") : value ?? "").split(",")) {
      const at = item.indexOf("=");
      const algorithm = at > 0 ? algorithmName(item.slice(0, at)) : null; // crc32c, unixsum and the like: null
      const sum = algorithm ? fromBase64(algorithm, item.slice(at + 1).trim().replace(/^[:"]+|[:"]+$/g, "")) : null;
      if (sum) found.push(sum);
    }
  };
  take("repr-digest");
  take("digest");
  take("x-goog-hash");
  if (whole) {
    take("content-digest");
    const md5 = headers["content-md5"] ? fromBase64("md5", String(headers["content-md5"]).trim()) : null;
    if (md5) found.push(md5);
  }
  const rank = (sum) => KNOWN.findIndex(([name]) => sum.startsWith(`${name}:`));
  return found.sort((a, b) => rank(a) - rank(b))[0] ?? null;
}

/** A file's size and time of last change: what tells whether it is still the file that was hashed. */
export async function fileStamp(path) {
  try {
    const s = await stat(path);
    return { size: s.size, mtimeMs: s.mtimeMs };
  } catch {
    return null;
  }
}

/**
 * The hashes of a file by algorithm, lower-case hex, in one pass of one megabyte at a time. Between two reads the event
 * loop runs, so transfers in the same process keep going. `onProgress(done, total)`; `signal` stops it with its reason.
 */
export async function hashFile(path, algorithms, { signal, onProgress, afterBlock } = {}) {
  const hashers = new Map([...new Set(algorithms)].map((a) => [a, createHash(a)]));
  const fh = await open(path, "r");
  try {
    const { size } = await fh.stat();
    const buffer = Buffer.allocUnsafe(BLOCK);
    let at = 0;
    onProgress?.(0, size);
    for (;;) {
      signal?.throwIfAborted();
      const { bytesRead } = await fh.read(buffer, 0, BLOCK, at);
      if (!bytesRead) break;
      const block = bytesRead === BLOCK ? buffer : buffer.subarray(0, bytesRead);
      for (const hasher of hashers.values()) hasher.update(block);
      at += bytesRead;
      onProgress?.(at, size);
      await afterBlock?.(at); // tests: slow the pass down
    }
    if (at !== size || (await fh.stat()).size !== size) throw new Error("The file changed while it was being checked.");
    return Object.fromEntries([...hashers].map(([a, h]) => [a, h.digest("hex")]));
  } finally {
    await fh.close();
  }
}

/** The value a digest would have if it described nothing, or only these bytes (a server that misreads the Digest header). */
export const digestOf = (algorithm, bytes) => createHash(algorithm).update(bytes).digest("hex");
