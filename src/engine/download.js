// One download: probe, segmented (or single-stream) transfer, pause/resume, crash-safe progress.
import { EventEmitter, setMaxListeners } from "node:events";
import { createHash, randomUUID } from "node:crypto";
import { mkdir, open, rename, stat, writeFile } from "node:fs/promises";
import * as fsp from "node:fs/promises"; // a namespace import: a Node without statfs must still load this module
import { join, resolve } from "node:path";
import { formatBytes } from "../../public/format.js";
import {
  HttpError, RangeReplyError, checkRange, compareValidators, describe, fileNameFrom, fitToDir, isNoRoute, isRetryable, isTransport,
  nameRisk, probe, request, sameValidators, sanitizeFileName,
} from "./http-client.js";
import { Throttle, sleep } from "./throttle.js";
import { isInUse, isMissing, readJson, removeFile, withTries } from "./files.js";
import { digestOf, fileStamp, fromHeaders, fromSaved, hashFile } from "./checksum.js";
import {
  insertSegment, isDone, planSegments, receivedBytes, serializeSegments, splitForHelper, validSegments,
} from "./segments.js";

const MAX_RETRIES = 8; // consecutive failures without progress before a segment gives up
const SAVE_INTERVAL_MS = 2000;
const STALL_MS = 6000; // reconnect a connection that delivered nothing this long while others flow
// Timing; tests pass shorter values through the constructor's `tuning` option.
const TUNING = {
  retryBaseMs: 500, // first wait after a failed attempt, doubled each time
  retryCapMs: 30_000, // longest wait between attempts
  recoverMs: 10_000, // after a server refused extra connections, try one more this often
  quietLimitMs: 120_000, // a connection out of options fails the file once nothing was written this long
  netQuietMs: 3000, // a failure that says "no route" parks the download once nothing was written this long
  waitProbeBaseMs: 2000, // first look after the download started waiting, doubled each time
  waitProbeCapMs: 30_000, // longest time between looks
  waitProbeTimeoutMs: 20_000, // one look may take this long
  networkWaitMs: 24 * 3_600_000, // give up when the network stayed away this long (time awake)
  serverWaitMs: 600_000, // give up on a server that can't be reached
  startRetries: 4, // extra tries of the first request before a new download fails
  wakeGapMs: 20_000, // the one-second timer was silent this long: the machine slept
  rebindSampleBytes: 16 * 1024, // one sample of the part already downloaded, compared with a new address
  rebindSamplesSame: 8, // samples when both addresses' validators say "same"
  rebindSamplesNone: 24, // samples when they have nothing in common to compare
  rebindRetries: 2, // extra tries of one check request after a hiccup, a 429 or a 503
  rebindRetryMs: 500, // pause before such a try
  rebindTimeoutMs: 20_000, // one check request may be silent this long
  fileTryMs: 2000, // a progress file that can't be read or removed is tried again this long
  saveTryMs: 500, // and a save that must not be missed (a pause, a wait, the end of a run) this long
};
export const FILE_CHANGED =
  "The file on the server changed while it was downloading. Refresh the address if the link expired, or restart the download from the beginning.";
export const ADDRESS_CHANGED =
  "The address now gives a different file than the part already downloaded. Refresh the address if the link expired, or restart the download from the beginning.";
export const NO_RESUME =
  "The server no longer lets the download continue where it stopped. Refresh the address if the link expired, or restart the download from the beginning.";
export const WEB_PAGE_INSTEAD =
  "The server answered with a web page instead of the file. The link may have expired, or the network needs a sign-in. The part already downloaded was kept.";
export const PROGRESS_DAMAGED =
  "This download's progress file is damaged, so the download can't continue where it stopped. Restart it from the beginning.";
const MIN_HELPER_SPEED = 32 * 1024;
const FRUITLESS_WAITS = 3; // waits in a row after which nothing was written: the server answers, but the transfer can't work
const clamp = (n, lo, hi) => Math.min(hi, Math.max(lo, Math.round(Number(n) || lo)));
const exists = (path) => stat(path).then(() => true, () => false);
/** The space a file really holds on disk; `fallback` when the file system doesn't say. */
const allocatedBytes = (path, fallback) =>
  stat(path).then((s) => (Number.isFinite(s.blocks) ? s.blocks * 512 : fallback), () => fallback);
const fail = (message, retryable) => Object.assign(new Error(message), { retryable });
const SECRET_HEADERS = ["cookie", "authorization"];
/** The one rule for "this reply can continue that progress": Resume, a wait and a fresh redirect target use it. */
const continues = (expect, info) =>
  info.resumable && info.size === expect.size && sameValidators(expect.etag, expect.lastModified, info.etag, info.lastModified);
/** A name a web page is saved under: .htm, .html, .xhtml, .php, .asp, .aspx, or none. */
const isWebPageName = (name) => /\.(x?html?|php|aspx?)$/i.test(name ?? "") || !/\.[^.]*$/.test(name ?? "");
/** "24 hours", "10 minutes", or "the time allowed" below a minute (tests). */
const span = (ms) =>
  ms >= 3_600_000 && ms % 3_600_000 === 0 ? `${ms / 3_600_000} hours` : ms >= 60_000 ? `${Math.floor(ms / 60_000)} minutes` : "the time allowed";
/** A reason as a sentence of its own: with a full stop. */
const sentence = (text) => (/[.!?]$/.test(text.trim()) ? text.trim() : `${text.trim()}.`);
/** What is said when the progress file is there but can't be read. */
export const progressUnreadable = (err) =>
  isInUse(err)
    ? "Another program is using this download's progress file. Nothing was lost: resume to try again."
    : `This download's progress file can't be read: ${sentence(describe(err))} Nothing was lost: resume to try again.`;
const progressStuck = (err) =>
  isInUse(err)
    ? "The old progress file can't be removed because another program is using it. Nothing was changed: resume to try again."
    : `The old progress file can't be removed: ${sentence(describe(err))} Nothing was changed: resume to try again.`;
/** Whether a progress file holds what we write: a size, and ranges that cover it. */
export const validProgress = (saved) => Number.isInteger(saved.size) && saved.size > 0 && validSegments(saved.segments, saved.size);
/** Names whose old files are being removed right now. No new download takes one, so the removal never meets its files. */
const tidying = new Set();
const nameKey = (path) => (process.platform === "linux" ? resolve(path) : resolve(path).toLowerCase());
const hasProgress = (saved) => !!saved && receivedBytes(saved.segments) > 0;
const isWebPageReply = (info) => /^text\/html\b/i.test(info.contentType ?? "");
const gaveUp = (reason, last, tuning) =>
  reason === "network"
    ? fail(`The network didn't come back within ${span(tuning.networkWaitMs)}. Resume to continue the download.`, false)
    : fail(`The server can't be reached. ${sentence(describe(last))} Resume to try again.`, false);

/** The headers without cookie and Authorization: what a finished download keeps. */
export const withoutSecrets = (headers) =>
  Object.fromEntries(Object.entries(headers ?? {}).filter(([name]) => !SECRET_HEADERS.includes(name.toLowerCase())));

/** The run ended because the address no longer gives this file: a new address may help. */
const linkTrouble = (err) =>
  (err instanceof HttpError && !err.retryable) || [WEB_PAGE_INSTEAD, FILE_CHANGED, ADDRESS_CHANGED, NO_RESUME].includes(err?.message);
/** A refusal the API passes on: `status` 400 or 409, and a `reason` the page can act on. */
const refuse = (reason, message, status = 409) => Object.assign(new Error(message), { status, reason });
/** Header names in lower case, without empty values. */
const lowerKeys = (headers) =>
  Object.fromEntries(Object.entries(headers ?? {}).filter(([, value]) => value).map(([name, value]) => [name.toLowerCase(), String(value)]));

/** An http or https link, or a 400 that says what is wrong with it. */
export function parseLink(url) {
  let parsed;
  try {
    parsed = new URL(url);
  } catch {
    throw refuse("bad-url", "That isn't a valid link", 400);
  }
  if (parsed.protocol !== "http:" && parsed.protocol !== "https:") throw refuse("bad-url", "Only http and https links are supported", 400);
  return parsed;
}

/** Fill `buffer` from `fh` at `position`; a file that ends first is an error. */
async function readAt(fh, buffer, position) {
  for (let done = 0; done < buffer.length; ) {
    const { bytesRead } = await fh.read(buffer, done, buffer.length - done, position + done);
    if (!bytesRead) throw new Error("The part file is shorter than its progress says");
    done += bytesRead;
  }
}

/**
 * Which bytes of the part on disk to compare with a new address, at most `count` pieces of up to `length` bytes, each
 * wholly inside downloaded bytes: the head of the file, the ends of the three longest downloaded runs (where new data
 * will be appended), then random places. No two overlap.
 */
export function samplePlan(segments, { count, length = 16 * 1024, random = Math.random } = {}) {
  // Runs of downloaded bytes, [start, end): a finished segment joins the run of the one after it.
  const runs = [];
  for (const s of [...segments].sort((a, b) => a.start - b.start)) {
    const got = Math.max(0, Math.min(s.received, s.end - s.start + 1));
    if (!got) continue;
    const last = runs.at(-1);
    if (last && last.end === s.start) last.end += got;
    else runs.push({ start: s.start, end: s.start + got });
  }
  const total = runs.reduce((sum, r) => sum + r.end - r.start, 0);
  const picks = [];
  if (!total || !(count > 0)) return picks;
  const overlaps = (start, len) => picks.some((p) => start < p.start + p.length && p.start < start + len);
  const add = (start, len) => {
    if (picks.length < count && !picks.some((p) => p.start === start && p.length === len)) picks.push({ start, length: len });
  };
  if (runs[0].start === 0) add(0, Math.min(length, runs[0].end));
  const longest = [...runs].sort((a, b) => b.end - b.start - (a.end - a.start)).slice(0, 3);
  for (const r of longest) {
    const len = Math.min(length, r.end - r.start);
    add(r.end - len, len);
  }
  for (let tries = 0; picks.length < count && tries < count * 8; tries++) {
    let at = Math.min(total - 1, Math.floor(random() * total)); // the at-th downloaded byte...
    let run = runs[0];
    for (run of runs) {
      if (at < run.end - run.start) break; // ...is in this run
      at -= run.end - run.start;
    }
    const len = Math.min(length, run.end - run.start);
    const start = Math.min(run.start + at, run.end - len); // clamped inside its run
    if (!overlaps(start, len)) add(start, len); // a byte compared twice says nothing new
  }
  return picks;
}

export class Download extends EventEmitter {
  #abort = null;
  #running = null;
  #cancelRequested = false;
  #reschedule = null;
  #active = new Set();
  #limit = 1;
  #windowBytes = 0;
  #lastTick = 0;
  #lastSave = 0;
  #saving = Promise.resolve();
  #connSpeed = 0; // typical per-connection speed, used to plan takeovers
  #lastCappedAt = 0;
  #lastProgressAt = 0;
  #changeCheck = null;
  #changeCheckAt = 0;
  #gate = null; // truthy while the segmented transfer waits for the network or the server
  #park = null; // set while the segmented transfer runs
  #poke = null; // ends the current sleep of a wait
  #poked = false; // a nudge arrived while no wait was sleeping
  #tracking = false; // `segments` describe the .part on disk: only then are they saved
  #inline = null; // what a single-connection transfer hashed while it wrote
  #check = null; // a check of the finished file, asked for later
  #checkStop = null;
  #verifyDone = 0;
  #verifyTotal = 0;
  #asked = 0; // counts start() and queue(): a cancel that was slower than either says nothing any more
  #cancelAsked = 0; // what #asked was at the last cancel()
  #cancelling = null; // { done }: a cancel on its way, which a second one joins
  #after = null; // what to do when a cancelled run has ended
  #removals = new Set(); // removals of files that are no longer needed, until each has ended
  #tried = null; // resolves when the last cancel's files are gone, or when a first try failed: a run may begin
  #goOn = null; // lets a cancel stop waiting for its removal, because the download is wanted again
  #epoch = 0; // counts start(), cancel() and startOver(): a check of a new address applies only if none came since
  #rebinding = false; // a new address is being checked
  #startOver = false; // the next run ignores the progress on disk
  #retarget = null; // the question to the download's own address after its redirect target refused (#freshTarget)
  #retargetFor = null; // the target that question was about
  #retargetAt = 0;

  constructor(options = {}, { globalThrottle = null, tuning = {} } = {}) {
    super();
    this.tuning = { ...TUNING, ...tuning };
    this.id = options.id ?? randomUUID();
    this.url = String(options.url);
    this.dir = options.dir;
    this.fileName = options.fileName ?? null; // fixed once the .part file is claimed
    this.suggestedName = options.suggestedName ? sanitizeFileName(options.suggestedName) : null;
    this.connections = clamp(options.connections ?? 8, 1, 32);
    this.headers = options.headers ?? {}; // cookie / referer / user-agent handed over by the browser
    this.cancels = 0; // counts cancel(): whoever waited for something can tell that one came since
    this.limiter = new Throttle(options.speedLimit ?? 0);
    this.globalThrottle = globalThrottle;
    this.status = options.status ?? "queued";
    if (this.status === "cancelled") this.#giveUpName();
    this.size = options.size ?? null;
    this.received = options.received ?? 0;
    this.resumable = options.resumable ?? false;
    this.error = options.error ?? null;
    this.createdAt = options.createdAt ?? Date.now();
    this.completedAt = options.completedAt ?? null;
    this.linkExpired = options.linkExpired ?? false; // the last run ended because the address no longer gives this file
    this.firstAddress = options.firstAddress ?? null; // the address before the first refresh, without its query
    this.refreshedAt = options.refreshedAt ?? null; // when the address was last replaced
    this.finalUrl = null;
    this.etag = null;
    this.lastModified = null;
    this.validator = null;
    this.segments = [];
    this.speed = 0;
    this.waiting = null; // "network" | "server" while a running download waits; not saved
    // Checksum: what the file should hash to ("sha256:9f86…"), who said so, and what the last check found.
    this.expected = fromSaved(options.checksum);
    this.expectedFrom = !this.expected ? null : ["you", "site", "server"].includes(options.checksumFrom) ? options.checksumFrom : "server";
    this.expectedWhere = this.expected ? options.checksumWhere ?? null : null;
    const done = this.status === "completed";
    this.hashes = {};
    for (const [algorithm, hex] of Object.entries(done ? options.hashes ?? {} : {})) if (fromSaved(`${algorithm}:${hex}`)) this.hashes[algorithm] = hex;
    this.checked = done ? options.checked ?? null : null; // the file's size and time when it was hashed
    this.verify = done && options.verify === "unknown" && this.expected ? "unknown" : this.#compare(); // "verified" | "mismatch" | "unknown" | null
    this.verifyNote = this.verify === "unknown" ? options.verifyNote ?? null : null;
    this.verifying = false; // a pass over the file is running; not saved
  }

  get targetPath() { return join(this.dir, this.fileName); }
  get partPath() { return `${this.targetPath}.part`; }
  get metaPath() { return `${this.targetPath}.part.dsm`; }
  /** The last run ended because the progress file is damaged: only a restart helps. */
  get progressDamaged() { return this.status === "error" && this.error === PROGRESS_DAMAGED; }
  get isRunning() { return this.#running !== null; }

  start() {
    if (this.#ending) return this.#next(() => this.start());
    if (this.#running) return this.#running;
    if (this.status === "completed") return Promise.resolve();
    this.#epoch++;
    this.#asked++;
    this.#cancelRequested = false;
    this.#cancelling = null;
    this.#goOn?.();
    this.error = null;
    this.linkExpired = false;
    this.#abort = new AbortController();
    this.#running = this.#run(this.#abort.signal).finally(() => { this.#running = null; });
    return this.#running;
  }

  /** A cancelled run is on its way out: what is asked of the download now comes after it. */
  get #ending() { return this.#running !== null && this.#cancelRequested; }

  /** Do `action` once the cancelled run has ended, unless a cancel, a pause or another request comes first. */
  #next(action) {
    this.#goOn?.();
    this.#after = action;
    return this.#running.then(() => {
      if (this.#after !== action) return undefined;
      this.#after = null;
      return action();
    });
  }

  /** Mark as waiting for a free slot; the manager starts queued downloads in order. */
  queue() {
    if (this.#ending) this.#next(() => this.queue());
    if (this.#running || this.status === "completed") return;
    this.#asked++;
    this.#setStatus("queued");
  }

  async pause() {
    this.#after = null;
    if (this.#running) {
      this.#abort.abort();
      await this.#running;
    } else if (this.status === "queued" || this.status === "error") {
      this.#setStatus("paused");
    }
  }

  /**
   * Stop, delete the partial file and forget the progress. A completed file is left alone. Resolves when that is done, or
   * when the download was queued or started again meanwhile, which counts more.
   */
  cancel() {
    if (this.status === "completed") return Promise.resolve();
    this.cancels++;
    this.#epoch++;
    this.#after = null;
    this.#cancelRequested = true;
    this.#cancelAsked = this.#asked; // also for a cancel that is joined: this one came after whatever was asked since
    if (!this.#running && this.status === "queued") this.#setStatus("paused"); // the queue must not start it now
    if (!this.#cancelling) {
      const mine = {};
      mine.done = this.#cancel(mine);
      this.#cancelling = mine;
    }
    return this.#cancelling.done;
  }

  async #cancel(mine) {
    try {
      if (this.#running) {
        this.#abort.abort();
        await this.#running; // it discards by itself, unless it was over already
        if (this.#asked !== this.#cancelAsked || this.status === "completed" || this.status === "cancelled") return;
      }
      await this.#discard();
      if (this.#asked === this.#cancelAsked) this.#setStatus("cancelled");
    } finally {
      if (this.#cancelling === mine) this.#cancelling = null;
    }
  }

  /** Resolves when a cancel on its way, and every removal of files, is done. */
  async settled() {
    await this.#cancelling?.done;
    await Promise.all(this.#removals);
  }

  /**
   * Delete the partial files and forget the progress. A file that can't be removed stays, with a warning. The name is
   * given up at once: the next run takes a free one, so nothing of this download ever meets the files of another.
   * Resolves when the files are gone or given up; when the download is wanted again, after the first try, and the others
   * go on in the background.
   */
  #discard() {
    this.#tracking = false; // no later save: there is nothing left to save
    this.segments = [];
    this.received = 0;
    this.speed = 0;
    this.error = null;
    if (!this.fileName) return Promise.resolve();
    const { targetPath, partPath, metaPath } = this;
    this.#giveUpName();
    const removal = this.#tidy(targetPath, [partPath, metaPath, `${metaPath}.tmp`]);
    this.#tried = removal.tried;
    return Promise.race([removal.done, new Promise((resolve) => { this.#goOn = () => resolve(removal.tried); })]);
  }

  #giveUpName() {
    this.suggestedName = this.fileName ?? this.suggestedName;
    this.fileName = null;
  }

  /**
   * Remove files of `target` that are no longer needed, once no save is in flight that could make them again. One that
   * can't be removed fails nothing: it stays, with a warning. `tried` resolves when all is done or a first try failed.
   */
  #tidy(target, paths) {
    const key = nameKey(target);
    tidying.add(key);
    let onRetry;
    const failed = new Promise((resolve) => { onRetry = resolve; });
    const done = this.#saving
      .then(() => Promise.all(paths.map((path) =>
        removeFile(path, { forMs: this.tuning.fileTryMs, onRetry })
          .catch((err) => this.emit("warning", new Error(`${path} is no longer needed but can't be removed: ${describe(err)}`))))))
      .finally(() => {
        tidying.delete(key);
        this.#removals.delete(done);
      });
    this.#removals.add(done);
    return { done, tried: Promise.race([done, failed]) };
  }

  setSpeedLimit(bytesPerSecond) {
    this.limiter.setRate(bytesPerSecond);
  }

  setConnections(count) {
    this.connections = clamp(count, 1, 32);
    this.#limit = this.connections;
    this.#reschedule?.();
  }

  /** "verified" or "mismatch" when the expected algorithm's hash is known; otherwise null. */
  #compare() {
    if (!this.expected) return null;
    const [algorithm, hex] = this.expected.split(":");
    return this.hashes[algorithm] === undefined ? null : this.hashes[algorithm] === hex ? "verified" : "mismatch";
  }

  /** SHA-256 always, for showing and copying, and the expected algorithm when it is another one. */
  #wanted() {
    const algorithm = this.expected?.split(":")[0];
    return algorithm && algorithm !== "sha256" ? [algorithm, "sha256"] : ["sha256"];
  }

  #phase(verifying) {
    if (this.verifying === verifying) return;
    this.verifying = verifying;
    this.#verifyDone = this.#verifyTotal = 0;
    this.emit("details", this);
  }

  /** True when the finished file is still the one that was hashed: same size, same time of last change. */
  async hashIsCurrent() {
    if (this.status !== "completed" || !this.checked) return false;
    const now = await fileStamp(this.targetPath);
    return !!now && now.size === this.checked.size && now.mtimeMs === this.checked.mtimeMs;
  }

  /**
   * Say what the file should hash to (the saved form, or null to take it back). The user's word: it replaces whatever the
   * server said. A finished file whose hash is known, and that hasn't changed since, is compared at once.
   */
  async expect(checksum) {
    const current = await this.hashIsCurrent();
    this.expected = checksum;
    this.expectedFrom = checksum ? "you" : null;
    this.expectedWhere = null;
    this.verifyNote = null;
    if (!current) this.hashes = {};
    this.verify = this.#compare();
    this.emit("details", this);
  }

  /** What a server's reply says the file should hash to. Never replaces a value from a more trusted source. */
  #adopt(checksum, from, where) {
    const rank = { you: 0, site: 1, server: 2 };
    if (!checksum || (this.expected && rank[this.expectedFrom] <= rank[from])) return;
    [this.expected, this.expectedFrom, this.expectedWhere] = [checksum, from, where];
  }

  /**
   * Hash the finished file (again) and compare it with what is expected; with nothing expected it works out the SHA-256.
   * One pass at a time: a second call joins the first. Resolves with the state afterwards.
   */
  checkNow() {
    if (this.status !== "completed") return Promise.resolve(this.verify);
    if (this.#check) return this.#check;
    this.#checkStop = new AbortController();
    const { signal } = this.#checkStop;
    this.#check = (async () => {
      this.#phase(true);
      try {
        const before = await fileStamp(this.targetPath);
        if (!before) throw new Error("The file is no longer where it was saved.");
        const hashes = await this.#hash(this.targetPath, signal);
        const after = await fileStamp(this.targetPath);
        if (!after || after.size !== before.size || after.mtimeMs !== before.mtimeMs) throw new Error("The file changed while it was being checked.");
        this.hashes = hashes;
        this.checked = before;
        this.verifyNote = null;
        this.verify = this.#compare();
      } catch (err) {
        if (!signal.aborted) { // stopped by the user: the result from before stands
          this.hashes = {};
          this.checked = null;
          this.verify = this.expected ? "unknown" : null;
          this.verifyNote = this.expected ? `The file couldn't be read. ${sentence(err.message)}` : null;
        }
      } finally {
        this.#check = null;
        this.#phase(false);
      }
      return this.verify;
    })();
    return this.#check;
  }

  /** End a check that was asked for with checkNow(). The file and the last result stay. */
  stopChecking() {
    this.#checkStop?.abort();
  }

  #hash(path, signal) {
    return hashFile(path, this.#wanted(), {
      signal,
      afterBlock: this.tuning.afterHashBlock,
      onProgress: (done, total) => { [this.#verifyDone, this.#verifyTotal] = [done, total]; },
    });
  }

  /**
   * The transfer is done and the file still has its .part name: hash it and note what was found. This never fails the
   * download: a mismatch is a result the list shows, and a check that can't be made, or is stopped, leaves "not checked".
   */
  async #verifyFinished(signal) {
    const inline = this.#inline;
    this.#inline = null;
    if (!this.expected) {
      if (inline) this.hashes = inline; // hashed for free while it was written: kept for showing
      return;
    }
    this.#phase(true);
    try {
      const [algorithm, hex] = this.expected.split(":");
      const hashes = inline?.[algorithm] ? inline : await this.#hash(this.partPath, signal);
      // A server that misreads the Digest header describes its reply (nothing, or the one byte that was asked for)
      // instead of the file. Such a value says nothing about the file: forget it rather than call the file wrong.
      if (this.expectedFrom !== "you" && hashes[algorithm] !== hex) {
        const fh = await open(this.partPath, "r");
        const first = Buffer.alloc(1);
        const { bytesRead } = await fh.read(first, 0, 1, 0).finally(() => fh.close());
        if (hex === digestOf(algorithm, Buffer.alloc(0)) || hex === digestOf(algorithm, first.subarray(0, bytesRead))) this.expected = this.expectedFrom = this.expectedWhere = null;
      }
      this.hashes = hashes;
      this.verifyNote = null;
      this.verify = this.#compare();
    } catch (err) {
      this.hashes = {};
      this.verify = "unknown";
      this.verifyNote = signal.aborted ? "The check was stopped before it finished." : `The file couldn't be read. ${sentence(err.message)}`;
    } finally {
      this.#phase(false);
    }
  }

  toJSON() {
    const eta = this.size !== null && this.speed > 1 ? (this.size - this.received) / this.speed : null;
    return {
      id: this.id,
      url: this.url,
      fileName: this.fileName ?? this.suggestedName,
      dir: this.dir,
      status: this.status,
      size: this.size,
      received: this.received,
      speed: Math.round(this.speed),
      eta: eta === null ? null : Math.round(eta),
      connections: this.connections,
      activeConnections: this.#active.size,
      waiting: this.waiting,
      speedLimit: this.limiter.rate,
      resumable: this.resumable,
      error: this.error,
      linkExpired: this.linkExpired,
      progressDamaged: this.progressDamaged,
      createdAt: this.createdAt,
      completedAt: this.completedAt,
      refreshedAt: this.refreshedAt,
      firstAddress: this.firstAddress,
      risk: nameRisk(this.fileName ?? this.suggestedName ?? ""), // "program" or "disguised": the web page says so
      checksum: this.expected,
      checksumFrom: this.expectedFrom,
      checksumWhere: this.expectedWhere,
      verify: this.verify,
      verifyNote: this.verifyNote,
      verifying: this.verifying,
      verifyProgress: this.verifying && this.#verifyTotal > 0 ? this.#verifyDone / this.#verifyTotal : null,
      sha256: this.hashes.sha256 ?? null,
      segments: this.resumable ? serializeSegments(this.segments) : [],
    };
  }

  /** What the manager persists to recreate this download after a restart. */
  toRecord() {
    const { segments, speed, eta, activeConnections, risk, waiting, progressDamaged, verifying, verifyProgress, sha256, ...rest } = this.toJSON();
    return { ...rest, fileName: this.fileName, suggestedName: this.suggestedName, headers: this.headers, hashes: this.hashes, checked: this.checked };
  }

  /** The next run downloads from the beginning, under the same name, instead of continuing the part on disk. */
  startOver() {
    if (this.status === "completed") throw refuse("completed", "The download is complete.");
    if (this.#running) throw refuse("busy", "Pause the download before restarting it.");
    this.#epoch++; // a new address being checked now must not undo this
    this.#startOver = true;
  }

  /**
   * Continue with another address, but only when it gives the file whose part is on disk: the same size, no validator
   * that disagrees, and the same bytes wherever the part is sampled. `headers`: what the browser sent with it. Resolves
   * with what was compared; rejects with a `reason` (see refuse) and then nothing has changed.
   */
  async rebind({ url, headers = {} } = {}) {
    const link = parseLink(url);
    if (this.status === "completed") throw refuse("completed", "The download is complete: it needs no new address.");
    if (this.#running || this.#rebinding || this.#cancelling) throw refuse("busy", "The download is running. Pause it before changing its address.");
    const epoch = this.#epoch;
    // A run that started, or a cancel or a restart that came, while the address was checked: the answer no longer fits.
    const idle = () => {
      if (this.#running || this.#epoch !== epoch) {
        throw refuse("busy", "The download started or changed while the new address was checked. Try again.");
      }
    };
    this.#rebinding = true;
    try {
      const next = this.#headersFor(link, lowerKeys(headers));
      const info = await this.#checkStep(() => probe(link.href, { headers: next, timeoutMs: this.tuning.rebindTimeoutMs }));
      idle();
      await this.#saving; // a save from the run that just ended is read whole
      const { state, saved, message } = await this.#readProgress();
      idle();
      if (state === "unreadable") throw refuse("unreadable", message);
      const damaged = state === "damaged"; // nothing to compare: the address is taken, and only a restart can use it
      const name = this.fileName ?? this.suggestedName ?? (URL.canParse(this.url) ? fileNameFrom(undefined, this.url) : null);
      if (isWebPageReply(info) && !isWebPageName(name)) {
        throw refuse("web-page", "The new address gives a web page instead of the file. It may need a sign-in.");
      }
      let check = { validators: "none", samples: 0, sampledBytes: 0, progress: false, damaged }; // nothing on disk a wrong file could join
      if (hasProgress(saved)) {
        if (!info.resumable) throw refuse("not-resumable", "The new address can't continue the download where it stopped.");
        if (info.size !== saved.size) {
          throw refuse("different-size", `The new address gives a file of ${formatBytes(info.size)}, not ${formatBytes(saved.size)}.`);
        }
        const validators = compareValidators(saved.etag, saved.lastModified, info.etag, info.lastModified);
        if (validators === "differ") throw refuse("different-version", "The new address gives another version of the file.");
        const count = validators === "same" ? this.tuning.rebindSamplesSame : this.tuning.rebindSamplesNone;
        const plan = samplePlan(saved.segments, { count, length: this.tuning.rebindSampleBytes });
        const sampledBytes = await this.#compareSamples(link.href, next, info, plan, idle);
        check = { validators, samples: plan.length, sampledBytes, progress: true, damaged };
      }
      idle();

      // The same file. Applied in memory at once, so a run that starts from here on uses the new address; it reads the
      // sidecar only after the write below (#run waits for #saving).
      const before = {
        url: this.url, headers: this.headers, finalUrl: this.finalUrl, etag: this.etag, lastModified: this.lastModified,
        error: this.error, linkExpired: this.linkExpired, firstAddress: this.firstAddress, refreshedAt: this.refreshedAt,
      };
      const startOver = this.#startOver;
      if (URL.canParse(this.url)) {
        const { origin, pathname } = new URL(this.url);
        this.firstAddress ??= origin + pathname; // without the query: a signed link's token is not kept twice
      }
      this.url = link.href;
      this.headers = next;
      this.finalUrl = null;
      this.etag = info.etag ?? saved?.etag ?? this.etag; // what was known stays when the new address doesn't say
      this.lastModified = info.lastModified ?? saved?.lastModified ?? this.lastModified;
      this.error = null;
      this.linkExpired = false;
      this.refreshedAt = Date.now();
      this.#startOver = damaged && startOver; // progress that was just found good is continued
      if (hasProgress(saved)) {
        try {
          await this.#writeSaved({ ...saved, url: this.url, etag: this.etag, lastModified: this.lastModified });
        } catch (err) {
          if (!this.#running && this.#epoch === epoch) {
            Object.assign(this, before);
            this.#startOver = startOver;
          }
          throw refuse("unwritable", `The new address couldn't be saved: ${describe(err)}`);
        }
      }
      if (this.status === "error" && !this.#running) this.#setStatus("paused");
      return check;
    } finally {
      this.#rebinding = false;
    }
  }

  /** Headers for a new address. A fresh sign-in replaces everything; otherwise the saved one never goes to another site. */
  #headersFor(link, given) {
    if (given.cookie || given.authorization) return { ...given };
    const sameSite = URL.canParse(this.url) && new URL(this.url).origin === link.origin;
    const kept = Object.entries(lowerKeys(this.headers)).filter(([name]) => sameSite || !SECRET_HEADERS.includes(name));
    return { ...Object.fromEntries(kept), ...given };
  }

  /** One request of a check, tried again after a hiccup, a 429 or a 503; its failure as a refusal. */
  async #checkStep(attempt) {
    for (let tries = 0; ; tries++) {
      try {
        return await attempt();
      } catch (err) {
        if (err.reason) throw err;
        const again = isTransport(err) || (err instanceof HttpError && (err.status === 429 || err.status === 503));
        if (again && tries < this.tuning.rebindRetries) {
          await sleep(this.tuning.rebindRetryMs);
          continue;
        }
        if (err instanceof HttpError) throw refuse("refused", `The new address answers HTTP ${err.status}.`);
        if (err instanceof RangeReplyError) {
          throw err.total !== null
            ? refuse("different-size", sentence(err.message))
            : refuse("not-resumable", `The new address can't continue the download where it stopped. ${sentence(err.message)}`);
        }
        throw refuse("unreachable", sentence(describe(err)));
      }
    }
  }

  /** Compare each sample of the .part with the same bytes from the new address, one request after the other. */
  async #compareSamples(url, headers, info, plan, idle) {
    // The local bytes first, and the file closed again before the network is asked: a run that starts meanwhile
    // must not find its part file held open.
    const local = [];
    let fh = null;
    try {
      fh = await open(this.partPath, "r");
      for (const { start, length } of plan) {
        const bytes = Buffer.alloc(length);
        await readAt(fh, bytes, start);
        local.push(bytes);
      }
    } catch (err) {
      throw refuse("unreadable", `The part already downloaded can't be read: ${describe(err)}`);
    } finally {
      await fh?.close().catch(() => {});
    }
    idle();
    const ifRange = info.etag && !info.etag.startsWith("W/") ? info.etag : info.lastModified;
    let sampledBytes = 0;
    for (const [i, { start, length }] of plan.entries()) {
      const remote = await this.#checkStep(() => this.#fetchSample(url, headers, ifRange, info, start, length));
      idle(); // a run that started meanwhile may have changed the .part: that is no answer about the address
      if (!local[i].equals(remote)) {
        throw refuse("different-content", "The new address gives a file with other bytes than the part already downloaded.");
      }
      sampledBytes += length;
    }
    return sampledBytes;
  }

  /** Exactly `length` bytes from `start` of the new address, checked like a segment's reply. A reply cut short is a hiccup. */
  async #fetchSample(url, headers, ifRange, info, start, length) {
    const range = { range: `bytes=${start}-${start + length - 1}`, ...(ifRange ? { "if-range": ifRange } : {}) };
    const res = await request(url, { headers: { ...headers, ...range }, timeoutMs: this.tuning.rebindTimeoutMs });
    try {
      const status = res.statusCode ?? 0;
      if (status >= 400 && status !== 416) throw new HttpError(status, res.finalUrl);
      checkRange(res, start, { size: info.size, etag: info.etag, lastModified: info.lastModified });
      const out = Buffer.alloc(length);
      let got = 0;
      for await (const chunk of res) {
        const take = Math.min(chunk.length, length - got);
        chunk.copy(out, got, 0, take);
        got += take;
        // A reply with more than was asked for (a whole file from the start) is not read to its end.
        if (got === length && Number(res.headers["content-length"]) !== length) break;
      }
      if (got < length) throw fail("The reply ended before the sample was complete", true);
      return out;
    } finally {
      if (!res.complete) res.destroy();
    }
  }

  /** Write the sidecar through the save chain, atomically; the caller hears of a failure. */
  #writeSaved(saved) {
    const { metaPath } = this;
    const write = this.#saving.then(() => replaceFile(metaPath, JSON.stringify(saved), { forMs: this.tuning.saveTryMs }));
    this.#saving = write.catch(() => {});
    return write;
  }

  async #run(signal) {
    this.#lastTick = Date.now();
    this.#poked = false;
    this.#tracking = false; // whatever ends this run before its transfer begins leaves the progress file as it is
    // A new run makes a new file: what was found about the old one no longer applies, nor what a server said about it.
    [this.hashes, this.checked, this.verify, this.verifyNote, this.#inline] = [{}, null, null, null, null];
    if (this.expectedFrom !== "you") this.expected = this.expectedFrom = this.expectedWhere = null;
    const ticker = setInterval(() => this.#tick(), 1000);
    try {
      this.#setStatus("connecting");
      await this.#tried; // files that are still being removed after that keep their name: this run takes another
      signal.throwIfAborted();
      await this.#saving; // a new address being written (rebind) is read whole
      const fresh = this.#startOver; // asked to start over: the progress on disk is neither read nor continued
      const onDisk = fresh ? null : await this.#progressOnDisk(signal); // before the server is asked: without it no reply can be judged
      const saved = hasProgress(onDisk) ? onDisk : null;
      const before = { size: this.size, resumable: this.resumable };
      const info = await this.#probeWithPatience(saved, signal);
      this.finalUrl = info.finalUrl;
      this.size = info.size;
      this.resumable = info.resumable && info.size !== null;
      this.etag = info.etag;
      this.lastModified = info.lastModified;
      this.validator = info.etag && !info.etag.startsWith("W/") ? info.etag : info.lastModified;
      this.#adopt(info.digest, info.digestFrom, info.digestWhere);
      await mkdir(this.dir, { recursive: true });

      let fh;
      let segments = fresh ? null : await this.#loadSegments(signal);
      if (this.size !== null) {
        // Before a name is claimed or a byte of the body is requested: will it fit? A resumed .part already holds space:
        // all of it on Windows (truncate allocates the whole file), about what was received where it is sparse.
        const held = segments ? await allocatedBytes(this.partPath, receivedBytes(segments)) : 0;
        const needed = this.size - held;
        const free = needed > 0 ? await this.#freeBytes() : null;
        if (free !== null && free < needed) {
          throw fail(`Not enough free space in ${this.dir}: this download needs ${formatBytes(needed)} and ${formatBytes(free)} is free. Free up space, then resume.`, false);
        }
      }
      if (this.fileName) {
        if (!segments) {
          await this.#forgetProgress(signal, before); // first: old progress must never describe the new .part
          this.segments = [];
          this.received = 0;
        }
        fh = await open(this.partPath, segments ? "r+" : "w+");
      } else {
        const name = fitToDir(this.dir, this.suggestedName ?? info.fileName);
        ({ name: this.fileName, fh } = await claimName(this.dir, name, { signal, forMs: this.tuning.fileTryMs }));
      }
      if (fresh) this.#startOver = false; // consumed once the old progress is really gone

      try {
        if (this.resumable) {
          if (!segments) {
            // Pre-allocate; every segment writes at its own offset. A full disk shows here at once.
            await fh.truncate(this.size).catch((err) => { throw Object.assign(err, { retryable: false, storage: true }); });
            segments = planSegments(this.size, this.connections);
          }
          this.segments = segments;
          this.received = receivedBytes(segments);
          this.#tracking = true;
          this.#setStatus("downloading");
          await this.#saveState(true);
          await this.#runSegmented(fh, signal);
        } else {
          this.segments = [];
          this.#setStatus("downloading");
          await this.#runSingle(fh, signal);
        }
      } finally {
        await fh.close();
      }

      // The check below can take minutes. The sidecar says "everything is here" first, so a crash in the middle costs a
      // second check and not a second download; after that it is not written again.
      await this.#saveState(true);
      this.#tracking = false;
      await this.#saving;
      await this.#verifyFinished(signal); // while the file still has its .part name
      await rename(this.partPath, this.targetPath);
      // The file is complete, whatever becomes of its progress file: one try, and the others in the background.
      await this.#tidy(this.targetPath, [this.metaPath]).tried;
      this.checked = Object.keys(this.hashes).length ? await fileStamp(this.targetPath) : null;
      this.headers = withoutSecrets(this.headers); // a finished download needs no sign-in: gone from memory and the next save
      this.completedAt = Date.now();
      this.#setStatus("completed");
    } catch (err) {
      if (!signal.aborted) {
        this.error = describe(err);
        this.linkExpired = linkTrouble(err);
      }
      const cancelled = () => signal.aborted && this.#cancelRequested;
      if (!cancelled()) await this.#saveState(true);
      // Discard before the status event, so listeners and the saved list see the reset values.
      if (cancelled()) await this.#discard();
      this.#setStatus(cancelled() ? "cancelled" : signal.aborted ? "paused" : "error");
    } finally {
      clearInterval(ticker);
      this.speed = 0;
    }
  }

  /** Keep up to `connections` workers busy; split the largest segment whenever one frees up. */
  async #runSegmented(fh, outerSignal) {
    const workers = new AbortController();
    const onAbort = () => workers.abort(outerSignal.reason);
    outerSignal.addEventListener("abort", onAbort, { once: true });
    const signal = workers.signal;
    setMaxListeners(128, signal); // every connection's request and throttle wait listens on it
    this.#limit = this.connections;
    this.#connSpeed = 0;
    this.#changeCheck = null;
    this.#retarget = null;
    this.#lastProgressAt = Date.now(); // the quiet-limit clock starts with the transfer
    this.#gate = null;
    let fatal = null;
    let receivedAtGateEnd = -1;
    let fruitlessWaits = 0;

    try {
      await new Promise((resolve) => {
        const launch = (seg) => {
          seg.speed = undefined;
          seg.windowBytes = 0;
          seg.lastDataAt = 0;
          seg.activeSince = Date.now();
          this.#active.add(seg);
          this.#worker(seg, fh, signal)
            .catch((err) => {
              if (!signal.aborted) {
                fatal = err;
                workers.abort(err);
              }
            })
            .finally(() => {
              this.#active.delete(seg);
              schedule();
            });
        };
        const schedule = () => {
          if (!signal.aborted && !this.#gate) { // nothing starts while the download waits
            for (const seg of this.segments) {
              if (this.#active.size >= this.#limit) break;
              if (!isDone(seg) && !this.#active.has(seg)) launch(seg);
            }
            while (this.#active.size < this.#limit) {
              const split = splitForHelper([...this.#active], { helperSpeed: this.#helperSpeed() });
              if (!split) break;
              launch(insertSegment(this.segments, split.piece));
              if (isDone(split.source)) {
                // A stalled or failing connection handed over everything: release it now.
                split.source.attempt?.abort();
                split.source.wake?.abort();
              }
            }
          }
          if (this.#active.size === 0 && !this.#gate) resolve(); // a waiting download has not finished
        };
        // Stop every connection and wait for the network or the server, without spending anyone's retry budget.
        const park = (reason, cause) => {
          if (this.#gate || signal.aborted || this.#active.size === 0) return;
          // The server answered the last waits, yet nothing was written since: waiting again can't help.
          fruitlessWaits = this.received === receivedAtGateEnd ? fruitlessWaits + 1 : 0;
          if (fruitlessWaits >= FRUITLESS_WAITS) {
            fatal = cause;
            workers.abort(cause);
            return;
          }
          this.#gate = true; // before anything else can run
          for (const seg of this.#active) {
            seg.attempt?.abort();
            seg.wake?.abort();
          }
          const expect = { size: this.size, etag: this.etag, lastModified: this.lastModified };
          this.#gate = this.#waitUntilReachable(reason, cause, expect, signal)
            .then(
              (info) => {
                if (info) this.finalUrl = info.finalUrl; // a redirect target may have expired while waiting
                for (const seg of this.segments) seg.failures = 0; // a network that is back is a new start
                this.#limit = this.connections;
                this.#lastCappedAt = this.#lastProgressAt = Date.now();
                this.#changeCheck = null;
                this.#retarget = null;
                receivedAtGateEnd = this.received;
              },
              (err) => {
                if (!signal.aborted) {
                  fatal = err;
                  workers.abort(err); // first: the schedule() below must not start workers
                }
              },
            )
            .finally(() => {
              this.#gate = null;
              schedule();
            });
        };
        this.#reschedule = schedule;
        this.#park = park;
        schedule();
      });
    } finally {
      this.#reschedule = null;
      this.#park = null;
      outerSignal.removeEventListener("abort", onAbort);
    }

    if (fatal) throw fatal;
    if (outerSignal.aborted) throw outerSignal.reason;
    if (!this.segments.every(isDone)) throw new Error("Stopped before every segment finished");
  }

  /**
   * One connection working through a segment. A connection that has trouble hands its range back to the
   * pool while others are still writing; the file fails only when a connection is out of options and is
   * either alone or nothing has been written for `quietLimitMs`.
   */
  async #worker(seg, fh, signal) {
    seg.recycled = false; // flags left from an earlier connection on this range say nothing about this one
    seg.stalled = false;
    while (!isDone(seg)) {
      if (this.#gate) return; // the download waits: the range goes back to the pool
      const before = seg.received;
      const target = this.finalUrl; // the redirect target this attempt asks, if any: a refusal is a question about it
      try {
        await this.#fetchRange(seg, fh, signal, target);
        if (seg.received === before && !isDone(seg)) throw fail("Server closed the connection without data", true);
      } catch (err) {
        if (signal.aborted) throw err;
        if (err?.storage) throw err; // the disk, not the network: fatal for the whole download at once
        if (isDone(seg)) return; // another connection took over the rest of this segment
        if (this.#gate) return; // the download waits: nothing is counted
        if (seg.recycled) {
          seg.recycled = false; // replaced after a wake: reconnect at once, nothing is counted
          seg.stalled = false;
          continue;
        }
        if (seg.stalled) {
          seg.stalled = false; // recycled by the stall detector: reconnect right away
          continue;
        }
        const range = err instanceof RangeReplyError;
        if (range && (await this.#remoteChanged(signal))) throw fail(FILE_CHANGED, false);
        if (signal.aborted) throw err;

        const capped = err instanceof HttpError && (err.status === 429 || err.status === 503);
        if (capped && this.#active.size > 1) {
          this.#handBack(); // the server caps connections per client; not a failure of this range
          return;
        }
        // The redirect target refuses: its signature may have run out, and the download's own address may hand out a fresh one.
        if (err instanceof HttpError && (await this.#freshTarget(target, signal))) continue;
        if (signal.aborted) throw err;
        const transport = isTransport(err);
        const reason = !transport ? null : isNoRoute(err) ? "network" : "server";
        if (reason === "network" && Date.now() - this.#lastProgressAt > this.tuning.netQuietMs) {
          this.#park?.(reason, err); // no way out: stop every connection and wait, without spending the retry budget
          return;
        }
        seg.failures = (seg.failures ?? 0) + 1; // stays with the range when it goes back to the pool
        const refused = !range && !isRetryable(err);
        const spent = seg.failures > MAX_RETRIES;
        if ((range || refused || spent) && this.#othersAreWriting()) {
          this.#handBack(); // the others carry on; this range is tried again when a connection is free
          return;
        }
        if (spent && transport) {
          this.#park?.(reason, err); // where 1.2.1 failed the download: wait, for a bounded time, and continue by itself
          return;
        }
        if (refused || spent) throw err; // alone, or nothing written for quietLimitMs: the download fails
        if (this.#gate) return; // parked while this connection was deciding
        const wake = new AbortController(); // lets a takeover or a wake end the back-off early
        seg.wake = wake;
        try {
          await sleep(this.#backoff(seg.failures), AbortSignal.any([signal, wake.signal]));
        } catch (sleepErr) {
          if (signal.aborted) throw sleepErr;
        } finally {
          seg.wake = null;
        }
      }
    }
  }

  async #fetchRange(seg, fh, downloadSignal, target) {
    const attempt = new AbortController(); // aborted by the stall detector or a full takeover
    seg.attempt = attempt;
    seg.attemptStart = Date.now();
    if (this.#gate) attempt.abort(); // parked after the worker looked
    const signal = AbortSignal.any([downloadSignal, attempt.signal]);
    const from = seg.start + seg.received;
    const headers = { ...this.headers, range: `bytes=${from}-${seg.end}` };
    if (this.validator) headers["if-range"] = this.validator;
    let res;
    try {
      // The redirect target is asked directly: the sign-in stays with the site the download was added for.
      res = await request(target ?? this.url, { headers, signal, credentialOrigin: new URL(this.url).origin });
    } catch (err) {
      seg.attempt = null;
      throw err;
    }
    try {
      const status = res.statusCode ?? 0;
      if (status >= 400 && status !== 416) throw new HttpError(status, res.finalUrl);
      checkRange(res, from, this); // nothing from a reply that doesn't fit is written

      for await (const chunk of res) {
        await this.limiter.take(chunk.length, signal);
        if (this.globalThrottle) await this.globalThrottle.take(chunk.length, signal);
        const pos = seg.start + seg.received;
        const allowed = seg.end - pos + 1; // `end` shrinks when another worker takes over the tail
        if (allowed <= 0) break;
        const piece = chunk.length > allowed ? chunk.subarray(0, allowed) : chunk;
        seg.inflight = piece.length;
        try {
          await this.#write(fh, piece, pos);
        } finally {
          seg.inflight = 0;
        }
        seg.received += piece.length;
        seg.windowBytes = (seg.windowBytes ?? 0) + piece.length;
        seg.lastDataAt = Date.now();
        seg.failures = 0;
        this.#lastProgressAt = seg.lastDataAt;
        this.received += piece.length;
        this.#windowBytes += piece.length;
        if (isDone(seg)) break;
      }
    } finally {
      seg.attempt = null;
      if (!res.complete) res.destroy();
    }
  }

  /** Servers without range support: one connection, restarted from zero on failure. */
  async #runSingle(fh, signal) {
    let failures = 0;
    let fruitless = 0;
    let furthest = 0;
    for (;;) {
      try {
        this.received = 0;
        await fh.truncate(0).catch((err) => { throw Object.assign(err, { retryable: false, storage: true }); });
        // One connection writes the file from its first byte to its last, in order: it is hashed on the way.
        const hashers = this.#wanted().map((algorithm) => [algorithm, createHash(algorithm)]);
        const res = await request(this.url, { headers: this.headers, signal });
        try {
          if ((res.statusCode ?? 0) >= 400) throw new HttpError(res.statusCode, res.finalUrl);
          this.#adopt(fromHeaders(res.headers, res.statusCode === 200), "server", new URL(res.finalUrl).hostname);
          // This transfer always starts at zero, so its own reply is the truth: adopt a size that changed since the probe.
          const length = res.headers["content-length"];
          if (length !== undefined && Number(length) !== this.size) this.size = Number(length);
          for await (const chunk of res) {
            await this.limiter.take(chunk.length, signal);
            if (this.globalThrottle) await this.globalThrottle.take(chunk.length, signal);
            await this.#write(fh, chunk, this.received);
            for (const [, hasher] of hashers) hasher.update(chunk);
            this.received += chunk.length;
            this.#windowBytes += chunk.length;
          }
        } finally {
          if (!res.complete) res.destroy();
        }
        if (this.size !== null && this.received < this.size) throw fail("Connection closed before the file finished", true);
        this.size = this.received;
        this.#inline = Object.fromEntries(hashers.map(([algorithm, hasher]) => [algorithm, hasher.digest("hex")]));
        return;
      } catch (err) {
        if (signal.aborted || !isRetryable(err)) throw err;
        const transport = isTransport(err);
        const offline = transport && isNoRoute(err);
        if (offline || (transport && failures + 1 > MAX_RETRIES)) {
          // Waits that end with the server answering, after which no attempt got further than before: give up.
          if (this.received > furthest) {
            furthest = this.received;
            fruitless = 0;
          } else if (++fruitless >= FRUITLESS_WAITS) {
            throw err;
          }
          // Wait for the network or the server, then start again from zero. Null: the server answers with an
          // HTTP error, which the next attempt reports.
          await this.#waitUntilReachable(offline ? "network" : "server", err, null, signal);
          failures = 0;
          continue;
        }
        if (++failures > MAX_RETRIES) throw err;
        await sleep(this.#backoff(failures), signal);
      }
    }
  }

  /** Write to the .part. A failure is the disk's, not the network's: never retried, and it ends the download at once. */
  async #write(fh, data, position) {
    try {
      const injected = this.tuning.writeFault?.(position);
      if (injected) throw injected;
      await fh.write(data, 0, data.length, position);
    } catch (err) {
      throw Object.assign(err, { retryable: false, storage: true });
    }
  }

  /** Free bytes where this download is saved, or null when that can't be told. */
  async #freeBytes() {
    try {
      if (this.tuning.freeBytes) return (await this.tuning.freeBytes(this.dir)) ?? null;
      const { bavail, bsize } = await fsp.statfs(this.dir);
      const free = Number(bavail) * Number(bsize);
      return Number.isFinite(free) ? free : null;
    } catch {
      return null; // ENOENT, UNKNOWN on odd network paths, or no statfs at all: unknown, go on
    }
  }

  /**
   * The progress on disk, as { state, saved, message }: "none" (no .part, no progress file, or one about a .part of
   * another size), "read", "damaged" or "unreadable". Rejects only when `signal` stops it.
   */
  async #readProgress(signal) {
    if (!this.fileName) return { state: "none", saved: null };
    const { partPath, metaPath } = this; // once: a cancel during the waits below gives the name up
    const tries = { signal, forMs: this.tuning.fileTryMs };
    const unreadable = (err) => ({ state: "unreadable", saved: null, message: progressUnreadable(err) });
    let size;
    try {
      size = await withTries(() => stat(partPath).then((s) => s.size, (err) => {
        if (isMissing(err)) return null;
        throw err;
      }), tries);
    } catch (err) {
      if (signal?.aborted) throw err;
      return unreadable(err);
    }
    if (size === null) return { state: "none", saved: null };
    const { state, value, error } = await readJson(metaPath, { valid: validProgress, ...tries });
    if (state === "unreadable") return unreadable(error);
    if (state === "damaged") return { state, saved: null, message: PROGRESS_DAMAGED };
    if (state === "missing" || value.size !== size) return { state: "none", saved: null };
    return { state, saved: { ...value, segments: serializeSegments(value.segments), etag: value.etag ?? null, lastModified: value.lastModified ?? null } };
  }

  /** The progress a run can continue, or null when there is none. Progress that can't be used ends the run, never the progress. */
  async #progressOnDisk(signal) {
    const { saved, message } = await this.#readProgress(signal);
    if (message) throw fail(message, false);
    return saved;
  }

  /**
   * The old progress file is gone when this resolves; only then may the .part be created or emptied. When it can't be
   * removed nothing has changed. The unfinished copy goes first, so a failure leaves the progress itself.
   */
  async #forgetProgress(signal, before) {
    await this.#saving;
    try {
      for (const path of [`${this.metaPath}.tmp`, this.metaPath]) {
        signal.throwIfAborted();
        await removeFile(path, { signal, forMs: this.tuning.fileTryMs });
      }
    } catch (err) {
      Object.assign(this, before); // the size of the file on disk, not of the one that was not begun
      throw signal.aborted ? err : fail(progressStuck(err), false);
    }
  }

  /**
   * The first request of a run. A hiccup (a busy server, a name that doesn't resolve for a moment) is tried again a
   * few times; with progress on disk the download waits instead of failing. Progress is never traded for a web page.
   */
  async #probeWithPatience(saved, signal) {
    let failures = 0;
    for (;;) {
      try {
        const info = await probe(this.url, { headers: this.headers, signal });
        if (!saved || continues(saved, info)) return info;
        // There is progress on disk and this reply can't continue it. It is kept: only startOver() throws it away.
        if (isWebPageReply(info) && !isWebPageName(this.fileName)) throw fail(WEB_PAGE_INSTEAD, false);
        const sameFile = info.size === saved.size && sameValidators(saved.etag, saved.lastModified, info.etag, info.lastModified);
        throw fail(sameFile && !info.resumable ? NO_RESUME : ADDRESS_CHANGED, false);
      } catch (err) {
        if (signal.aborted) throw err;
        const transport = isTransport(err);
        if (!transport && !(err instanceof HttpError && err.retryable)) throw err;
        const reason = !transport ? null : saved && isNoRoute(err) ? "network" : "server";
        if (reason !== "network" && ++failures <= this.tuning.startRetries) {
          await sleep(this.#backoff(failures), signal); // a DNS hiccup, a 502, a busy server: try again shortly
          continue;
        }
        if (!reason || (reason === "server" && !saved)) throw err; // a new download that can't reach its server fails
        const info = await this.#waitUntilReachable(reason, err, saved, signal);
        if (info) return info;
        failures = 0; // the server answers again, with an HTTP error: ask it the normal way
      }
    }
  }

  /**
   * Wait until the server answers again. Resolves with its answer, or null when it answers with an HTTP error (the
   * usual rules then deal with that). Rejects when the limit is reached or the download is paused or cancelled.
   */
  async #waitUntilReachable(reason, cause, expect, signal) {
    let last = cause;
    let delay = this.tuning.waitProbeBaseMs;
    let waited = 0;
    let sinceReason = 0;
    let mismatches = 0;
    try {
      this.waiting = reason;
      this.speed = 0;
      await this.#saveState(true);
      for (;;) {
        const planned = delay * (0.8 + Math.random() * 0.4); // many downloads must not all look in the same instant
        const started = Date.now();
        await this.#pokeOrSleep(planned, signal);
        const took = Math.max(0, Math.min(Date.now() - started, planned)); // time asleep is not time waited
        waited += took;
        sinceReason += took;
        let now = reason;
        try {
          const info = await probe(this.url, { headers: this.headers, signal, timeoutMs: this.tuning.waitProbeTimeoutMs });
          if (!expect || continues(expect, info)) return info;
          if (++mismatches >= 2) throw fail(isWebPageReply(info) && !isWebPageName(this.fileName) ? WEB_PAGE_INSTEAD : FILE_CHANGED, false);
        } catch (err) {
          if (signal.aborted) throw err;
          if (err instanceof HttpError) return null; // the server answers again
          if (!isTransport(err)) throw err;
          last = err;
          now = isNoRoute(err) ? "network" : "server";
        }
        if (now !== reason) {
          reason = now;
          sinceReason = 0;
          this.waiting = reason;
        }
        const limit = reason === "network" ? this.tuning.networkWaitMs : this.tuning.serverWaitMs;
        if (sinceReason >= limit || waited >= this.tuning.networkWaitMs) throw gaveUp(reason, last, this.tuning);
        delay = Math.min(this.tuning.waitProbeCapMs, delay * 2);
      }
    } finally {
      this.waiting = null;
    }
  }

  /** Sleep `ms`, or less when nudged. A nudge that came while nothing slept ends the next sleep at once. */
  #pokeOrSleep(ms, signal) {
    if (this.#poked) {
      this.#poked = false;
      return signal.aborted ? Promise.reject(signal.reason) : Promise.resolve();
    }
    return new Promise((resolve, reject) => {
      const finish = (settle, value) => {
        clearTimeout(timer);
        signal.removeEventListener("abort", onAbort);
        this.#poke = null;
        settle(value);
      };
      const onAbort = () => finish(reject, signal.reason);
      const timer = setTimeout(() => finish(resolve), ms);
      this.#poke = () => finish(resolve);
      if (signal.aborted) onAbort();
      else signal.addEventListener("abort", onAbort, { once: true });
    });
  }

  /** After a wake (the tick saw a gap): replace every connection, end every back-off wait, and a wait looks now. */
  nudge() {
    this.#lastProgressAt = Date.now(); // what was silent before says nothing about now
    for (const seg of this.#active) {
      seg.wake?.abort();
      if (seg.attempt) {
        seg.recycled = true;
        seg.attempt.abort();
      }
    }
    if (this.#poke) this.#poke();
    else this.#poked = true;
  }

  /** The ranges to go on with, or null to begin at zero. Read again: the server may have been waited for a long time. */
  async #loadSegments(signal) {
    const saved = await this.#progressOnDisk(signal);
    if (saved && continues(saved, this)) return saved.segments.sort((a, b) => a.start - b.start);
    if (hasProgress(saved)) throw fail(ADDRESS_CHANGED, false); // kept: only startOver() throws progress away
    return null;
  }

  #saveState(force = false) {
    if (!this.#tracking || !this.segments.length) return this.#saving;
    const now = Date.now();
    if (!force && now - this.#lastSave < SAVE_INTERVAL_MS) return this.#saving;
    this.#lastSave = now;
    const data = JSON.stringify({
      version: 1, url: this.url, size: this.size, etag: this.etag, lastModified: this.lastModified,
      segments: serializeSegments(this.segments),
    });
    const { metaPath } = this;
    this.#saving = this.#saving
      .then(() => replaceFile(metaPath, data, { forMs: force ? this.tuning.saveTryMs : 0 }))
      .catch((err) => this.emit("warning", err));
    return this.#saving;
  }

  #tick() {
    const now = Date.now(); // the wall clock: a gap means the machine slept
    if (this.#lastTick && now - this.#lastTick > this.tuning.wakeGapMs) this.nudge();
    const seconds = (now - this.#lastTick) / 1000;
    if (seconds <= 0) return;
    const flowing = this.#windowBytes > 0;
    const instant = this.#windowBytes / seconds;
    this.speed = this.speed ? this.speed * 0.7 + instant * 0.3 : instant;
    this.#windowBytes = 0;
    this.#lastTick = now;
    if (this.#reschedule) this.#watchConnections(now, seconds, flowing);
    if (this.status === "downloading" && !this.waiting) this.#saveState(); // nothing changes while waiting
    this.emit("progress", this);
  }

  /** Segmented mode, once a second: measure each connection, recycle stalls, regain refused connections. */
  #watchConnections(now, seconds, flowing) {
    const measured = [];
    for (const seg of this.#active) {
      const instant = (seg.windowBytes ?? 0) / seconds;
      seg.windowBytes = 0;
      if (now - seg.activeSince >= 1500) {
        seg.speed = seg.speed === undefined ? instant : seg.speed * 0.5 + instant * 0.5;
        measured.push(seg.speed);
      }
      const quietFor = now - Math.max(seg.lastDataAt ?? 0, seg.attemptStart ?? 0);
      const othersCanHelp = flowing || this.#active.size < this.#limit;
      if (othersCanHelp && seg.attempt && quietFor > STALL_MS && !isDone(seg)) {
        seg.stalled = true; // data flows elsewhere (or slots are idle) but not here: reconnect it
        seg.attempt.abort();
      }
    }
    if (measured.length >= 2) {
      measured.sort((a, b) => a - b);
      const median = measured[Math.floor(measured.length / 2)];
      this.#connSpeed = this.#connSpeed ? this.#connSpeed * 0.8 + median * 0.2 : median;
    }
    if (this.#limit < this.connections && now - this.#lastCappedAt > this.tuning.recoverMs) {
      this.#limit++; // the server refused connections earlier; probe whether it allows one more now
      this.#lastCappedAt = now;
    }
    this.#reschedule();
  }

  /** A reply didn't fit this file. Ask the server again: has the file itself changed? One probe answers a burst. */
  #remoteChanged(signal) {
    const now = Date.now();
    if (!this.#changeCheck || now - this.#changeCheckAt > this.tuning.recoverMs) {
      this.#changeCheckAt = now;
      this.#changeCheck = probe(this.url, { headers: this.headers, signal }).then(
        // The same rule Resume uses (continues), so the answer is always the one Resume would give.
        (info) => (info.size !== null && info.size !== this.size) || !sameValidators(this.etag, this.lastModified, info.etag, info.lastModified),
        () => false, // can't tell: treat the reply as that connection's problem
      );
    }
    return this.#changeCheck;
  }

  /**
   * A redirect target answered a range with an HTTP error: its signature may have run out. Ask the download's own address
   * again. True when it now points somewhere else for the same file (finalUrl is replaced), or another connection found
   * that already. One question answers a burst, at most one per recoverMs, and none about a target that just arrived.
   */
  #freshTarget(used, signal) {
    if (!used || used === new URL(this.url).href) return Promise.resolve(false); // no redirect: nothing to ask again
    if (this.finalUrl !== used) return Promise.resolve(true); // already replaced: try the new one
    const now = Date.now();
    if (this.#retarget && now - this.#retargetAt <= this.tuning.recoverMs) {
      return this.#retargetFor === used ? this.#retarget : Promise.resolve(false);
    }
    this.#retargetAt = now;
    this.#retargetFor = used;
    const expect = { size: this.size, etag: this.etag, lastModified: this.lastModified };
    this.#retarget = probe(this.url, { headers: this.headers, signal }).then(
      (info) => {
        if (info.finalUrl === used || !continues(expect, info)) return false;
        if (this.finalUrl === used) this.finalUrl = info.finalUrl;
        for (const seg of this.segments) seg.failures = 0; // refusals by the old target say nothing about the new one
        return true;
      },
      () => false, // can't tell: the usual rules count the failure
    );
    return this.#retarget;
  }

  /** End this worker and put its range back in the pool, running with one connection fewer for now. */
  #handBack() {
    this.#limit = Math.max(1, this.#active.size - 1);
    this.#lastCappedAt = Date.now();
  }

  /** Another connection is working, and some connection wrote a byte within quietLimitMs. */
  #othersAreWriting() {
    return this.#active.size > 1 && Date.now() - this.#lastProgressAt <= this.tuning.quietLimitMs;
  }

  #backoff(failures) {
    return Math.min(this.tuning.retryCapMs, this.tuning.retryBaseMs * 2 ** failures);
  }

  /** Expected speed of a fresh connection: the typical connection, not the slowest. */
  #helperSpeed() {
    return Math.max(this.#connSpeed || this.speed / Math.max(1, this.#active.size), MIN_HELPER_SPEED);
  }

  #setStatus(status) {
    if (this.status === status) return;
    this.status = status;
    this.emit("status", status, this);
  }
}

/** Write a file whole or not at all. */
const replaceFile = (path, data, tries) =>
  withTries(async () => {
    await writeFile(`${path}.tmp`, data);
    await rename(`${path}.tmp`, path);
  }, tries);

/**
 * Reserve "name.ext", then "name (1).ext", … by creating the .part file exclusively. A progress file left behind under
 * that name is removed; a name whose old progress file can't be removed is not used. The .part comes first: only who
 * holds the name may remove its progress file, and an empty .part fits no progress.
 */
async function claimName(dir, name, tries) {
  const dot = name.lastIndexOf(".");
  const stem = dot > 0 ? name.slice(0, dot) : name;
  const ext = dot > 0 ? name.slice(dot) : "";
  for (let i = 0; i < 1000; i++) {
    const candidate = i === 0 ? name : `${stem} (${i})${ext}`;
    if (await exists(join(dir, candidate))) continue;
    const part = join(dir, `${candidate}.part`);
    const key = nameKey(join(dir, candidate));
    if (tidying.has(key)) continue; // the files of an older download of that name are being removed
    let fh;
    try {
      fh = await open(part, "wx+");
    } catch (err) {
      if (err.code !== "EEXIST") throw err;
      continue;
    }
    try {
      if (tidying.has(key)) throw new Error("Its old files are being removed"); // that began while the .part was created
      for (const path of [`${part}.dsm.tmp`, `${part}.dsm`]) await removeFile(path, tries);
      if (await exists(join(dir, candidate))) throw new Error("The name is taken"); // by a download that finished meanwhile
      return { name: candidate, fh };
    } catch (err) {
      await fh.close();
      await removeFile(part, { forMs: tries.forMs }).catch(() => {}); // empty and in nobody's way: the next name is free of it
      if (tries.signal.aborted) throw err;
    }
  }
  throw new Error(`No free file name for ${name}`);
}
