// Checksums: reading what people copy, what servers say in headers, and hashing a file in one pass.

// name, bytes, label. SHA-256 first: it is the one shown, and the fastest on processors with SHA instructions.
const KNOWN = [
  ["sha256", 32, "SHA-256"],
  ["sha512", 64, "SHA-512"],
  ["sha384", 48, "SHA-384"],
  ["sha1", 20, "SHA-1"],
  ["md5", 16, "MD5"],
];
export const SUPPORTED = "SHA-256, SHA-512, SHA-384, SHA-1 and MD5";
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
