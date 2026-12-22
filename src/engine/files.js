// Files that can't be read or removed for a moment: another program holds them, or access is denied. Such a file is
// never taken for one that isn't there, because what follows "not there" is a new, empty one in its place.
import { lstat, readFile, unlink } from "node:fs/promises";
import { sleep } from "./throttle.js";

const TRY_MS = 2000; // how long a file that is in the way is tried again
const EVERY_MS = 100;
const EQUAL_READS = 3; // content that isn't what we write counts as damaged after this many equal reads

/** "Not found", and nothing else, means that a file isn't there. */
export const isMissing = (err) => err?.code === "ENOENT" || err?.code === "ENOTDIR";
/** Another program has the file open in a way that keeps everyone else out (a sharing violation on Windows). */
export const isInUse = (err) => err?.code === "EBUSY";

/**
 * Do `action` until it works, for about `forMs`; then its last error. A stop (`signal`) ends the tries after the one
 * that is running. `onRetry` is called when a try failed and another one follows.
 */
export async function withTries(action, { signal, forMs = TRY_MS, onRetry } = {}) {
  const until = performance.now() + forMs;
  for (;;) {
    try {
      return await action();
    } catch (err) {
      if (performance.now() >= until) throw err;
    }
    onRetry?.();
    await sleep(EVERY_MS, signal);
  }
}

/**
 * Read a JSON file of ours. Resolves with one of
 *   { state: "read", value }
 *   { state: "missing" }            it isn't there
 *   { state: "damaged" }            it can be read, but it isn't an object that `valid` accepts, three times the same
 *   { state: "unreadable", error }  anything else, for about `forMs`
 * and rejects only when `signal` stops it.
 */
export async function readJson(path, { valid = () => true, signal, forMs = TRY_MS } = {}) {
  const until = performance.now() + forMs;
  let before = null;
  let equal = 0;
  let late = 0;
  for (;;) {
    signal?.throwIfAborted();
    let text = null;
    let error = null;
    try {
      text = await readFile(path, "utf8");
    } catch (err) {
      if (isMissing(err)) return { state: "missing" };
      error = err;
    }
    if (error === null) {
      try {
        const value = JSON.parse(text);
        if (value !== null && typeof value === "object" && !Array.isArray(value) && valid(value)) return { state: "read", value };
      } catch {
        // not JSON, or values `valid` can't even look at: judged below, when it stays the same
      }
      equal = text === before ? equal + 1 : 1;
      if (equal >= EQUAL_READS) return { state: "damaged" };
    } else equal = 0;
    before = text;
    // Content that was read near the end still gets its equal reads: a few more tries, not another two seconds.
    if (performance.now() >= until && (error || ++late >= EQUAL_READS)) {
      return { state: "unreadable", error: error ?? new Error("It changes all the time.") };
    }
    await sleep(EVERY_MS, signal);
  }
}

/**
 * Remove a file and make sure it is gone; one that isn't there is. Rejects with the reason when it stays. It is removed
 * once: whatever has the name after that may be somebody's new file, so from then on this only waits.
 */
export function removeFile(path, options) {
  let removed = false;
  return withTries(async () => {
    if (!removed) {
      try {
        await unlink(path);
      } catch (err) {
        if (!isMissing(err)) throw err;
      }
      removed = true;
    }
    // On Windows a name can outlive its removal while another program has the file open.
    const left = await lstat(path).then(() => new Error("It is still there."), (err) => (isMissing(err) ? null : err));
    if (left) throw left;
  }, options);
}
