// Download queue: concurrency limit, global speed limit, persistence across restarts.
import { EventEmitter } from "node:events";
import { chmod, lstat, mkdir, rename, rm, writeFile } from "node:fs/promises";
import { join } from "node:path";
import { Download, parseLink, withoutSecrets } from "./download.js";
import { isInUse, isMissing, readJson, withTries } from "./files.js";
import { limitAt, normalizeSchedule, stamp, startDue, stopDue, stopFor, unstamp, wallClock } from "./schedule.js";
import { Throttle } from "./throttle.js";
import { parseChecksum } from "./checksum.js";

const ACTIVE = new Set(["connecting", "downloading"]);
// A clock that went back by more than this was wrong: what was dealt with "later than now" is forgotten. Less is a
// daylight-saving hour or a correction, and nothing runs twice because of it.
const CLOCK_JUMP_MS = 3 * 3_600_000;
const FORWARDED_HEADERS = new Set(["cookie", "referer", "user-agent", "authorization"]);
const clamp = (n, lo, hi) => Math.min(hi, Math.max(lo, Math.round(Number(n) || lo)));
/** What the list file holds when we wrote it: its downloads, and none of them something else than a record. */
const isList = ({ downloads }) => downloads === undefined || (Array.isArray(downloads) && downloads.every((d) => d !== null && typeof d === "object"));
const badRequest = (message) => Object.assign(new Error(message), { status: 400 });

/** Keep only headers that help a server recognise the browser session, rejecting header injection. */
export function pickHeaders(headers = {}) {
  const out = {};
  for (const [key, value] of Object.entries(headers ?? {})) {
    const name = key.toLowerCase();
    if (FORWARDED_HEADERS.has(name) && typeof value === "string" && value && !/[\r\n]/.test(value)) out[name] = value;
  }
  return out;
}

export class DownloadManager extends EventEmitter {
  #downloads = new Map();
  #saveTimer = null;
  #saving = Promise.resolve();
  #pumping = false;
  #pumpAgain = false;
  #unread = false; // the list on disk is there but was not read: it is never written over
  #closing = false; // set by shutdown(): nothing new starts after it
  #scheduledLimit = null; // the limit the schedule asks for now; null outside its hours
  #limitChosen = false; // a limit was set by hand during those hours: it holds until the schedule changes
  #shape = null; // the schedule's times at the last tick; null before the first

  /** `now`: tests give the time; the server uses the system's. */
  constructor({ dataDir, downloadDir, settings = {}, now = () => new Date() }) {
    super();
    this.dataDir = dataDir;
    this.now = now;
    this.settings = { maxConcurrent: 3, connections: 8, globalSpeedLimit: 0, downloadDir, ...settings, schedule: normalizeSchedule(settings.schedule) };
    this.throttle = new Throttle(this.settings.globalSpeedLimit);
  }

  /** The overall limit in force: the schedule's during its hours, unless one was set by hand since they began. */
  get speedLimit() {
    return this.#scheduledLimit !== null && !this.#limitChosen ? this.#scheduledLimit : this.settings.globalSpeedLimit;
  }

  /** True while the limit in force is the schedule's. */
  get limitScheduled() {
    return this.#scheduledLimit !== null && !this.#limitChosen;
  }

  #applyLimit() {
    if (this.throttle.rate !== this.speedLimit) this.throttle.setRate(this.speedLimit); // setting it empties the bucket
  }

  get file() {
    return join(this.dataDir, "downloads.json");
  }

  /**
   * Read the saved list and settings. No file is a first run. A damaged one is kept under another name, with a warning,
   * and the list starts empty. One that can't be read throws, and then nothing is written over it.
   */
  async load() {
    await mkdir(this.dataDir, { recursive: true });
    this.#unread = true;
    const { state, value: data, error } = await readJson(this.file, { valid: isList });
    if (state === "unreadable") throw this.#cantRead(error);
    if (state === "damaged") await this.#setAside();
    if (state !== "read") {
      this.#unread = false;
      return;
    }
    if (data.settings) {
      try {
        this.updateSettings(data.settings, { persist: false });
      } catch (err) {
        this.emit("warning", err); // a schedule edited by hand into something unreadable: everything else still loads
        this.updateSettings({ ...data.settings, schedule: undefined }, { persist: false });
      }
      // What the schedule dealt with last is the engine's own note, not a setting: taken from the file, never from the API.
      for (const key of ["lastStart", "lastStop"]) {
        if (unstamp(data.settings.schedule?.[key]) !== null) this.settings.schedule[key] = data.settings.schedule[key];
      }
    }
    let changed = false;
    for (const record of data.downloads ?? []) {
      // Anything interrupted comes back paused; the .part.dsm sidecar knows where to resume.
      const status = ["completed", "error", "cancelled"].includes(record.status) ? record.status : "paused";
      const received = status === "cancelled" ? 0 : record.received; // lists saved by 1.2.0 kept it
      let headers = record.headers;
      if (status === "completed") {
        headers = withoutSecrets(record.headers); // lists from before 1.3.0 kept the cookies of finished downloads
        changed ||= Object.keys(headers).length !== Object.keys(record.headers ?? {}).length;
      }
      this.#track(new Download({ ...record, status, received, headers }, { globalThrottle: this.throttle }));
    }
    this.#unread = false; // everything in the file was taken in: from here on it may be written
    if (changed) await this.flush(); // write the list back without them now, not at the next change
  }

  #cantRead(err) {
    const reason = isInUse(err) ? `Another program is using ${this.file}.` : `${this.file}: ${err.message}.`;
    return Object.assign(new Error(`Your download list can't be read right now. ${reason} Nothing was changed: start again when it can be read.`), {
      code: "DSM_LIST_UNREADABLE",
      cause: err,
    });
  }

  #cantSave(err) {
    return Object.assign(
      new Error(`Your download list could NOT be saved: ${this.file} can't be written (${err.message}). What changed since it was last saved is lost.`),
      { code: "DSM_LIST_UNSAVED", cause: err },
    );
  }

  /** Keep a damaged list as downloads-damaged-<time>.json, never over another file. */
  async #setAside() {
    const time = stamp(wallClock(this.now())).replace(/\D/g, "");
    let kept;
    try {
      kept = await withTries(async () => {
        for (let i = 1; ; i++) {
          const path = join(this.dataDir, `downloads-damaged-${time}${i > 1 ? `-${i}` : ""}.json`);
          const taken = await lstat(path).then(() => true, (err) => {
            if (isMissing(err)) return false;
            throw err;
          });
          if (taken) continue;
          await rename(this.file, path);
          return path;
        }
      });
    } catch (err) {
      throw this.#cantRead(err);
    }
    this.emit("warning", new Error(`Your download list was damaged. It was kept as ${kept}. The list starts empty.`));
  }

  list() {
    return [...this.#downloads.values()].map((d) => d.toJSON());
  }

  get(id) {
    return this.#downloads.get(id) ?? null;
  }

  add({ url, fileName, dir, connections, speedLimit, headers, checksum, start = true } = {}) {
    const expected = parseChecksum(checksum);
    if (expected.problem) throw badRequest(expected.problem);
    let parsed;
    try {
      parsed = new URL(url);
    } catch {
      throw badRequest("That isn't a valid link");
    }
    if (parsed.protocol !== "http:" && parsed.protocol !== "https:") throw badRequest("Only http and https links are supported");
    const download = new Download(
      {
        url: parsed.href,
        suggestedName: fileName,
        dir: dir || this.settings.downloadDir,
        connections: connections ?? this.settings.connections,
        speedLimit,
        headers: pickHeaders(headers),
        checksum: expected.checksum,
        checksumFrom: "you",
        status: start ? "queued" : "paused",
      },
      { globalThrottle: this.throttle },
    );
    this.#track(download);
    this.#persist();
    this.#pump();
    return download;
  }

  async pause(id) {
    await this.#require(id).pause();
  }

  resume(id) {
    const download = this.#require(id);
    download.queue();
    this.#pump();
    return download;
  }

  async cancel(id) {
    await this.#require(id).cancel();
  }

  /**
   * Give a download a new address (Download.rebind). A running or queued download is paused for the check, and goes on
   * afterwards: with the new address when the check passed, with the old one when not. Headers pass the same filter
   * as add()'s.
   */
  async rebind(id, { url, headers, resume = true } = {}) {
    const download = this.#require(id);
    parseLink(url); // a link that can't be used stops nothing
    const { cancels } = download; // a cancel that comes from here on is the last word: nothing queues the download again
    const wasActive = download.isRunning || download.status === "queued"; // the pump must not start it during the check
    if (wasActive) await download.pause();
    let check;
    try {
      check = await download.rebind({ url, headers: pickHeaders(headers) });
    } catch (err) {
      if (wasActive && download.cancels === cancels) {
        download.queue();
        this.#pump();
      }
      throw err;
    }
    await this.flush(); // the new address and its sign-in are on disk before anything else happens
    if (resume && download.cancels === cancels) {
      download.queue();
      this.#pump();
    }
    return { download, check };
  }

  /** Download again from the beginning, under the same name. What is on disk is discarded when the new run begins. */
  async restart(id) {
    const download = this.#require(id);
    const { cancels } = download;
    if (download.isRunning) await download.pause();
    if (download.cancels !== cancels) return download; // cancelled while it was being paused
    download.startOver(); // refuses a complete download
    download.queue();
    this.#pump();
    return download;
  }

  async remove(id, { deleteFile = false } = {}) {
    const download = this.#require(id);
    // Again when it was resumed meanwhile: a download that leaves the list doesn't go on running.
    do {
      if (download.status !== "completed") await download.cancel();
    } while (download.isRunning && download.status !== "completed"); // called by a listener, a complete one has not quite ended
    // Checked again: a download that finished while being cancelled is a complete file now.
    if (download.status === "completed" && deleteFile) await rm(download.targetPath, { force: true });
    for (const event of ["status", "details"]) download.removeAllListeners(event); // a file that can't be removed is still told
    this.#downloads.delete(id);
    this.#persist();
  }

  /** Queue everything that is paused or failed. Returns how many that were. */
  resumeAll() {
    const waiting = [...this.#downloads.values()].filter((d) => d.status === "paused" || d.status === "error");
    for (const d of waiting) d.queue();
    this.#pump();
    return waiting.length;
  }

  /** Pause everything that is running or waiting for a slot. */
  async pauseAll() {
    await Promise.all([...this.#downloads.values()].filter((d) => d.isRunning || d.status === "queued").map((d) => d.pause()));
  }

  /**
   * Carry out the schedule. The server calls this once a second; tests call it after setting their clock. Each call
   * compares the clock with what was already dealt with, so a computer that slept, a clock that was changed and a call
   * that came late are one case: "what is due now?".
   */
  tick() {
    const s = this.settings.schedule;
    const now = wallClock(this.now());
    let changed = false;

    // An edited schedule counts from now: nothing that was due before the edit runs because of the edit.
    const shape = `${s.start} ${s.stop}`;
    const first = this.#shape === null;
    if (!first && shape !== this.#shape) {
      s.lastStart = s.lastStop = stamp(now);
      changed = true;
    }
    this.#shape = shape;
    for (const key of ["lastStart", "lastStop"]) {
      if (unstamp(s[key]) !== null && unstamp(s[key]) - now > CLOCK_JUMP_MS) {
        s[key] = stamp(now);
        changed = true;
      }
    }
    const done = (key, at) => unstamp(s[key]) !== null && unstamp(s[key]) >= at;
    const stop = stopDue(s, now);
    const start = startDue(s, now);
    const stopNew = stop !== null && !done("lastStop", stop) ? stop : null;
    const startNew = start !== null && !done("lastStart", start) ? start : null;

    let starting = false;
    if (startNew !== null) {
      s.lastStart = stamp(startNew);
      changed = true;
      const until = stopFor(s, startNew);
      // In time: before its stop; with no stop, within the grace (an hour).
      starting = until !== null ? now < until : now - startNew <= s.lateStartMinutes * 60_000;
      if (starting) {
        const count = this.resumeAll();
        this.emit("schedule", count ? `Scheduled start: ${count} download${count === 1 ? "" : "s"}.` : "Scheduled start: there was nothing to download.");
      } else {
        this.emit("schedule", `The scheduled start at ${s.start} was missed: the computer was asleep or off, or the server wasn't running.`);
      }
    }
    if (stopNew !== null) {
      s.lastStop = stamp(stopNew);
      changed = true;
      // Nothing to stop on the first tick (nothing ran before the server started), or when a later start has just begun.
      const moot = first || (starting && startNew > stopNew);
      if (!moot && [...this.#downloads.values()].some((d) => d.isRunning || d.status === "queued")) {
        this.emit("schedule", "Scheduled stop: the downloads are paused.");
        this.pauseAll().catch((err) => this.emit("warning", err));
      }
    }

    // The limit of the hour, every tick, so nothing depends on catching the moment a rule begins or ends.
    const limit = limitAt(s.limits, now)?.bytesPerSecond ?? null;
    if (limit !== this.#scheduledLimit) {
      this.#scheduledLimit = limit;
      this.#limitChosen = false; // a new hour of the schedule: its limit applies again
      this.#applyLimit();
    }
    if (changed) this.#persist();
  }

  async configure(id, { connections, speedLimit, checksum } = {}) {
    const download = this.#require(id);
    if (checksum !== undefined) {
      const expected = parseChecksum(checksum); // "" or null takes it back
      if (expected.problem) throw badRequest(expected.problem);
      await download.expect(expected.checksum);
    }
    if (connections !== undefined) download.setConnections(connections);
    if (speedLimit !== undefined) download.setSpeedLimit(Math.max(0, Number(speedLimit) || 0));
    this.#persist();
    return download;
  }

  updateSettings(patch = {}, { persist = true } = {}) {
    const s = this.settings;
    // First, before anything is changed: a schedule that can't be read refuses the whole request (400).
    const schedule = patch.schedule === undefined ? null : normalizeSchedule(patch.schedule);
    if (patch.maxConcurrent !== undefined) s.maxConcurrent = clamp(patch.maxConcurrent, 1, 16);
    if (patch.connections !== undefined) s.connections = clamp(patch.connections, 1, 32);
    if (patch.globalSpeedLimit !== undefined) {
      s.globalSpeedLimit = Math.max(0, Number(patch.globalSpeedLimit) || 0);
      this.#limitChosen = this.#scheduledLimit !== null; // set by hand: it applies now, also during a scheduled limit's hours
      this.#applyLimit();
    }
    if (typeof patch.downloadDir === "string" && patch.downloadDir.trim()) s.downloadDir = patch.downloadDir.trim();
    if (schedule) {
      const { lastStart, lastStop } = s.schedule; // what was dealt with is the engine's own note: kept, never taken from a request
      s.schedule = { ...schedule, ...(lastStart ? { lastStart } : {}), ...(lastStop ? { lastStop } : {}) };
    }
    if (persist) this.#persist();
    this.#pump();
    return { ...s };
  }

  /** Hash a finished download's file and compare it with its checksum. Answers at once; the list shows the progress. */
  verify(id) {
    const download = this.#require(id);
    if (download.status !== "completed") throw Object.assign(new Error("Only a finished download can be checked"), { status: 409 });
    download.checkNow().catch((err) => this.emit("warning", err));
    return download;
  }

  /** Pause everything that is running, start nothing new, and write the list to disk. */
  async shutdown() {
    this.#closing = true; // #pump starts nothing from here on; queued downloads stay queued
    for (const d of this.#downloads.values()) d.stopChecking(); // a check asked for by hand ends with the app
    await Promise.all([...this.#downloads.values()].map(async (d) => {
      if (d.isRunning) await d.pause();
      await d.settled();
    }));
    await this.flush({ last: true });
  }

  /** Write the list. `last`: nothing comes after it, so it is tried for two seconds, and a failure says what it means. */
  flush({ last = false } = {}) {
    clearTimeout(this.#saveTimer);
    if (this.#unread) return this.#saving; // what is on disk was never seen: it stays
    const data = JSON.stringify(
      { version: 1, settings: this.settings, downloads: [...this.#downloads.values()].map((d) => d.toRecord()) },
      null,
      2,
    );
    const tmp = `${this.file}.tmp`;
    const write = async () => {
      // Readable by its owner only (Linux and macOS; on Windows the folder's own permissions apply).
      await mkdir(this.dataDir, { recursive: true, mode: 0o700 });
      await writeFile(tmp, data, { mode: 0o600 });
      await chmod(tmp, 0o600).catch(() => {}); // the mode above applies only when the file is created
      await rename(tmp, this.file);
    };
    this.#saving = this.#saving
      .then(() => withTries(write, { forMs: last ? undefined : 0 }))
      .catch((err) => this.emit("warning", last ? this.#cantSave(err) : err));
    return this.#saving;
  }

  #require(id) {
    const download = this.#downloads.get(id);
    if (!download) throw Object.assign(new Error(`Unknown download ${id}`), { status: 404 });
    return download;
  }

  #track(download) {
    this.#downloads.set(download.id, download);
    download.on("status", () => {
      this.#persist();
      this.#pump();
      this.emit("change", download);
    });
    download.on("details", () => {
      this.#persist();
      this.#pump(); // a download that is only being checked no longer takes a place
      this.emit("change", download);
    });
    download.on("warning", (err) => this.emit("warning", err));
  }

  #persist() {
    clearTimeout(this.#saveTimer);
    this.#saveTimer = setTimeout(() => this.flush(), 300);
    this.#saveTimer.unref?.();
  }

  /** Start queued downloads, oldest first, while slots are free. Re-entrant safe. */
  #pump() {
    if (this.#closing) return;
    if (this.#pumping) {
      this.#pumpAgain = true;
      return;
    }
    this.#pumping = true;
    try {
      do {
        this.#pumpAgain = false;
        const all = [...this.#downloads.values()];
        let running = all.filter((d) => ACTIVE.has(d.status) && !d.verifying).length;
        for (const d of all) {
          if (running >= this.settings.maxConcurrent) break;
          if (d.status === "queued" && !d.isRunning) {
            running++;
            d.start().catch((err) => this.emit("warning", err)); // it reports its own failures; this one would be a bug, not a crash
          }
        }
      } while (this.#pumpAgain);
    } finally {
      this.#pumping = false;
    }
  }
}
