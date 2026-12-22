// For the tests of files that can't be read or removed for a moment. Real ones: on Windows another process has the file
// open; elsewhere, where an open file is in nobody's way, its permissions say no. No tests in here.
import { spawn } from "node:child_process";
import { chmod, stat } from "node:fs/promises";
import { dirname } from "node:path";

const WINDOWS = process.platform === "win32";
/** For the `skip` of a test: root reads and removes everything. */
export const asRoot = process.getuid?.() === 0 && "permissions don't stop root";
/** For the `skip` of a test about a single file that can't be removed: elsewhere the whole folder decides that. */
export const notWindows = !WINDOWS && "only Windows keeps one open file from being removed";

const HOLD = `
$ErrorActionPreference = 'Stop'
for ($try = 0; ; $try++) {
  try { $file = [IO.File]::Open($env:DSM_HOLD, 'Open', 'Read', $env:DSM_SHARE); break }
  catch { if ($try -ge 100) { throw }; Start-Sleep -Milliseconds 50 }
}
[Console]::Out.WriteLine('held')
[void][Console]::In.ReadLine()
$file.Dispose()`;

/**
 * Run `fn(release)` while `path` can't be read (and not removed either), or with `reader`, while it can be read but not
 * removed. release() ends that early.
 */
export async function whileInUse(path, { reader = false } = {}, fn) {
  const free = await (WINDOWS ? hold(path, reader ? "ReadWrite" : "None") : forbid(reader ? dirname(path) : path, reader ? 0o555 : 0));
  let released = null;
  const release = () => (released ??= free()); // once: the file may be gone by the end
  try {
    return await fn(release);
  } finally {
    await release();
  }
}

function hold(path, share) {
  return new Promise((resolve, reject) => {
    const env = { ...process.env, DSM_HOLD: path, DSM_SHARE: share };
    const child = spawn("powershell", ["-NoProfile", "-NonInteractive", "-Command", HOLD], { env, stdio: ["pipe", "pipe", "inherit"] });
    const ended = new Promise((done) => child.once("exit", done));
    child.stdin.on("error", () => {}); // it ended by itself: nothing is left to release
    child.once("error", reject);
    ended.then(() => reject(new Error(`${path} could not be held open`)));
    child.stdout.once("data", () => resolve(() => {
      child.stdin.end(); // also when this process dies: nothing stays open
      return ended;
    }));
  });
}

async function forbid(path, mode) {
  const before = (await stat(path)).mode & 0o777;
  await chmod(path, mode);
  return () => chmod(path, before);
}
