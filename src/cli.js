#!/usr/bin/env node
// Command-line downloads with the same engine. Re-running the same command resumes.
import { readdir, stat } from "node:fs/promises";
import { join, resolve } from "node:path";
import { parseArgs } from "node:util";
import { Download, PROGRESS_DAMAGED, parseLink, progressUnreadable, validProgress } from "./engine/download.js";
import { parseChecksum } from "./engine/checksum.js";
import { isMissing, readJson } from "./engine/files.js";
import { probe, sanitizeFileName } from "./engine/http-client.js";
import { isMain } from "./is-main.js";
import { formatBytes } from "../public/format.js";

const USAGE = `Usage: node src/cli.js <url> [options]

Options:
  -c, --connections <n>  parallel connections (1-32, default 8)
  -o, --out <dir>        output directory (default: current directory)
  -n, --name <file>      file name (default: from the server)
  -l, --limit <rate>     speed limit per second, e.g. 500k, 2m (default: unlimited)
      --continue         continue the unfinished download of this name with this (new) link, if it gives the same file
      --restart          download from the beginning, discarding what is there of an unfinished one of this name
      --checksum <value> what the file should hash to (SHA-256, SHA-512, SHA-384, SHA-1 or MD5);
                         exit code 3 when the finished file doesn't match
  -h, --help             show this help`;

export function parseSize(text) {
  const match = /^(\d+(?:\.\d+)?)\s*([kmg]?)i?b?$/i.exec(String(text).trim());
  if (!match) throw new Error(`Invalid size: ${text}`);
  return Math.round(Number(match[1]) * 1024 ** ["", "k", "m", "g"].indexOf(match[2].toLowerCase()));
}

// One implementation for the CLI and the web page.
export { formatBytes };

const formatEta = (seconds) =>
  seconds === null ? "--:--" : `${Math.floor(seconds / 60)}:${String(Math.floor(seconds % 60)).padStart(2, "0")}`;

// Text from servers and files goes to the terminal: drop line breaks and control characters so it can't
// forge or hide output lines.
const printable = (text) =>
  String(text ?? "")
    .replace(/\n|\r/g, "")
    .replace(/[\u0000-\u001f\u007f-\u009f\u200b-\u200f\u202a-\u202e\u2066-\u2069]/g, "");

const SIDECAR = ".part.dsm";
// Refusals that mean the new link gives another file: starting over is the way on.
const ANOTHER_FILE = new Set(["different-size", "different-version", "different-content", "not-resumable", "web-page"]);

/**
 * The progress file of an unfinished download of `name` in `dir`, whatever link it was started with: what readJson says.
 * Without its .part a progress file is a leftover, and counts as missing.
 */
async function readSidecar(dir, name) {
  const gone = await stat(join(dir, `${name}.part`)).then(() => false, isMissing);
  return gone ? { state: "missing" } : readJson(join(dir, `${name}${SIDECAR}`), { valid: validProgress });
}

/**
 * The unfinished download in `dir` that was started from `url`, as { name }; null if none. `inUse` names one that couldn't
 * be looked at when no other matched. All are read at the same time, so files in use cost two seconds together.
 */
async function unfinishedFrom(dir, url) {
  let files;
  try {
    files = await readdir(dir);
  } catch {
    return { name: null }; // no such folder, or none that can be listed: nothing to continue there
  }
  const names = files.filter((f) => f.endsWith(SIDECAR)).map((f) => f.slice(0, -SIDECAR.length));
  const found = await Promise.all(names.map((name) => readSidecar(dir, name)));
  const at = found.findIndex(({ value }) => value?.url === url);
  return { name: names[at] ?? null, inUse: names[found.findIndex(({ state }) => state === "unreadable")] };
}

async function main() {
  const { values, positionals } = parseArgs({
    allowPositionals: true,
    options: {
      connections: { type: "string", short: "c", default: "8" },
      out: { type: "string", short: "o", default: "." },
      name: { type: "string", short: "n" },
      limit: { type: "string", short: "l", default: "0" },
      continue: { type: "boolean", default: false },
      restart: { type: "boolean", default: false },
      checksum: { type: "string" },
      help: { type: "boolean", short: "h", default: false },
    },
  });
  if (values.help || positionals.length !== 1) {
    console.log(USAGE);
    process.exit(values.help ? 0 : 1);
  }

  if (values.continue && values.restart) {
    console.error("Use --continue or --restart, not both.");
    process.exit(1);
  }

  const expected = parseChecksum(values.checksum);
  if (expected.problem) throw new Error(expected.problem);

  const url = positionals[0];
  parseLink(url); // an http or https link, or a message that says what is wrong with it
  const dir = resolve(values.out);
  let name = values.name ? sanitizeFileName(values.name) : null;
  if (!name) {
    try {
      name = (await probe(url)).fileName;
    } catch (err) {
      // A link that stopped working may still be the one an unfinished download was started with: let the engine say so.
      const unfinished = await unfinishedFrom(dir, url);
      if (!unfinished.name && unfinished.inUse) {
        throw new Error(
          `The progress file of ${unfinished.inUse} can't be read right now, so it can't be told whether this link belongs to it. ` +
            `Nothing was changed: run the same command again.\nThe link itself didn't work: ${err.message}`,
        );
      }
      name = unfinished.name;
      if (!name) throw err;
    }
  }

  // Resume when an unfinished download of the same link left its progress file behind; with --continue or --restart,
  // whatever link it was started with.
  const { state, value: saved, error } = await readSidecar(dir, name);
  if (state === "unreadable" || (state === "damaged" && !values.restart)) {
    // Whose it is can't be told: it may be another link's, so the way out that harms nothing comes first.
    console.error(printable(state === "unreadable" ? progressUnreadable(error) : PROGRESS_DAMAGED));
    console.error(`To leave the unfinished ${printable(name)} alone, save this download under another name with -n.`);
    if (state === "damaged") console.error("With --restart it is downloaded from the beginning, and what is there is discarded.");
    process.exit(1);
  }
  const resumeName = state !== "missing" && (values.restart || values.continue || saved.url === url) ? name : undefined;
  const newLink = values.continue && saved && saved.url !== url;

  const download = new Download({
    url: newLink ? saved.url : url,
    dir,
    fileName: resumeName,
    suggestedName: name,
    connections: Number(values.connections),
    speedLimit: parseSize(values.limit),
    checksum: expected.checksum,
    checksumFrom: "you",
  });
  if (values.restart && resumeName) download.startOver();
  if (newLink) {
    try {
      const check = await download.rebind({ url });
      console.log(
        check.progress
          ? `Same file (${check.samples} samples compared). Continuing with the new link.`
          : "Nothing on disk to compare. Starting with the new link.",
      );
    } catch (err) {
      console.error(printable(err.message));
      if (ANOTHER_FILE.has(err.reason)) console.error("Run again with --restart to download it from the beginning.");
      process.exit(1);
    }
  }

  const started = Date.now();
  download.on("status", (status) => {
    if (status === "downloading") {
      const n = download.connections;
      const mode = download.resumable ? `${n} connection${n === 1 ? "" : "s"}` : "single connection (no range support)";
      console.log(`${resumeName && !values.restart ? "Resuming" : "Downloading"} ${printable(download.fileName)} (${formatBytes(download.size)}), ${mode}`);
    }
  });
  download.on("progress", (d) => {
    const pct = d.size ? ((d.received / d.size) * 100).toFixed(1).padStart(5) : "  ?  ";
    const { activeConnections, eta, waiting } = d.toJSON();
    const rate = waiting ? `Waiting for the ${waiting}…` : `${formatBytes(d.speed)}/s  ETA ${formatEta(eta)}  [${activeConnections} conn]`;
    process.stdout.write(`\r${pct}%  ${formatBytes(d.received)} / ${formatBytes(d.size)}  ${rate}   `);
  });

  download.on("details", () => {
    if (download.verifying) process.stdout.write("\nVerifying… ");
  });

  let interrupted = false;
  process.on("SIGINT", () => {
    if (interrupted) process.exit(130);
    interrupted = true;
    process.stdout.write("\nPausing… ");
    download.pause();
  });

  await download.start();
  process.stdout.write("\n");
  if (download.status === "completed") {
    const seconds = (Date.now() - started) / 1000;
    console.log(`Saved ${printable(download.targetPath)} in ${seconds.toFixed(1)}s (${formatBytes(download.received / Math.max(seconds, 0.001))}/s average)`);
    if (download.hashes.sha256) console.log(`SHA-256  ${download.hashes.sha256}`);
    if (download.verify === "verified") console.log("The checksum matches.");
    if (download.verify === "unknown") console.error(`Not checked: ${printable(download.verifyNote)}`);
    if (download.verify === "mismatch") {
      console.error(`The file does not match its checksum (${printable(download.expected)}). It was kept.`);
      process.exit(3); // 1 is a failed download, 130 a paused one
    }
  } else if (download.status === "paused") {
    console.log("progress saved. Run the same command again to resume.");
    process.exit(130);
  } else {
    console.error(`Download failed: ${printable(download.error)}`);
    if (download.linkExpired) console.error("Run again with a new link and --continue, or with --restart to download from the beginning.");
    process.exit(1);
  }
}

if (isMain(import.meta.url)) {
  main().catch((err) => {
    // Line by line: Node's own message about a wrong option takes several.
    for (const line of String(err.message).split("\n")) console.error(printable(line));
    process.exit(1);
  });
}
