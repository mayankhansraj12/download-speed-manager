// Minimal HTTP(S) client: redirects, idle timeouts, probing and file-name detection.
import dns from "node:dns";
import http from "node:http";
import https from "node:https";
import { posix, resolve } from "node:path";
import { VERSION } from "../version.js";
import { fromHeaders } from "./checksum.js";

// Try IPv4 addresses first; it is often the faster, more reliable route. IPv6 stays
// available as a fallback through Node's happy-eyeballs connect. DSM_IP_FAMILY=auto keeps OS order.
const PREFER_IPV4 = process.env.DSM_IP_FAMILY !== "auto";
const lookupIPv4First = (hostname, options, callback) =>
  dns.lookup(hostname, { ...options, order: "ipv4first", verbatim: false }, callback);

export const USER_AGENT = `Mozilla/5.0 (Windows NT 10.0; Win64; x64) DownloadSpeedManager/${VERSION}`;

// Keep-alive pools let segment workers reuse sockets when a segment is split or retried.
const agents = {
  "http:": new http.Agent({ keepAlive: true, maxSockets: 256 }),
  "https:": new https.Agent({ keepAlive: true, maxSockets: 256 }),
};

// Never forward these to a different origin after a redirect.
const CREDENTIAL_HEADERS = ["cookie", "authorization"];

export class HttpError extends Error {
  constructor(status, url) {
    super(`HTTP ${status} from ${new URL(url).host}`);
    this.status = status;
    this.retryable = status === 408 || status === 429 || status >= 500;
  }
}

/** A reply that can't be written at the requested offset of this file. */
export class RangeReplyError extends Error {
  constructor(message, total = null) {
    super(message);
    this.name = "RangeReplyError";
    this.total = total; // the size the reply claimed, when it disagreed with the expected one
    this.retryable = false; // the download asks the server whether the file changed instead
  }
}

/** False only when both sides have the same kind of validator and they differ. */
export function sameValidators(etag, lastModified, otherEtag, otherLastModified) {
  return (!etag || !otherEtag || etag === otherEtag) && (!lastModified || !otherLastModified || lastModified === otherLastModified);
}

/**
 * What the validators of two addresses say about each other: "differ" (a tag or a date both have is not the same),
 * "same" (a strong tag or a date both have is), or "none" (nothing in common to compare). Tags are compared weakly:
 * a CDN may turn "abc" into W/"abc" for the same file. sameValidators stays for one address asked again.
 */
export function compareValidators(etag, lastModified, otherEtag, otherLastModified) {
  const weak = (tag) => tag.startsWith("W/");
  const opaque = (tag) => (weak(tag) ? tag.slice(2) : tag);
  if (etag && otherEtag && opaque(etag) !== opaque(otherEtag)) return "differ";
  if (lastModified && otherLastModified && lastModified !== otherLastModified) return "differ";
  if (etag && otherEtag && !weak(etag) && !weak(otherEtag)) return "same"; // strong and equal
  if (lastModified && otherLastModified) return "same";
  return "none";
}

/** Throws a RangeReplyError unless the reply can be written at `from` of a file of `size` bytes. */
export function checkRange(res, from, { size, etag = null, lastModified = null }) {
  const status = res.statusCode ?? 0;
  const h = res.headers ?? {};
  if (status === 206 || status === 416) {
    const range = /^bytes\s+(?:(\d+)-(\d+)|\*)\/(\d+|\*)$/i.exec((h["content-range"] ?? "").trim());
    if (!range) throw new RangeReplyError("The server's reply didn't say which bytes it contains");
    const total = range[3] === "*" ? null : Number(range[3]);
    if (total !== null && total !== size) {
      throw new RangeReplyError(`The server sent a different file than expected (${total} bytes instead of ${size})`, total);
    }
    if (status === 416) throw new RangeReplyError("The server no longer has these bytes");
    const start = range[1] === undefined ? null : Number(range[1]);
    if (start !== from) throw new RangeReplyError(`Server sent bytes from ${start}, expected ${from}`);
    return;
  }
  if (status === 200) {
    const length = h["content-length"] === undefined ? null : Number(h["content-length"]);
    if (length !== null && length !== size) {
      throw new RangeReplyError(`The server sent a different file than expected (${length} bytes instead of ${size})`, length);
    }
    if (!sameValidators(etag, lastModified, h.etag ?? null, h["last-modified"] ?? null)) {
      throw new RangeReplyError("The server sent a different version of the file");
    }
    if (from > 0) throw new RangeReplyError("The server stopped honouring byte ranges");
    return;
  }
  throw new RangeReplyError(`Unexpected reply (HTTP ${status})`);
}

export function isRetryable(err) {
  if (err?.name === "AbortError") return false;
  if (err instanceof HttpError) return err.retryable;
  return err?.retryable ?? true; // socket resets, DNS hiccups and timeouts are worth retrying
}

// Codes that say this machine has no way out: no route, or names can't be resolved.
const NO_ROUTE = new Set(["ENETDOWN", "ENETUNREACH", "EHOSTUNREACH", "EADDRNOTAVAIL", "ENOTFOUND", "EAI_AGAIN"]);

/** The request got no usable HTTP reply: DNS, connect, reset, time-out, or a reply cut short. */
export function isTransport(err) {
  if (!err || err.name === "AbortError" || err.storage) return false;
  if (err instanceof HttpError || err instanceof RangeReplyError) return false;
  return (typeof err.code === "string" && !err.code.startsWith("ERR_")) || err.retryable === true;
}

/** The failure itself says this machine has no way out: no route, or names can't be resolved. */
export const isNoRoute = (err) => NO_ROUTE.has(err?.code);

/** A short, plain reason for an error. Network failures get words; everything else keeps its message. */
export function describe(err) {
  if (err instanceof HttpError || err instanceof RangeReplyError) return err.message;
  switch (err?.code) {
    case "ENOTFOUND":
    case "EAI_AGAIN":
      return "The server's name couldn't be found. Check the link and the internet connection.";
    case "ENETDOWN":
    case "ENETUNREACH":
    case "EHOSTUNREACH":
    case "EADDRNOTAVAIL":
      return "There is no network connection.";
    case "ECONNREFUSED":
      return "The server refused the connection.";
    case "ETIMEDOUT":
      return "The server didn't answer in time.";
    case "ECONNRESET":
    case "ECONNABORTED":
    case "EPIPE":
      return "The connection was closed before the download finished.";
    case "ENOSPC":
      return "The disk is full. Free up space, then resume.";
    case "EDQUOT":
      return "Your storage quota is used up. Free up space, then resume.";
    default:
      return err?.message ?? String(err);
  }
}

const lowerKeys = (headers) =>
  Object.fromEntries(
    Object.entries(headers ?? {})
      .filter(([, value]) => value !== undefined && value !== null && value !== "")
      .map(([key, value]) => [key.toLowerCase(), String(value)]),
  );

/**
 * Send a request and follow redirects. Resolves with the final IncomingMessage
 * (body not consumed); `res.finalUrl` holds the URL that produced it.
 * `credentialOrigin` is the origin the cookies and Authorization in `headers` were given for. It defaults to
 * the origin of `url`; a download that asks a redirect target directly passes the origin of its own address,
 * so the sign-in never goes to the target. Once a hop leaves that origin they are dropped for good.
 */
export function request(url, { method = "GET", headers = {}, maxRedirects = 10, timeoutMs = 30_000, signal, credentialOrigin, onRedirect } = {}) {
  return new Promise((resolve, reject) => {
    const home = credentialOrigin ?? new URL(url).origin;
    const forSite = (target, hdrs) => {
      if (new URL(target).origin === home) return hdrs;
      const rest = { ...hdrs };
      for (const name of CREDENTIAL_HEADERS) delete rest[name];
      return rest;
    };

    const visit = (current, redirectsLeft, hdrs) => {
      const target = new URL(current);
      const lib = target.protocol === "https:" ? https : target.protocol === "http:" ? http : null;
      if (!lib) return reject(new Error(`Unsupported protocol: ${target.protocol}`));

      const req = lib.request(target, {
        method,
        // identity encoding keeps byte offsets identical to the file on the server
        headers: { "user-agent": USER_AGENT, "accept-encoding": "identity", ...hdrs },
        agent: agents[target.protocol],
        lookup: PREFER_IPV4 ? lookupIPv4First : undefined,
        signal,
      });
      req.setTimeout(timeoutMs, () =>
        req.destroy(Object.assign(new Error(`No data for ${Math.round(timeoutMs / 1000)}s`), { retryable: true })),
      );
      req.once("error", reject);
      req.once("response", (res) => {
        const status = res.statusCode ?? 0;
        const location = res.headers.location;
        if ([301, 302, 303, 307, 308].includes(status) && location) {
          onRedirect?.(target, res.headers); // a redirector may say what the file should hash to (Metalink/HTTP)
          res.resume();
          if (redirectsLeft <= 0) return reject(new Error("Too many redirects"));
          let next;
          try {
            next = new URL(location, target);
          } catch {
            // Thrown here it would be uncaught: this runs in an event listener, not in the promise.
            return reject(Object.assign(new Error("The server sent a redirect to an address that can't be read"), { retryable: false }));
          }
          return visit(next.href, redirectsLeft - 1, forSite(next.href, hdrs));
        }
        res.finalUrl = target.href;
        resolve(res);
      });
      req.end();
    };

    visit(url, maxRedirects, forSite(url, lowerKeys(headers)));
  });
}

/** Discover size, range support, validators and a file name without downloading the body. */
export async function probe(url, { headers = {}, signal, timeoutMs } = {}) {
  let onTheWay = null;
  let site = null;
  let siteAt = null;
  const onRedirect = (from, replyHeaders) => {
    // The first site that names a checksum on the way counts: it is the one the link belongs to.
    const sum = onTheWay ? null : fromHeaders(replyHeaders, false);
    if (sum) [onTheWay, site, siteAt] = [sum, from.hostname, from.host];
  };
  const res = await request(url, { headers: { ...headers, range: "bytes=0-0" }, signal, timeoutMs, onRedirect });
  const status = res.statusCode ?? 0;
  const h = res.headers;
  res.destroy(); // a server that ignores Range would otherwise stream the whole file here
  if (status >= 400 && status !== 416) throw new HttpError(status, res.finalUrl);

  let size = null;
  let resumable = false;
  const total = /bytes\s+(?:\d+-\d+|\*)\/(\d+)/i.exec(h["content-range"] ?? "");
  if ((status === 206 || status === 416) && total) {
    size = Number(total[1]);
    resumable = true;
  } else if (status === 200 && h["content-length"] !== undefined) {
    size = Number(h["content-length"]);
  }

  // Said by another site than the one that sends the file: the stronger word. Otherwise the file's own server's.
  const final = new URL(res.finalUrl);
  const host = final.hostname;
  if (siteAt === final.host) site = null;
  return {
    finalUrl: res.finalUrl,
    digest: onTheWay ?? fromHeaders(h, status === 200),
    digestFrom: site ? "site" : "server",
    digestWhere: site ?? host,
    size,
    resumable,
    etag: h.etag ?? null,
    lastModified: h["last-modified"] ?? null,
    contentType: h["content-type"] ?? null,
    fileName: fileNameFrom(h["content-disposition"], res.finalUrl),
  };
}

/** Pick a file name from Content-Disposition (RFC 6266 / 5987) or the URL path. */
export function fileNameFrom(disposition, url) {
  let name = null;
  if (disposition) {
    const extended = /filename\*\s*=\s*([^']*)'[^']*'([^;]+)/i.exec(disposition);
    const plain = /filename\s*=\s*(?:"([^"]*)"|([^;]+))/i.exec(disposition);
    if (extended) {
      try {
        name = decodeURIComponent(extended[2].trim().replace(/^"|"$/g, ""));
      } catch {
        name = null;
      }
    }
    if (!name && plain) name = (plain[1] ?? plain[2]).trim();
  }
  if (!name && url) {
    const base = posix.basename(new URL(url).pathname);
    try {
      name = decodeURIComponent(base);
    } catch {
      name = base;
    }
  }
  return sanitizeFileName(name);
}

// File names from servers, links and the user. The rules match Http.FileNames.cs in the Windows app;
// test/file-names.json holds the cases both engines must agree on.
export const MAX_NAME_LENGTH = 200;
const DROP = /[\u{AD}\u{34F}\u{61C}\u{115F}\u{1160}\u{17B4}\u{17B5}\u{180B}-\u{180F}\u{200B}-\u{200F}\u{2028}-\u{202E}\u{2060}-\u{206F}\u{2800}\u{3164}\u{FEFF}\u{FFA0}\u{FFF9}-\u{FFFB}\u{FDD0}-\u{FDEF}\u{1BCA0}-\u{1BCA3}\u{1D173}-\u{1D17A}\u{E0000}-\u{E007F}]/u;
const SPACE = /[ \u{A0}\u{1680}\u{2000}-\u{200A}\u{202F}\u{205F}\u{3000}]/u;
const REPLACE = /[\u{0}-\u{1F}\u{7F}-\u{9F}<>:"/\\|?*\u{D800}-\u{DFFF}]/u;
const RESERVED = /^(con|prn|aux|nul|conin\$|conout\$|clock\$|(com|lpt)[0-9\u{B9}\u{B2}\u{B3}])$/iu;

/** Make a name safe for Windows and POSIX file systems and honest on screen. */
export function sanitizeFileName(name) {
  let out = "";
  for (const ch of String(name ?? "")) { // by code point; half a surrogate pair arrives alone
    if (DROP.test(ch) || (ch.codePointAt(0) & 0xfffe) === 0xfffe) continue;
    if (SPACE.test(ch)) {
      if (out && !out.endsWith(" ")) out += " "; // runs of any kind of space become one; none at the start
    } else out += REPLACE.test(ch) ? "_" : ch;
  }
  let clean = out.replace(/[ .]+$/, "");
  if (!clean) clean = "download";
  if (isReservedName(clean)) clean = `_${clean}`;
  return fitName(clean, MAX_NAME_LENGTH);
}

/** Names Windows keeps for devices and for its own folder files. */
export function isReservedName(name) {
  const dot = name.indexOf(".");
  const stem = (dot < 0 ? name : name.slice(0, dot)).replace(/ +$/, "");
  return RESERVED.test(stem) || /^(desktop\.ini|thumbs\.db)$/i.test(name);
}

/** Shorten to `max` UTF-16 units (and `maxBytes` of UTF-8), keeping the extension and whole characters. */
export function fitName(name, max, maxBytes = Infinity) {
  if (name.length <= max && Buffer.byteLength(name) <= maxBytes) return name;
  const dot = name.lastIndexOf(".");
  const ext = dot > 0 && name.length - dot <= 16 ? name.slice(dot) : "";
  const stem = ext ? name.slice(0, -ext.length) : name;
  let keep = Math.min(stem.length, Math.max(0, max - ext.length));
  const cut = () => {
    const last = stem.charCodeAt(keep - 1);
    if (keep > 0 && last >= 0xd800 && last <= 0xdbff) keep--; // never leave half a pair
    return stem.slice(0, keep);
  };
  let short = cut();
  while (keep > 0 && Buffer.byteLength(short + ext) > maxBytes) {
    keep--;
    short = cut();
  }
  short = short.replace(/[ .]+$/, "");
  return (short || "download") + ext;
}

/** Fit a name to the folder it will be saved in, leaving room for " (999)" and ".part.dsm.tmp". */
export function fitToDir(dir, name) {
  const helpers = " (999)".length + ".part.dsm.tmp".length;
  if (process.platform === "win32") {
    const room = 259 - (resolve(dir).length + 1) - helpers; // the whole path within 259 characters where it can
    return fitName(name, Math.min(MAX_NAME_LENGTH, Math.max(32, room)));
  }
  return fitName(name, MAX_NAME_LENGTH, 255 - helpers); // Linux and macOS count bytes
}

// Types that run code when opened, and the types a name might pose as. Keep both lists equal to
// Programs and Decoys in windows/DSM/Engine/Http.FileNames.cs; the tests compare them.
export const PROGRAMS = new Set(
  ("exe com scr pif cpl msi msp msix msixbundle appx appxbundle appinstaller bat cmd ps1 psm1 vbs vbe js jse wsf wsh hta " +
    "jar lnk url scf reg msc inf dll chm application docm dotm xlsm xltm xlam pptm ppam").split(" "),
);
export const DECOYS = new Set(
  ("mp4 mkv avi mov wmv flv webm m4v mpg mpeg 3gp ts m2ts vob mp3 flac wav aac m4a ogg opus wma aiff " +
    "pdf doc docx xls xlsx ppt pptx txt rtf odt ods odp epub csv zip rar 7z tar gz tgz bz2 xz zst iso cab " +
    "jpg jpeg png gif webp bmp tif tiff svg heic psd").split(" "),
);

/** "exe" for "Setup.EXE"; "" when there is no dot. */
export function extensionOf(name) {
  const dot = name.lastIndexOf(".");
  return dot < 0 ? "" : name.slice(dot + 1).trim().toLowerCase();
}

/** "program": the type runs code when opened. "disguised": the name also poses as another type. */
export function nameRisk(name) {
  const ext = extensionOf(name);
  if (!PROGRAMS.has(ext)) return "none";
  const rest = name.slice(0, name.lastIndexOf(".")).replace(/[ .]+$/, "");
  return DECOYS.has(extensionOf(rest)) ? "disguised" : "program";
}
