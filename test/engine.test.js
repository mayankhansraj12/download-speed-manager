import { test } from "node:test";
import assert from "node:assert/strict";
import http from "node:http";
import { spawn } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import { readFileSync } from "node:fs";
import { mkdir, mkdtemp, readdir, readFile, rm, stat, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { ADDRESS_CHANGED, Download, FILE_CHANGED, NO_RESUME, WEB_PAGE_INSTEAD, samplePlan } from "../src/engine/download.js";
import { DownloadManager } from "../src/engine/manager.js";
import { isDone, planSegments, splitForHelper, validSegments } from "../src/engine/segments.js";
import { fromHeaders, isLegacy, parseChecksum } from "../src/engine/checksum.js";
import {
  DECOYS, HttpError, PROGRAMS, RangeReplyError, USER_AGENT, checkRange, compareValidators, fileNameFrom, fitName, isNoRoute, isTransport,
  nameRisk, sameValidators, sanitizeFileName,
} from "../src/engine/http-client.js";

const MB = 1024 * 1024;
const sha = (buf) => createHash("sha256").update(buf).digest("hex");
const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
// Short retry waits, connection recovery and looks while waiting, so failure tests take seconds instead of minutes.
const TUNED = { tuning: { retryBaseMs: 5, retryCapMs: 40, recoverMs: 100, waitProbeBaseMs: 30, waitProbeCapMs: 100, netQuietMs: 150 } };
const waitFor = async (condition, what, ms = 15_000) => {
  const started = Date.now();
  while (!condition()) {
    if (Date.now() - started > ms) throw new Error(`timed out waiting for ${what}`);
    await wait(20);
  }
};

/**
 * Local file server. /file (and any other path) honours Range and If-Range, /norange ignores both,
 * /redirect points at /file. `delayFor(start)` returns a per-64KiB-chunk delay for a request starting
 * at byte `start`. `faultFor(request)` makes chosen replies misbehave: "wrong-total", "wrong-start",
 * "no-content-range", "ignore-range", "forbidden" (403), "server-error" (500), "unavailable" (503), "headers-only" or
 * "cut" (the headers, then the connection closes); and
 * `replaceAfter(requests, body, etag)` changes the file on the server: requests numbered above
 * `requests` see the new one, while transfers already running keep sending the old body.
 * `disposition` is the Content-Disposition sent with every file reply, and `accepts(req)` returning
 * false answers 403 to that request, probes included. `setDown(true)` resets every connection, and every new
 * one while it stays down, as a network that went away; `setPortal(true)` answers every request with a small
 * web page, as a sign-in page does. `location()` is where /redirect points: a path, or a whole address on another
 * server. Each entry of `stats.log` keeps the request's headers. `etag` is the ETag of every file reply ('"v1"'; null
 * sends none) and `lastModified` an HTTP date sent as Last-Modified (none by default); If-Range is honoured when it
 * equals either. `holdFor(request)` returns a promise the reply waits for before its headers, so a test can act in the
 * middle of a check.
 */
async function serve(
  body,
  {
    delayFor = () => 0, stallFor = () => false, faultFor = () => "none", disposition = 'attachment; filename="test file.bin"', accepts = () => true,
    location = () => "/file", etag: fileTag = '"v1"', lastModified, holdFor = () => null, extra = () => ({}),
  } = {},
) {
  const stats = { open: 0, maxOpen: 0, bytes: 0, requests: 0, faults: 0, accepted: 0, log: [] };
  let replacement = null;
  let down = false;
  let portal = false;
  const sockets = new Set();
  const page = Buffer.from(`<!DOCTYPE html><html><body><h1>Sign in to the network</h1>${" ".repeat(1980)}</body></html>`);
  const server = http.createServer(async (req, res) => {
    if (down) return req.socket.resetAndDestroy();
    const number = ++stats.requests;
    const range = /bytes=(\d+)-(\d*)/.exec(req.headers.range ?? "");
    const ifRange = req.headers["if-range"] ?? null;
    const request = {
      number,
      path: req.url,
      start: range ? Number(range[1]) : 0,
      end: range && range[2] ? Number(range[2]) : null,
      probe: !!range && range[1] === "0" && range[2] === "0",
      ifRange,
      headers: req.headers,
    };
    stats.log.push(request);
    const hold = holdFor(request);
    if (hold) await hold;
    if (!accepts(req)) {
      res.writeHead(403, { "content-length": 0 });
      return res.end();
    }
    if (req.url === "/redirect") {
      res.writeHead(302, { location: location(), ...extra(request) });
      return res.end();
    }
    if (portal) {
      res.writeHead(200, { "content-type": "text/html", "content-length": page.length });
      return res.end(page);
    }
    let [file, etag] = replacement && number > replacement.after ? [replacement.body, replacement.etag] : [body, fileTag];
    const fault = faultFor(request) ?? "none";
    if (fault !== "none") stats.faults++;
    if (fault === "forbidden" || fault === "server-error" || fault === "unavailable") {
      res.writeHead({ forbidden: 403, "server-error": 500, unavailable: 503 }[fault], { "content-length": 0 });
      return res.end();
    }

    const ranges = req.url !== "/norange";
    const honour = ranges && range && fault !== "ignore-range" && (!ifRange || ifRange === etag || ifRange === lastModified);
    const headers = {
      "content-type": "application/octet-stream",
      "content-disposition": disposition,
      ...extra(request),
    };
    if (etag) headers.etag = etag;
    if (lastModified) headers["last-modified"] = lastModified;
    let start = 0;
    let end = file.length - 1;
    let status = 200;
    if (ranges) headers["accept-ranges"] = "bytes";
    if (honour) {
      start = request.start;
      end = request.end !== null ? Math.min(request.end, file.length - 1) : file.length - 1;
      status = 206;
      const total = fault === "wrong-total" ? file.length + 1000 : file.length;
      if (fault === "wrong-start") start++;
      if (fault !== "no-content-range") headers["content-range"] = `bytes ${start}-${end}/${total}`;
    }
    headers["content-length"] = end - start + 1;
    res.writeHead(status, headers);
    stats.open++;
    stats.maxOpen = Math.max(stats.maxOpen, stats.open);
    res.on("close", () => stats.open--);
    if (fault === "cut") {
      res.flushHeaders(); // the headers, then the connection closes: the reply ends early
      return res.socket?.destroy();
    }
    if (fault === "headers-only") {
      res.flushHeaders();
      await new Promise((resolve) => (res.socket?.destroyed ? resolve() : res.once("close", resolve)));
      return;
    }
    if (fault === "wrong-total") file = Buffer.alloc(file.length, 0xee);

    const delay = delayFor(start);
    const stall = stallFor(start);
    for (let i = start; i <= end && !res.destroyed; i += 64 * 1024) {
      if (portal) return res.destroy(); // a sign-in page cuts a running reply short
      if (stall && i > start) {
        // Go silent after the first chunk, like a dead route, until the client gives up.
        await new Promise((resolve) => (res.socket?.destroyed ? resolve() : res.once("close", resolve)));
        break;
      }
      const chunk = file.subarray(i, Math.min(i + 64 * 1024, end + 1));
      stats.bytes += chunk.length;
      if (!res.write(chunk)) {
        await new Promise((resolve) => {
          const done = () => {
            res.off("drain", done);
            res.off("close", done);
            resolve();
          };
          res.on("drain", done);
          res.on("close", done);
        });
      }
      if (delay) await wait(delay);
    }
    res.end();
  });
  server.on("connection", (socket) => {
    stats.accepted++;
    if (down) return socket.resetAndDestroy();
    sockets.add(socket);
    socket.on("close", () => sockets.delete(socket));
  });
  await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
  const base = `http://127.0.0.1:${server.address().port}`;
  return {
    base,
    stats,
    replaceAfter: (after, newBody, etag) => {
      replacement = { after, body: newBody, etag };
    },
    setDown: (value) => {
      down = value;
      if (value) for (const socket of sockets) socket.resetAndDestroy();
    },
    setPortal: (value) => {
      portal = value;
    },
    close: () => new Promise((resolve) => { server.closeAllConnections(); server.close(resolve); }),
  };
}

async function withTemp(fn) {
  const dir = await mkdtemp(join(tmpdir(), "dsm-test-"));
  try {
    await fn(dir);
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
}

test("multi-connection download is byte-identical and cleans up", async () => {
  const body = randomBytes(8 * MB);
  // Pace the server a little, like a real network: on Linux, loopback is fast enough that each
  // segment finishes before the next connection opens, so the connections would never overlap.
  const srv = await serve(body, { delayFor: () => 2 });
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/file`, dir, connections: 8 });
      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.equal(d.fileName, "test file.bin");
      assert.equal(sha(await readFile(d.targetPath)), sha(body));
      assert.ok(srv.stats.maxOpen > 1, "expected parallel connections");
      assert.deepEqual(await readdir(dir), ["test file.bin"]);
    });
  } finally {
    await srv.close();
  }
});

test("falls back to a single connection when ranges are unsupported", async () => {
  const body = randomBytes(3 * MB);
  const srv = await serve(body);
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/norange`, dir, connections: 8, suggestedName: "plain.bin" });
      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.equal(d.resumable, false);
      assert.equal(sha(await readFile(join(dir, "plain.bin"))), sha(body));
    });
  } finally {
    await srv.close();
  }
});

test("follows redirects and avoids overwriting existing files", async () => {
  const body = randomBytes(2 * MB);
  const srv = await serve(body);
  try {
    await withTemp(async (dir) => {
      const first = new Download({ url: `${srv.base}/redirect`, dir });
      const second = new Download({ url: `${srv.base}/redirect`, dir });
      await Promise.all([first.start(), second.start()]);
      assert.deepEqual([first.status, second.status], ["completed", "completed"]);
      assert.deepEqual((await readdir(dir)).sort(), ["test file (1).bin", "test file.bin"]);
      assert.equal(sha(await readFile(second.targetPath)), sha(body));
    });
  } finally {
    await srv.close();
  }
});

test("credentials never reach a host the download was not added for", async () => {
  const body = randomBytes(8 * MB);
  // B is another origin: another port is another site, as far as cookies and Authorization go.
  const b = await serve(body, { delayFor: () => 2 });
  const a = await serve(body, { location: () => `${b.base}/file` });
  try {
    await withTemp(async (dir) => {
      const headers = { cookie: "session=SECRET", authorization: "Bearer SECRET", referer: "https://example.com/page" };
      const d = new Download({ url: `${a.base}/redirect`, dir, connections: 4, headers });
      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.equal(sha(await readFile(d.targetPath)), sha(body));
      assert.ok(a.stats.log.length >= 1, "the download's own address was asked");
      for (const r of a.stats.log) {
        assert.equal(r.headers.cookie, "session=SECRET", `request ${r.number} to A`);
        assert.equal(r.headers.authorization, "Bearer SECRET", `request ${r.number} to A`);
      }
      assert.ok(b.stats.log.length > 2, "the redirect target was asked for ranges");
      for (const r of b.stats.log) {
        assert.equal(r.headers.cookie, undefined, `request ${r.number} to B carried the cookie`);
        assert.equal(r.headers.authorization, undefined, `request ${r.number} to B carried Authorization`);
        assert.equal(r.headers.referer, "https://example.com/page", `request ${r.number} to B`);
      }
    });
  } finally {
    await a.close();
    await b.close();
  }
});

test("a redirect within the same site keeps the sign-in on every request", async () => {
  const body = randomBytes(8 * MB);
  const srv = await serve(body, { delayFor: () => 2, accepts: (req) => req.headers.cookie === "session=SECRET" && req.headers.authorization === "Bearer SECRET" });
  try {
    await withTemp(async (dir) => {
      const headers = { cookie: "session=SECRET", authorization: "Bearer SECRET" };
      const d = new Download({ url: `${srv.base}/redirect`, dir, connections: 4, headers });
      await d.start();
      assert.equal(d.status, "completed", `the server wanted the sign-in: ${d.error}`);
      assert.equal(sha(await readFile(d.targetPath)), sha(body));
      assert.ok(srv.stats.log.filter((r) => r.path === "/file").length > 2, "ranges were asked of the target");
    });
  } finally {
    await srv.close();
  }
});

test("a redirect to an address that can't be read fails the download, not the process", async () => {
  const srv = await serve(randomBytes(1024), { location: () => "http://[bad" });
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/redirect`, dir, ...TUNED });
      const started = Date.now();
      await d.start();
      assert.equal(d.status, "error");
      assert.match(d.error, /redirect/i);
      assert.ok(Date.now() - started < 5000, "not retried as a network fault");
      assert.equal(srv.stats.requests, 1, "a bad redirect is not asked again");
    });
  } finally {
    await srv.close();
  }
});

test("dynamic segmentation lets fast connections take over a slow segment", async () => {
  const body = randomBytes(4 * MB);
  const srv = await serve(body, { delayFor: (start) => (start === 0 ? 40 : 0) }); // first half is slow
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/file`, dir, connections: 2 });
      const started = Date.now();
      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.ok(d.segments.length > 2, `expected splits, got ${d.segments.length} segments`);
      assert.ok(Date.now() - started < 32 * 40, "should beat the slow connection alone");
      assert.equal(sha(await readFile(d.targetPath)), sha(body));
    });
  } finally {
    await srv.close();
  }
});

test("a connection that goes silent is taken over instead of waiting for the timeout", async () => {
  const body = randomBytes(4 * MB);
  const srv = await serve(body, { stallFor: (start) => start === 0 }); // first segment dies after 64 KiB
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/file`, dir, connections: 2 });
      const started = Date.now();
      await d.start();
      const seconds = (Date.now() - started) / 1000;
      assert.equal(d.status, "completed", d.error);
      assert.ok(seconds < 12, `took ${seconds}s; the 30s idle timeout should not be needed`);
      assert.equal(sha(await readFile(d.targetPath)), sha(body));
    });
  } finally {
    await srv.close();
  }
});

test("pause and resume continue from the saved segments", async () => {
  const body = randomBytes(8 * MB);
  const srv = await serve(body, { delayFor: () => 25 });
  try {
    await withTemp(async (dir) => {
      const first = new Download({ url: `${srv.base}/file`, dir, connections: 4 });
      const run = first.start();
      while (first.received < 2 * MB) await wait(20);
      await first.pause();
      await run;
      assert.equal(first.status, "paused");
      assert.ok(first.received < body.length);
      assert.ok((await readdir(dir)).includes("test file.bin.part.dsm"));

      const servedBefore = srv.stats.bytes;
      const resumed = new Download({ url: `${srv.base}/file`, dir, connections: 4, fileName: first.fileName });
      await resumed.start();
      assert.equal(resumed.status, "completed", resumed.error);
      assert.ok(srv.stats.bytes - servedBefore < body.length, "resume must not re-download everything");
      assert.equal(sha(await readFile(resumed.targetPath)), sha(body));
      assert.deepEqual(await readdir(dir), ["test file.bin"]);
    });
  } finally {
    await srv.close();
  }
});

test("speed limit holds the transfer near the configured rate", async () => {
  const body = randomBytes(1 * MB);
  const srv = await serve(body);
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/file`, dir, connections: 4, speedLimit: 512 * 1024 });
      const started = Date.now();
      await d.start();
      const seconds = (Date.now() - started) / 1000;
      assert.equal(d.status, "completed", d.error);
      assert.ok(seconds >= 1.4 && seconds < 6, `took ${seconds}s at 512 KiB/s`);
    });
  } finally {
    await srv.close();
  }
});

test("segment planning and splitting", () => {
  const plan = planSegments(10 * MB, 8);
  assert.equal(plan.length, 8);
  assert.ok(validSegments(plan, 10 * MB));
  assert.equal(planSegments(500 * 1024, 8).length, 1);
  assert.deepEqual(planSegments(0, 8), []);

  const KB = 1024;
  // Average-speed segment: the helper takes roughly the second half.
  const even = { start: 0, end: 4 * MB - 1, received: MB, speed: 300 * KB };
  const half = splitForHelper([even], { helperSpeed: 300 * KB });
  assert.equal(even.end + 1, half.piece.start);
  assert.equal(half.piece.end, 4 * MB - 1);
  assert.ok(Math.abs(half.piece.start - 2.5 * MB) < 100 * KB);

  // Slow segment: the fast helper takes almost all of it so both finish together.
  const slow = { start: 0, end: MB - 1, received: MB / 2, speed: 20 * KB };
  const tail = splitForHelper([slow], { helperSpeed: 400 * KB });
  assert.ok(tail.piece.end - tail.piece.start + 1 > 0.9 * (MB / 2));

  // Stalled segment: the helper takes everything and the stalled one counts as finished.
  const stalled = { start: 0, end: MB - 1, received: 1000, speed: 0 };
  const all = splitForHelper([stalled], { helperSpeed: 400 * KB });
  assert.equal(all.piece.start, 1000);
  assert.ok(isDone(stalled));

  // Nearly finished at a good speed: a new connection would not finish sooner.
  const nearlyDone = { start: 0, end: 200 * KB, received: 10 * KB, speed: 400 * KB };
  assert.equal(splitForHelper([nearlyDone], { helperSpeed: 400 * KB }), null);
});

test("file names from headers and URLs are safe", () => {
  assert.equal(fileNameFrom("attachment; filename*=UTF-8''na%C3%AFve%20file.txt", "http://x/y"), "naïve file.txt");
  assert.equal(fileNameFrom('attachment; filename="report.pdf"', "http://x/y"), "report.pdf");
  assert.equal(fileNameFrom(undefined, "http://x/a/b/setup%20v2.exe?token=1"), "setup v2.exe");
  assert.equal(fileNameFrom(undefined, "http://x/"), "download");
  assert.equal(sanitizeFileName('a<b>:c"d.txt'), "a_b__c_d.txt");
  assert.equal(sanitizeFileName("con.txt"), "_con.txt");
  assert.equal(sanitizeFileName("invoice\u202efdp.exe"), "invoicefdp.exe", "a right-to-left override can't disguise the extension");
  assert.equal(sanitizeFileName("a\u200bb\u2066c\ufeff.txt"), "abc.txt");

  // The cases shared with the Windows app's tests: both cleaners must give the same names.
  const cases = JSON.parse(readFileSync(new URL("./file-names.json", import.meta.url), "utf8"));
  const escaped = (text) => text.replace(/[^\x20-\x7e]/g, (c) => `\\u${c.charCodeAt(0).toString(16).toUpperCase().padStart(4, "0")}`);
  for (const [input, expected] of cases.clean) {
    assert.equal(escaped(sanitizeFileName(input)), escaped(expected), escaped(input));
    assert.equal(sanitizeFileName(expected), expected, `${escaped(expected)} changes when cleaned again`);
  }
  const build = ({ repeat: [text, count], tail }) => text.repeat(count) + tail;
  for (const spec of cases.long) {
    const [input, expected] = [build(spec), build(spec.expect)];
    assert.equal(sanitizeFileName(input), expected, `a ${input.length}-unit name`);
    assert.equal(sanitizeFileName(expected), expected, `the shortened ${expected.length}-unit name changes when cleaned again`);
  }
  for (const [name, expected] of cases.risk) assert.equal(nameRisk(name), expected, name);
  assert.equal(sanitizeFileName(`a${String.fromCharCode(0xd800)}b.txt`), "a_b.txt", "half a surrogate pair is replaced");

  const cjk = fitName(`${"\u{6587}".repeat(250)}.zip`, 200, 236);
  assert.ok(Buffer.byteLength(cjk) <= 236 && cjk.endsWith(".zip"), `${Buffer.byteLength(cjk)} bytes`);
  assert.equal(fileNameFrom("attachment; filename*=UTF-8''invoice%E2%80%AEfdp.exe", "http://x/y"), "invoicefdp.exe");
});

test("the program and look-alike lists are the same in both engines", () => {
  const source = readFileSync(new URL("../windows/DSM/Engine/Http.FileNames.cs", import.meta.url), "utf8");
  const list = (name) => {
    const block = new RegExp(`HashSet<string> ${name} =\\s*\\[([\\s\\S]*?)\\];`).exec(source);
    assert.ok(block, `${name} not found in Http.FileNames.cs`);
    return [...block[1].matchAll(/"([^"]*)"/g)].map((m) => m[1]).join("").trim().split(" ").sort();
  };
  assert.deepEqual(list("Programs"), [...PROGRAMS].sort());
  assert.deepEqual(list("Decoys"), [...DECOYS].sort());
});

test("a server can't disguise or hide a file's type", async () => {
  const body = randomBytes(64 * 1024);
  const rows = [
    ["attachment; filename*=UTF-8''invoice%E2%80%AEfdp.exe", (n) => n === "invoicefdp.exe", "a right-to-left override"],
    [`attachment; filename="report.pdf${" ".repeat(40)}.exe"`, (n) => n === "report.pdf .exe", "spaces that push the extension out of view"],
    [`attachment; filename="${"a".repeat(300)}.pdf"`, (n) => n.endsWith(".pdf") && n.length < 300, "a name too long for the folder"],
    ["attachment; filename=CON.txt", (n) => n === "_CON.txt", "a reserved device name"],
  ];
  for (const [disposition, expected, why] of rows) {
    const srv = await serve(body, { disposition });
    try {
      await withTemp(async (dir) => {
        const d = new Download({ url: `${srv.base}/file`, dir, connections: 2 });
        await d.start();
        assert.equal(d.status, "completed", `${why}: ${d.error}`);
        assert.ok(expected(d.fileName), `${why}: saved as ${d.fileName}`);
        assert.deepEqual(await readdir(dir), [d.fileName], why);
        if (process.platform === "win32") assert.ok(d.targetPath.length + 19 <= 259, `${why}: a ${d.targetPath.length}-character path`);
      });
    } finally {
      await srv.close();
    }
  }
});

test("shutdown pauses running downloads and starts nothing new", async () => {
  const body = randomBytes(8 * MB);
  const srv = await serve(body, { delayFor: () => 25 });
  try {
    await withTemp(async (dir) => {
      const manager = new DownloadManager({ dataDir: join(dir, "data"), downloadDir: dir, settings: { maxConcurrent: 1, connections: 4 } });
      const items = [0, 1, 2].map((n) => manager.add({ url: `${srv.base}/file?n=${n}`, fileName: `f${n}.bin` }));
      while (items[0].received < 1 * MB) await wait(20);
      await manager.shutdown();

      const checkStopped = async (when) => {
        assert.deepEqual(items.map((d) => d.status), ["paused", "queued", "queued"], when);
        assert.ok(items.every((d) => !d.isRunning), `${when}: something is still running`);
        assert.ok(!srv.stats.log.some((r) => /n=[12]/.test(r.path)), `${when}: a queued download contacted the server`);
        assert.deepEqual((await readdir(dir)).filter((f) => f !== "data").sort(), ["f0.bin.part", "f0.bin.part.dsm"], when);
      };
      await checkStopped("right after shutdown");
      await wait(500);
      await checkStopped("500 ms later");

      const saved = JSON.parse(await readFile(join(dir, "data", "downloads.json"), "utf8"));
      assert.deepEqual(saved.downloads.map((d) => d.status), ["paused", "queued", "queued"]);
    });
  } finally {
    await srv.close();
  }
});

test("cookies leave the saved list when a download finishes, and the list is private to its owner", async () => {
  const body = randomBytes(256 * 1024);
  const srv = await serve(body, { accepts: (req) => req.headers.cookie === "session=SECRET-COOKIE" });
  try {
    await withTemp(async (dir) => {
      const manager = new DownloadManager({ dataDir: join(dir, "data"), downloadDir: join(dir, "files") });
      const d = manager.add({
        url: `${srv.base}/file`,
        headers: { cookie: "session=SECRET-COOKIE", referer: "https://example.com/page" },
        start: false,
      });
      await manager.flush();
      if (process.platform !== "win32") {
        assert.equal((await stat(manager.file)).mode & 0o777, 0o600, "downloads.json");
        assert.equal((await stat(manager.dataDir)).mode & 0o777, 0o700, "the data folder");
      }

      manager.resume(d.id);
      while (d.status !== "completed" && d.status !== "error") await wait(20);
      assert.equal(d.status, "completed", `the server wanted the cookie: ${d.error}`);
      await manager.flush();
      const text = await readFile(manager.file, "utf8");
      assert.ok(!text.includes("SECRET-COOKIE"), "a finished download keeps its cookie");
      const saved = JSON.parse(text).downloads.find((r) => r.id === d.id);
      assert.equal(saved?.headers?.referer, "https://example.com/page", "the referer stays");
      assert.deepEqual(d.headers, { referer: "https://example.com/page" });
      await manager.shutdown();
    });

    await withTemp(async (dir) => {
      // A list from before 1.3.0: a finished download that still has its cookie.
      const dataDir = join(dir, "data");
      await mkdir(dataDir);
      const record = { id: "done", url: `${srv.base}/file`, fileName: "file.bin", dir, status: "completed" };
      await writeFile(join(dataDir, "downloads.json"), JSON.stringify({
        version: 1,
        downloads: [
          { ...record, headers: { cookie: "session=OLD-PLAIN", authorization: "Basic OLD-PLAIN", referer: "https://example.com/" } },
          { ...record, id: "paused", fileName: "other.bin", status: "paused", headers: { cookie: "session=KEPT" } },
        ],
      }));
      const manager = new DownloadManager({ dataDir, downloadDir: dir });
      await manager.load();
      const text = await readFile(manager.file, "utf8");
      assert.ok(!text.includes("OLD-PLAIN"), "loading rewrites the list without the finished download's cookie");
      assert.ok(text.includes("session=KEPT"), "an unfinished download keeps its cookie to resume");
      assert.deepEqual(manager.get("done").headers, { referer: "https://example.com/" });
      await manager.shutdown();
    });
  } finally {
    await srv.close();
  }
});

test("cancel forgets the progress and removes the partial files", async () => {
  const body = randomBytes(8 * MB);
  const srv = await serve(body, { delayFor: () => 25 });
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/file`, dir, connections: 4 });
      const events = [];
      d.on("status", (status) => events.push([status, d.received]));
      const run = d.start();
      while (d.received < 2 * MB) await wait(20);
      await d.cancel();
      await run;
      assert.equal(d.status, "cancelled");
      assert.equal(d.received, 0);
      assert.equal(d.segments.length, 0);
      assert.equal(d.toJSON().received, 0);
      assert.deepEqual(d.toJSON().segments, []);
      assert.equal(d.size, body.length, "the size of the file on the server is kept");
      assert.deepEqual(await readdir(dir), []);
      assert.ok(events.some(([status, received]) => status === "cancelled" && received === 0), "the cancelled event carries the reset values");

      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.equal(sha(await readFile(d.targetPath)), sha(body));
    });
  } finally {
    await srv.close();
  }
});

test("range replies are checked against the expected file", () => {
  const expected = { size: 1000, etag: '"v1"', lastModified: null };
  const reply = (statusCode, headers = {}) => ({ statusCode, headers });
  const accepts = (res, from, why) => assert.doesNotThrow(() => checkRange(res, from, expected), why);
  const rejects = (res, from, total, why) => {
    let error = null;
    try {
      checkRange(res, from, expected);
    } catch (err) {
      error = err;
    }
    assert.ok(error instanceof RangeReplyError, `${why}: accepted`);
    assert.equal(error.total, total, `${why}: total`);
  };

  accepts(reply(206, { "content-range": "bytes 100-199/1000" }), 100, "the bytes asked for");
  accepts(reply(206, { "content-range": "bytes 100-199/*" }), 100, "an unknown total");
  accepts(reply(200, { "content-length": "1000" }), 0, "the whole file from the start");
  accepts(reply(200, { "content-length": "1000", etag: '"v1"' }), 0, "the whole file, same version");

  rejects(reply(206, { "content-range": "bytes 100-199/1001" }), 100, 1001, "another total");
  rejects(reply(200, { "content-length": "1001" }), 0, 1001, "a whole file of another size");
  rejects(reply(416, { "content-range": "bytes */1001" }), 100, 1001, "416 for another size");
  rejects(reply(206, { "content-range": "bytes 101-199/1000" }), 100, null, "another start");
  rejects(reply(206), 100, null, "no Content-Range");
  rejects(reply(200, { "content-length": "1000" }), 100, null, "a whole file for a range");
  rejects(reply(200, { "content-length": "1000", etag: '"v2"' }), 0, null, "another version");
  rejects(reply(204), 0, null, "an unexpected status");
  rejects(reply(416, { "content-range": "bytes */1000" }), 100, null, "416 for the same size");

  assert.ok(sameValidators('"a"', "x", '"a"', "x"), "equal validators");
  assert.ok(sameValidators('"a"', null, null, "y"), "one side missing");
  assert.ok(!sameValidators('"a"', null, '"b"', null), "different ETags");
  assert.ok(!sameValidators(null, "x", null, "y"), "different dates");
});

test("a reply for a different file is never written", async () => {
  const body = randomBytes(8 * MB);
  const srv = await serve(body, { faultFor: (r) => (!r.probe && r.start >= 4 * MB ? "wrong-total" : "none") });
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/file`, dir, connections: 4 }, TUNED);
      await d.start();
      assert.equal(d.status, "error");
      assert.ok(d.error.includes(String(body.length + 1000)) && d.error.includes(String(body.length)), d.error);
      assert.ok(!(await readdir(dir)).includes("test file.bin"), "no finished file");
      const part = await readFile(join(dir, "test file.bin.part"));
      assert.ok(part.subarray(4 * MB).every((b) => b === 0), "bytes from another file were written");
      assert.ok(srv.stats.faults >= 2);
    });
  } finally {
    await srv.close();
  }
});

test("a file that changes on the server stops the download; a restart downloads it as it is now", async () => {
  for (const newLength of [6 * MB, 8 * MB]) {
    // A 200 with another length, and one with another ETag only.
    const bodyA = randomBytes(8 * MB);
    const bodyB = randomBytes(newLength);
    const srv = await serve(bodyA, { delayFor: (start) => (start === 0 ? 40 : 2) });
    srv.replaceAfter(5, bodyB, '"v2"'); // the probe and the four first requests see the old file
    try {
      await withTemp(async (dir) => {
        const d = new Download({ url: `${srv.base}/file`, dir, connections: 4 }, TUNED);
        await d.start();
        assert.equal(d.status, "error", `${newLength}`);
        assert.equal(d.error, FILE_CHANGED);
        assert.ok(!(await readdir(dir)).includes("test file.bin"), "no finished file");

        const again = new Download({ url: `${srv.base}/file`, dir, connections: 4, fileName: d.fileName }, TUNED);
        again.startOver();
        await again.start();
        assert.equal(again.status, "completed", again.error);
        assert.equal(sha(await readFile(again.targetPath)), sha(bodyB), "resume must give the new file");
      });
    } finally {
      await srv.close();
    }
  }
});

test("one odd reply doesn't fail a download whose file is unchanged", async () => {
  const body = randomBytes(8 * MB);
  let odd = 0;
  const srv = await serve(body, {
    delayFor: () => 10,
    faultFor: (r) => (!r.probe && r.start >= 4 * MB && ++odd <= 2 ? "wrong-total" : "none"),
  });
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/file`, dir, connections: 4 }, TUNED);
      const statuses = [];
      d.on("status", (status) => statuses.push(status));
      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.equal(sha(await readFile(d.targetPath)), sha(body));
      assert.equal(srv.stats.faults, 2);
      assert.ok(!statuses.includes("error"), "the download went through error");
    });
  } finally {
    await srv.close();
  }
});

test("a server without ranges that changes its file is downloaded as it is now", async () => {
  const bodyA = randomBytes(3 * MB);
  const bodyB = randomBytes(4 * MB);
  const srv = await serve(bodyA);
  srv.replaceAfter(1, bodyB, '"v2"'); // only the probe sees the old file
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/norange`, dir, connections: 8, suggestedName: "plain.bin" });
      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.equal(sha(await readFile(join(dir, "plain.bin"))), sha(bodyB));
      assert.equal(d.size, bodyB.length);
    });
  } finally {
    await srv.close();
  }
});

/** 16 MiB over 4 connections; the first `count` requests inside the second quarter fail with `fault`. */
async function failingSecondQuarter(fault, count) {
  const body = randomBytes(16 * MB);
  let failed = 0;
  const srv = await serve(body, {
    delayFor: () => 40, // a healthy quarter takes about 2.5 s
    faultFor: (r) => (!r.probe && r.start >= 4 * MB && r.start < 8 * MB && ++failed <= count ? fault : "none"),
  });
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/file`, dir, connections: 4 }, TUNED);
      const statuses = [];
      d.on("status", (status) => statuses.push(status));
      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.equal(sha(await readFile(d.targetPath)), sha(body));
      assert.equal(srv.stats.faults, count);
      assert.ok(!statuses.includes("error"), "the download went through error");
    });
  } finally {
    await srv.close();
  }
}

test("a connection that keeps failing doesn't fail the file while others work", () => failingSecondQuarter("server-error", 10));

test("a refused connection is dropped while the others carry on", () => failingSecondQuarter("forbidden", 3));

test("when every connection is refused the download stops with the server's answer", async () => {
  const body = randomBytes(8 * MB);
  const srv = await serve(body, { faultFor: (r) => (r.probe ? "none" : "forbidden") });
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/file`, dir, connections: 4 }, TUNED);
      const started = Date.now();
      await d.start();
      assert.equal(d.status, "error");
      assert.match(d.error, /403/);
      assert.ok(Date.now() - started < 5000, `took ${Date.now() - started} ms`);
      assert.ok(srv.stats.faults <= 16, `${srv.stats.faults} refused requests`);
    });
  } finally {
    await srv.close();
  }
});

test("a server that fails every request is given up on", async () => {
  const body = randomBytes(8 * MB);
  const srv = await serve(body, { faultFor: (r) => (r.probe ? "none" : "server-error") });
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/file`, dir, connections: 4 }, { tuning: { ...TUNED.tuning, quietLimitMs: 300 } });
      const started = Date.now();
      await d.start();
      assert.equal(d.status, "error");
      assert.match(d.error, /500/);
      assert.ok(Date.now() - started < 10_000, `took ${Date.now() - started} ms`);
      assert.ok(srv.stats.requests < 200, `${srv.stats.requests} requests`);
    });
  } finally {
    await srv.close();
  }
});

test("network failures are told from every other failure", () => {
  const abort = Object.assign(new Error("aborted"), { name: "AbortError" });
  assert.ok(isTransport({ code: "ECONNRESET" }), "a reset");
  assert.ok(isTransport({ code: "ENOTFOUND" }) && isTransport({ code: "ENETUNREACH" }), "no name, no route");
  assert.ok(isTransport(Object.assign(new Error("No data for 30s"), { retryable: true })), "the idle time-out");
  assert.ok(!isTransport(new HttpError(503, "http://example.com/")), "an HTTP status is an answer");
  assert.ok(!isTransport(new RangeReplyError("x")), "a range reply is an answer");
  assert.ok(!isTransport({ storage: true, code: "ENOSPC" }), "a full disk is not the network");
  assert.ok(!isTransport(abort), "a pause is not the network");
  assert.ok(!isTransport({ code: "ERR_INVALID_URL" }), "a bad link is not the network");
  assert.ok(isNoRoute({ code: "ENOTFOUND" }) && isNoRoute({ code: "ENETUNREACH" }), "no route");
  assert.ok(!isNoRoute({ code: "ECONNRESET" }) && !isNoRoute(null), "a reset has a route");
});

test("a download waits while the server can't be reached and continues when it is back", async () => {
  const body = randomBytes(16 * MB);
  const srv = await serve(body, { delayFor: () => 25 });
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/file`, dir, connections: 4 }, TUNED);
      const statuses = [];
      d.on("status", (status) => statuses.push(status));
      const run = d.start();
      await waitFor(() => d.received >= 2 * MB, "the first 2 MB");
      srv.setDown(true);
      await waitFor(() => d.toJSON().waiting === "server" && d.toJSON().activeConnections === 0, "waiting for the server", 10_000);
      await wait(1000);
      assert.equal(d.status, "downloading");
      assert.equal(d.toJSON().waiting, "server");
      srv.setDown(false);
      await run;
      assert.equal(d.status, "completed", d.error);
      assert.equal(d.toJSON().waiting, null);
      assert.equal(sha(await readFile(d.targetPath)), sha(body));
      assert.ok(srv.stats.bytes < body.length + 2 * MB, `${srv.stats.bytes} bytes served`);
      assert.ok(!statuses.includes("error"), "the download went through error");
      assert.ok(!("waiting" in d.toRecord()), "waiting is not saved");
    });
  } finally {
    await srv.close();
  }
});

test("waiting is bounded, and the partial file is kept", async () => {
  const body = randomBytes(16 * MB);
  const srv = await serve(body, { delayFor: () => 25 });
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/file`, dir, connections: 4 }, { tuning: { ...TUNED.tuning, serverWaitMs: 400 } });
      const run = d.start();
      await waitFor(() => d.received >= 2 * MB, "the first 2 MB");
      srv.setDown(true);
      await run;
      assert.equal(d.status, "error");
      assert.ok(d.error.startsWith("The server can't be reached"), d.error);
      assert.ok((await readdir(dir)).includes("test file.bin.part.dsm"), "the progress file is kept");

      srv.setDown(false);
      const servedBefore = srv.stats.bytes;
      const again = new Download({ url: `${srv.base}/file`, dir, connections: 4, fileName: d.fileName }, TUNED);
      await again.start();
      assert.equal(again.status, "completed", again.error);
      assert.ok(srv.stats.bytes - servedBefore < body.length, "resume downloaded everything again");
      assert.equal(sha(await readFile(again.targetPath)), sha(body));
    });
  } finally {
    await srv.close();
  }
});

test("pause and cancel end a wait at once", async () => {
  const body = randomBytes(16 * MB);
  const srv = await serve(body, { delayFor: () => 25 });
  try {
    for (const stop of ["pause", "cancel"]) {
      await withTemp(async (dir) => {
        srv.setDown(false);
        const d = new Download({ url: `${srv.base}/file?${stop}`, dir, connections: 4 }, TUNED);
        const run = d.start();
        await waitFor(() => d.received >= 2 * MB, "the first 2 MB");
        srv.setDown(true);
        await waitFor(() => d.toJSON().waiting === "server", "waiting for the server", 10_000);
        const started = Date.now();
        await d[stop]();
        await run;
        assert.ok(Date.now() - started < 1000, `${stop} took ${Date.now() - started} ms`);
        assert.equal(d.toJSON().waiting, null);
        if (stop === "pause") {
          assert.equal(d.status, "paused");
          assert.ok((await readdir(dir)).includes("test file.bin.part.dsm"), "the progress file is kept");
        } else {
          assert.equal(d.status, "cancelled");
          assert.deepEqual(await readdir(dir), []);
        }
      });
    }
  } finally {
    await srv.close();
  }
});

test("the first request is tried again after a hiccup", async () => {
  const body = randomBytes(1 * MB);
  const srv = await serve(body, { faultFor: (r) => (r.number === 1 ? "unavailable" : "none") });
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/file`, dir, connections: 2 }, TUNED);
      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.ok(srv.stats.requests >= 2, `${srv.stats.requests} requests`);
    });
  } finally {
    await srv.close();
  }
  await withTemp(async (dir) => {
    const d = new Download({ url: "http://dsm-nonexistent.invalid/file.bin", dir, connections: 2 }, TUNED);
    const started = Date.now();
    await d.start();
    assert.equal(d.status, "error");
    assert.ok(Date.now() - started < 3000, `took ${Date.now() - started} ms`);
    assert.deepEqual(await readdir(dir), []);
  });
});

test("a resume that gets a web page keeps the partial file", async () => {
  const body = randomBytes(8 * MB);
  const srv = await serve(body, { delayFor: () => 25 });
  try {
    await withTemp(async (dir) => {
      const first = new Download({ url: `${srv.base}/file`, dir, connections: 4 }, TUNED);
      const run = first.start();
      await waitFor(() => first.received >= 4 * MB, "about half");
      await first.pause();
      await run;
      const part = join(dir, "test file.bin.part");
      const before = [sha(await readFile(part)), sha(await readFile(`${part}.dsm`))];

      srv.setPortal(true);
      const resumed = new Download({ url: `${srv.base}/file`, dir, connections: 4, fileName: first.fileName }, TUNED);
      await resumed.start();
      assert.equal(resumed.status, "error");
      assert.equal(resumed.error, WEB_PAGE_INSTEAD);
      assert.deepEqual([sha(await readFile(part)), sha(await readFile(`${part}.dsm`))], before, "the partial files changed");
      assert.ok(!(await readdir(dir)).includes("test file.bin"), "a finished file was made from the page");

      srv.setPortal(false);
      const again = new Download({ url: `${srv.base}/file`, dir, connections: 4, fileName: first.fileName }, TUNED);
      await again.start();
      assert.equal(again.status, "completed", again.error);
      assert.equal(sha(await readFile(again.targetPath)), sha(body));
    });
  } finally {
    await srv.close();
  }
});

test("a download that can't fit is refused before it starts", async () => {
  const body = randomBytes(8 * MB);
  const srv = await serve(body);
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/file`, dir, connections: 4 }, { tuning: { ...TUNED.tuning, freeBytes: () => 1 * MB } });
      await d.start();
      assert.equal(d.status, "error");
      assert.match(d.error, /Not enough free space/);
      assert.equal(srv.stats.requests, 1, "only the first request");
      assert.deepEqual(await readdir(dir), []);
    });
  } finally {
    await srv.close();
  }
});

test("a full disk stops the download at once", async () => {
  const body = randomBytes(16 * MB);
  const srv = await serve(body);
  try {
    await withTemp(async (dir) => {
      let d = null;
      let firstFailure = 0;
      const writeFault = () => {
        if (d.received <= 3 * MB) return null;
        firstFailure ||= Date.now();
        return Object.assign(new Error("ENOSPC: no space left on device, write"), { code: "ENOSPC" });
      };
      d = new Download({ url: `${srv.base}/file`, dir, connections: 4 }, { tuning: { writeFault } }); // default timings
      await d.start();
      assert.equal(d.status, "error");
      assert.match(d.error, /disk is full/);
      assert.ok(firstFailure && Date.now() - firstFailure < 2000, `stopped ${Date.now() - firstFailure} ms after the first failed write`);
      assert.ok(srv.stats.requests <= 5, `${srv.stats.requests} requests`);
      assert.ok((await readdir(dir)).includes("test file.bin.part.dsm"), "the progress file is kept");
    });
  } finally {
    await srv.close();
  }
});

test("a server that answers but never delivers is given up on, not waited for", async () => {
  const body = randomBytes(4 * MB);
  const srv = await serve(body, { faultFor: (r) => (r.probe ? "none" : "cut") });
  try {
    for (const path of ["/file", "/norange"]) {
      await withTemp(async (dir) => {
        const d = new Download({ url: `${srv.base}${path}`, dir, connections: 4 }, TUNED);
        const started = Date.now();
        await d.start();
        assert.equal(d.status, "error", path);
        assert.equal(d.toJSON().waiting, null, path);
        assert.ok(Date.now() - started < 30_000, `${path}: took ${Date.now() - started} ms`);
      });
    }
  } finally {
    await srv.close();
  }
});

// ---- A new address for a download (1.6.0) ----

const REBIND = { tuning: { ...TUNED.tuning, rebindRetryMs: 20 } };
const query = (req, name) => new URL(req.url, "http://127.0.0.1").searchParams.get(name);

/**
 * 8 MiB at four connections from `server` until about 2 MiB are on disk, paused; then `expire()` makes the address
 * refuse, and a start ends in an error. Returns the download.
 */
async function expiredDownload(dir, server, expire, { headers, path = "/file" } = {}) {
  const d = new Download({ url: `${server.base}${path}`, dir, connections: 4, headers }, REBIND);
  const run = d.start();
  await waitFor(() => d.received >= 2 * MB, "about 2 MiB");
  await d.pause();
  await run;
  expire();
  await d.start();
  assert.equal(d.status, "error");
  assert.match(d.error, /403/);
  assert.equal(d.linkExpired, true);
  return d;
}

/** Every downloaded range of the .part holds the same bytes as `body`. */
async function partMatches(d, body) {
  const part = await readFile(d.partPath);
  const { segments } = JSON.parse(await readFile(d.metaPath, "utf8"));
  return segments.every((s) => part.subarray(s.start, s.start + s.received).equals(body.subarray(s.start, s.start + s.received)));
}

test("a new address continues the download from the saved progress", async (t) => {
  const body = randomBytes(8 * MB);
  let expired = false;
  const a = await serve(body, { delayFor: () => 25, accepts: () => !expired });
  const b = await serve(body);
  try {
    await withTemp(async (dir) => {
      const d = await expiredDownload(dir, a, () => {
        expired = true;
      }, { path: "/file?sig=old" });
      const statuses = [];
      d.on("status", (status) => statuses.push(status));
      assert.deepEqual((await readdir(dir)).sort(), ["test file.bin.part", "test file.bin.part.dsm"], "the progress is kept");
      const askedA = a.stats.requests;

      const started = Date.now();
      const check = await d.rebind({ url: `${b.base}/file` });
      t.diagnostic(`check: ${Date.now() - started} ms, ${JSON.stringify(check)}`);
      assert.equal(check.validators, "same");
      assert.equal(check.progress, true);
      assert.ok(check.samples >= 1 && check.samples <= 8, `${check.samples} samples`);
      const samples = b.stats.log.filter((r) => !r.probe);
      assert.equal(samples.length, check.samples, "one request per sample");
      assert.ok(samples.every((r) => r.ifRange === '"v1"'), "samples ask If-Range with the strong ETag");
      assert.equal(d.status, "paused");
      assert.equal(d.url, `${b.base}/file`);
      assert.equal(d.firstAddress, `${a.base}/file`, "the first address, without its query");
      assert.equal(d.linkExpired, false);
      assert.equal(d.error, null);
      assert.ok(d.refreshedAt > 0);
      assert.equal(JSON.parse(await readFile(d.metaPath, "utf8")).url, `${b.base}/file`, "the sidecar has the new address");
      const json = d.toJSON();
      assert.deepEqual([json.firstAddress, json.linkExpired, typeof json.refreshedAt], [`${a.base}/file`, false, "number"]);
      assert.equal(d.toRecord().firstAddress, `${a.base}/file`);

      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.equal(sha(await readFile(d.targetPath)), sha(body));
      assert.ok(b.stats.bytes < body.length - MB, `B served ${b.stats.bytes} bytes, samples included`);
      assert.equal(a.stats.requests, askedA, "the old address was not asked again");
      assert.deepEqual(await readdir(dir), ["test file.bin"], "nothing is left over");
      assert.deepEqual(statuses, ["paused", "connecting", "downloading", "completed"]);
      await assert.rejects(d.rebind({ url: `${b.base}/file` }), { status: 409, reason: "completed" });
    });
  } finally {
    await a.close();
    await b.close();
  }
});

test("a new address that gives another file is refused, and nothing changes", async () => {
  const body = randomBytes(8 * MB);
  let expired = false;
  const a = await serve(body, { delayFor: () => 25, accepts: () => !expired });
  const servers = [a];
  const open = async (content, options) => {
    const server = await serve(content, options);
    servers.push(server);
    return server;
  };
  try {
    await withTemp(async (dir) => {
      const headers = { cookie: "session=A", referer: "https://a.example/page" };
      const d = await expiredDownload(dir, a, () => {
        expired = true;
      }, { headers });
      const snapshot = async () => ({
        url: d.url, headers: { ...d.headers }, status: d.status, error: d.error, linkExpired: d.linkExpired,
        firstAddress: d.firstAddress, refreshedAt: d.refreshedAt,
        sidecar: sha(await readFile(d.metaPath)), part: sha(await readFile(d.partPath)),
      });
      const before = await snapshot();

      const portal = await open(body);
      portal.setPortal(true);
      const changed = Buffer.from(body);
      for (let i = 0; i < changed.length; i++) changed[i] ^= 0xff; // every byte other, the same size and ETag
      const cases = [
        ["different-size", `${(await open(body.subarray(0, 6 * MB))).base}/file`],
        ["different-version", `${(await open(body, { etag: '"v2"' })).base}/file`],
        ["different-content", `${(await open(changed)).base}/file`],
        ["not-resumable", `${(await open(body)).base}/norange`],
        ["web-page", `${portal.base}/file`],
        ["refused", `${(await open(body, { accepts: () => false })).base}/file`],
        ["unreachable", "http://dsm-nonexistent.invalid/file.bin"],
      ];
      for (const [reason, url] of cases) {
        const started = Date.now();
        await assert.rejects(d.rebind({ url }), (err) => {
          assert.equal(err.reason, reason, err.message);
          assert.equal(err.status, 409);
          return true;
        });
        assert.ok(Date.now() - started < 10_000, `${reason}: ${Date.now() - started} ms`);
        assert.deepEqual(await snapshot(), before, reason);
      }
      for (const url of ["not a url", "ftp://example.com/file.bin", 42]) {
        await assert.rejects(d.rebind({ url }), { status: 400, reason: "bad-url" });
        assert.deepEqual(await snapshot(), before, String(url));
      }

      // Busy: running. The run fails at the old address again, as it would have.
      const good = await open(body);
      const run = d.start();
      await assert.rejects(d.rebind({ url: `${good.base}/file` }), { status: 409, reason: "busy" });
      await run;
      assert.deepEqual(await snapshot(), before, "busy");
      assert.equal(good.stats.requests, 0, "a busy download asks the new address nothing");

      // A run that starts while the samples are compared: the check's answer no longer applies.
      const slow = await open(body, { holdFor: (r) => (r.probe ? null : wait(150)) });
      const checking = d.rebind({ url: `${slow.base}/file` });
      await waitFor(() => slow.stats.log.some((r) => !r.probe), "the first sample");
      const raced = d.start();
      await assert.rejects(checking, { status: 409, reason: "busy" });
      await raced;
      assert.deepEqual(await snapshot(), before, "started while checking");

      const check = await d.rebind({ url: `${good.base}/file` });
      assert.equal(check.validators, "same");
      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.equal(sha(await readFile(d.targetPath)), sha(body));
    });
  } finally {
    for (const server of servers) await server.close();
  }
});

test("with no validators in common, more of the part is compared", async (t) => {
  const body = randomBytes(8 * MB);
  const date = "Mon, 01 Jan 2024 00:00:00 GMT";
  let expired = false;
  const a = await serve(body, { delayFor: () => 25, accepts: () => !expired });
  const b = await serve(body, { etag: null });
  const c = await serve(body, { etag: 'W/"v1"', lastModified: date });
  try {
    await withTemp(async (dir) => {
      const d = await expiredDownload(dir, a, () => {
        expired = true;
      });
      const started = Date.now();
      const check = await d.rebind({ url: `${b.base}/file` });
      t.diagnostic(`check: ${Date.now() - started} ms, ${JSON.stringify(check)}`);
      assert.equal(check.validators, "none");
      assert.ok(check.samples > 8 && check.samples <= 24, `${check.samples} samples`);
      assert.ok(check.sampledBytes <= 384 * 1024, `${check.sampledBytes} bytes compared`);
      const samples = b.stats.log.filter((r) => !r.probe);
      assert.equal(samples.length, check.samples, "one request per sample");
      assert.ok(samples.every((r) => r.ifRange === null), "no If-Range without a validator");
      assert.equal(d.etag, '"v1"', "the old ETag is kept when the new address has none");

      // A weak tag that agrees is no disagreement, and no confirmation either.
      const weak = await d.rebind({ url: `${c.base}/file` });
      assert.deepEqual([weak.validators, weak.progress], ["none", true]);
      assert.ok(weak.samples > 8, `${weak.samples} samples`);
      assert.ok(c.stats.log.filter((r) => !r.probe).every((r) => r.ifRange === date), "If-Range with the date, not the weak tag");

      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.equal(sha(await readFile(d.targetPath)), sha(body));
    });
  } finally {
    for (const server of [a, b, c]) await server.close();
  }
});

test("a new address gets the session only on the same site, or when a fresh one is given", async () => {
  const body = randomBytes(8 * MB);
  let expired = false;
  const a = await serve(body, { delayFor: () => 25, accepts: (req) => !(expired && query(req, "sig") === "old") });
  const b = await serve(body);
  const c = await serve(body);
  const sent = (server, from) =>
    server.stats.log.slice(from).map((r) => ({
      cookie: r.headers.cookie, authorization: r.headers.authorization, referer: r.headers.referer, ua: r.headers["user-agent"],
    }));
  try {
    await withTemp(async (dir) => {
      const headers = { cookie: "session=A", authorization: "Bearer A", referer: "https://a.example/page", "user-agent": "Browser/1.0" };
      const d = await expiredDownload(dir, a, () => {
        expired = true;
      }, { headers, path: "/file?sig=old" });
      const full = { cookie: "session=A", authorization: "Bearer A", referer: "https://a.example/page", ua: "Browser/1.0" };

      // The same site: everything is kept.
      let from = a.stats.log.length;
      await d.rebind({ url: `${a.base}/file?sig=new` });
      assert.ok(sent(a, from).length > 1);
      for (const got of sent(a, from)) assert.deepEqual(got, full, "same origin");
      assert.deepEqual(d.headers, headers);

      // Another site: no cookie and no Authorization; the referer and the user agent stay.
      await d.rebind({ url: `${b.base}/file` });
      assert.ok(sent(b, 0).length > 1);
      for (const got of sent(b, 0)) assert.deepEqual(got, { ...full, cookie: undefined, authorization: undefined }, "another origin");
      assert.deepEqual(d.headers, { referer: "https://a.example/page", "user-agent": "Browser/1.0" });

      // A fresh capture replaces everything.
      await d.rebind({ url: `${c.base}/file`, headers: { Cookie: "session=C" } });
      for (const got of sent(c, 0)) assert.deepEqual(got, { cookie: "session=C", authorization: undefined, referer: undefined, ua: USER_AGENT });
      assert.deepEqual(d.headers, { cookie: "session=C" });
      assert.equal(d.firstAddress, `${a.base}/file`, "the first address is remembered, without its query");

      from = c.stats.log.length;
      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.ok(sent(c, from).every((got) => got.cookie === "session=C"), "the transfer uses the fresh session");
    });
  } finally {
    for (const server of [a, b, c]) await server.close();
  }
});

test("a check of a new address gives way to a start, a cancel and a restart", async () => {
  const body = randomBytes(8 * MB);
  let expired = false;
  let held = null; // while set, B holds every sample until it resolves
  const a = await serve(body, { delayFor: () => 25, accepts: () => !expired });
  const b = await serve(body, { holdFor: (r) => (r.probe ? null : held) });
  try {
    await withTemp(async (dir) => {
      const d = await expiredDownload(dir, a, () => {
        expired = true;
      });
      /** A check of B's `round`, stopped at its first sample while `meanwhile` runs. Resolves with how the check ended. */
      const during = async (round, meanwhile) => {
        let release;
        held = new Promise((resolve) => (release = resolve));
        const from = b.stats.log.length;
        const checking = d.rebind({ url: `${b.base}/file?round=${round}` }).then((check) => ({ check }), (err) => ({ err }));
        await waitFor(() => b.stats.log.slice(from).some((r) => !r.probe), `the first sample of ${round}`);
        await meanwhile();
        release();
        held = null;
        return checking;
      };

      const url = d.url;
      const started = await during("start", () => d.start()); // fails at once: A answers 403
      assert.equal(started.err?.reason, "busy", "a start during the check");
      assert.equal(d.url, url);

      let second;
      const first = await during("again", async () => {
        second = await d.rebind({ url: `${b.base}/file?round=other` }).then(() => null, (err) => err);
      });
      assert.equal(second?.reason, "busy", "a second check of the same download is refused at once");
      assert.ok(first.check?.progress, `the first check went on: ${first.err?.message}`);
      assert.equal(d.url, `${b.base}/file?round=again`);

      const restarted = await during("restart", () => d.startOver());
      assert.equal(restarted.err?.reason, "busy", "a restart during the check");
      assert.equal(d.url, `${b.base}/file?round=again`);

      const cancelled = await during("cancel", () => d.cancel());
      assert.equal(cancelled.err?.reason, "busy", "a cancel during the check");
      assert.equal(d.url, `${b.base}/file?round=again`);
      assert.deepEqual(await readdir(dir), [], "the cancel removed the part");

      // Nothing on disk: any address that answers is taken, without a comparison.
      const check = await d.rebind({ url: `${b.base}/file` });
      assert.deepEqual([check.progress, check.samples], [false, 0]);
      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.equal(sha(await readFile(d.targetPath)), sha(body));
    });
  } finally {
    await a.close();
    await b.close();
  }
});

test("a resume that finds another file asks before starting over", async () => {
  for (const what of ["another size", "another version", "no more ranges"]) {
    const body = randomBytes(8 * MB);
    const newBody = { "another size": randomBytes(6 * MB), "another version": randomBytes(8 * MB) }[what] ?? null;
    let ignoreRanges = false;
    const srv = await serve(body, { delayFor: () => 25, faultFor: () => (ignoreRanges ? "ignore-range" : "none") });
    try {
      await withTemp(async (dir) => {
        const d = new Download({ url: `${srv.base}/file`, dir, connections: 4 }, TUNED);
        const run = d.start();
        await waitFor(() => d.received >= 2 * MB, "about 2 MiB");
        await d.pause();
        await run;
        const part = sha(await readFile(d.partPath));
        if (newBody) srv.replaceAfter(srv.stats.requests, newBody, '"v2"');
        else ignoreRanges = true;

        await d.start();
        assert.equal(d.status, "error", what);
        assert.equal(d.error, newBody ? ADDRESS_CHANGED : NO_RESUME, what);
        assert.equal(d.linkExpired, true, what);
        assert.equal(sha(await readFile(d.partPath)), part, `${what}: the partial file changed`);
        assert.ok(await partMatches(d, body), `${what}: the downloaded ranges are the old file's`);

        // A restart that never began has discarded nothing.
        d.startOver();
        srv.setDown(true);
        await d.start();
        assert.equal(d.status, "error", `${what}: with the server away`);
        assert.equal(sha(await readFile(d.partPath)), part, `${what}: a restart that failed to begin changed the part`);
        assert.ok(await partMatches(d, body), `${what}: the progress file changed`);

        srv.setDown(false);
        await d.start();
        assert.equal(d.status, "completed", `${what}: ${d.error}`);
        assert.equal(sha(await readFile(d.targetPath)), sha(newBody ?? body), what);
        assert.deepEqual(await readdir(dir), ["test file.bin"], what);
      });
    } finally {
      await srv.close();
    }
  }
});

test("samples lie in what was downloaded, and validators are compared", () => {
  const KB = 1024;
  const inside = (segments, plan, why) => {
    for (const p of plan) {
      assert.ok(p.length > 0, why);
      const ok = (pos) => segments.some((s) => pos >= s.start && pos < s.start + Math.min(s.received, s.end - s.start + 1));
      assert.ok(ok(p.start) && ok(p.start + p.length - 1), `${why}: ${JSON.stringify(p)} is not in what was downloaded`);
      for (let i = p.start; i < p.start + p.length; i += 512) assert.ok(ok(i), `${why}: byte ${i} of ${JSON.stringify(p)} was not downloaded`);
    }
  };
  const seeded = (seed) => () => (seed = (seed * 48271) % 2147483647) / 2147483647;
  // Finished, half done, untouched, a quarter done. Runs: [0, 64K + 32K), and [192K, 192K + 16K).
  const segments = [
    { start: 0, end: 64 * KB - 1, received: 64 * KB },
    { start: 64 * KB, end: 128 * KB - 1, received: 32 * KB },
    { start: 128 * KB, end: 192 * KB - 1, received: 0 },
    { start: 192 * KB, end: 256 * KB - 1, received: 16 * KB },
  ];
  for (let round = 1; round <= 50; round++) {
    const count = 4 + (round % 21);
    const plan = samplePlan(segments, { count, length: 4 * KB, random: seeded(round) });
    assert.ok(plan.length >= 4 && plan.length <= count, `round ${round}: ${plan.length} samples`);
    inside(segments, plan, `round ${round}`);
    assert.deepEqual(plan.slice(0, 3), [
      { start: 0, length: 4 * KB }, // the head of the file
      { start: 92 * KB, length: 4 * KB }, // the end of the longest run, where new data will be appended
      { start: 204 * KB, length: 4 * KB }, // the end of the other run
    ], `round ${round}`);
    for (let i = 0; i < plan.length; i++) {
      for (let j = i + 1; j < plan.length; j++) {
        const [p, q] = [plan[i], plan[j]];
        assert.ok(p.start + p.length <= q.start || q.start + q.length <= p.start, `round ${round}: ${JSON.stringify([p, q])} overlap`);
      }
    }
  }
  assert.deepEqual(samplePlan(segments, { count: 8, random: seeded(3) }), samplePlan(segments, { count: 8, random: seeded(3) }), "the same numbers give the same plan");
  assert.equal(samplePlan(segments, { count: 2, length: 4 * KB }).length, 2, "never more than asked for");
  assert.deepEqual(samplePlan([], { count: 8 }), []);
  assert.deepEqual(samplePlan([{ start: 0, end: MB - 1, received: 0 }], { count: 8 }), [], "nothing downloaded gives none");
  assert.deepEqual(samplePlan(segments, { count: 0 }), []);
  assert.deepEqual(samplePlan([{ start: 0, end: MB - 1, received: 1000 }], { count: 8 }), [{ start: 0, length: 1000 }], "a part of 1,000 bytes");
  const notAtZero = [{ start: 0, end: 64 * KB - 1, received: 0 }, { start: 64 * KB, end: 128 * KB - 1, received: 8 * KB }];
  assert.deepEqual(samplePlan(notAtZero, { count: 1, length: 4 * KB }), [{ start: 68 * KB, length: 4 * KB }], "no data at offset 0");

  for (let round = 0; round < 200; round++) {
    const size = 1 + Math.floor(Math.random() * 512 * KB);
    const layout = planSegments(size, 1 + Math.floor(Math.random() * 8), 16 * KB).map((s) => ({
      ...s, received: Math.random() < 0.3 ? 0 : Math.floor(Math.random() * (s.end - s.start + 2)),
    }));
    const count = 1 + Math.floor(Math.random() * 24);
    const plan = samplePlan(layout, { count, length: 1 + Math.floor(Math.random() * 16 * KB) });
    assert.ok(plan.length <= count, "count");
    inside(layout, plan, `random layout ${round}`);
    if (layout[0].received > 0) assert.equal(plan[0].start, 0, "the head of the file comes first");
  }

  const date = "Mon, 01 Jan 2024 00:00:00 GMT";
  const later = "Tue, 02 Jan 2024 00:00:00 GMT";
  const table = [
    ['"a"', null, '"a"', null, "same"],
    ['W/"a"', null, '"a"', null, "none"],
    ['W/"a"', null, 'W/"a"', null, "none"],
    ['W/"a"', null, '"b"', null, "differ"],
    ['"a"', null, '"b"', null, "differ"],
    [null, date, null, date, "same"],
    [null, date, null, later, "differ"],
    ['"a"', date, '"a"', later, "differ"],
    ['W/"a"', date, '"a"', date, "same"],
    ['"a"', null, null, date, "none"],
    [null, null, null, null, "none"],
  ];
  for (const [etag, lastModified, otherEtag, otherLastModified, expected] of table) {
    const row = JSON.stringify([etag, lastModified, otherEtag, otherLastModified]);
    assert.equal(compareValidators(etag, lastModified, otherEtag, otherLastModified), expected, row);
    assert.equal(compareValidators(otherEtag, otherLastModified, etag, lastModified), expected, `${row}, the other way round`);
  }
});

test("a new address works after a restart, through the manager", async () => {
  const body = randomBytes(8 * MB);
  let expired = false;
  const a = await serve(body, { delayFor: () => 25, accepts: () => !expired });
  const b = await serve(body);
  try {
    await withTemp(async (dir) => {
      const options = { dataDir: join(dir, "data"), downloadDir: dir, settings: { connections: 4 } };
      const first = new DownloadManager(options);
      const d = first.add({ url: `${a.base}/file?sig=old` });
      await waitFor(() => d.received >= 2 * MB, "about 2 MiB");
      await first.shutdown();
      expired = true;
      const askedA = a.stats.requests;

      const second = new DownloadManager(options);
      await second.load();
      const restored = second.get(d.id);
      assert.equal(restored.status, "paused");
      assert.deepEqual(restored.toJSON().segments, [], "the progress is only in the sidecar");
      const { download, check } = await second.rebind(d.id, { url: `${b.base}/file`, headers: { "x-other": "dropped" } });
      assert.deepEqual([check.progress, check.validators], [true, "same"]);
      const saved = JSON.parse(await readFile(second.file, "utf8")).downloads.find((r) => r.id === d.id);
      assert.deepEqual(
        [saved.url, saved.firstAddress, typeof saved.refreshedAt, saved.linkExpired],
        [`${b.base}/file`, `${a.base}/file`, "number", false],
        "the list on disk has the new address at once",
      );
      assert.deepEqual(download.headers, {}, "only the headers add() would keep");

      await waitFor(() => ["completed", "error"].includes(download.status), "the end");
      assert.equal(download.status, "completed", download.error);
      assert.equal(sha(await readFile(download.targetPath)), sha(body));
      assert.ok(b.stats.bytes < body.length - MB, `B served ${b.stats.bytes} bytes`);
      assert.equal(a.stats.requests, askedA, "the expired address was not needed");
      await second.shutdown();
    });
  } finally {
    await a.close();
    await b.close();
  }
});

test("a redirect target that expires is asked for again", async (t) => {
  for (const renewed of [true, false]) {
    const body = randomBytes(8 * MB);
    let srv = null;
    // Two seconds into the transfer the signed target stops working; the stable /redirect hands out a fresh one, or not.
    const late = () => srv.stats.bytes >= 2 * MB;
    srv = await serve(body, {
      delayFor: (start) => (start >= 4 * MB ? 60 : 0), // the second half is slow: the first half's connections go on to help
      location: () => (renewed && late() ? "/file?t=2" : "/file?t=1"),
      accepts: (req) => !(query(req, "t") === "1" && late()),
    });
    const asked = () => srv.stats.log.filter((r) => r.path === "/redirect").length;
    try {
      await withTemp(async (dir) => {
        const d = new Download({ url: `${srv.base}/redirect`, dir, connections: 4 }, TUNED);
        const statuses = [];
        d.on("status", (status) => statuses.push(status));
        const started = Date.now();
        await d.start();
        const took = Date.now() - started;
        t.diagnostic(`renewed ${renewed}: ${took} ms, /redirect asked ${asked()} times, ${srv.stats.requests} requests`);
        if (renewed) {
          assert.equal(d.status, "completed", d.error);
          assert.ok(!statuses.includes("error"), "the download went through error");
          assert.equal(sha(await readFile(d.targetPath)), sha(body));
          assert.ok(asked() >= 2, `/redirect asked ${asked()} times`);
          assert.ok(srv.stats.log.some((r) => r.path === "/file?t=2" && !r.probe), "a range was asked of the fresh target");
        } else {
          assert.equal(d.status, "error");
          assert.match(d.error, /403/);
          assert.equal(d.linkExpired, true);
          const most = 2 + Math.ceil(took / TUNED.tuning.recoverMs);
          assert.ok(asked() <= most, `/redirect asked ${asked()} times in ${took} ms, at most ${most}`);
        }
      });
    } finally {
      await srv.close();
    }
  }
});

const CLI = fileURLToPath(new URL("../src/cli.js", import.meta.url));

/** Run the command line to its end: its exit code and what it printed. */
function cli(args) {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [CLI, ...args], { stdio: ["ignore", "pipe", "pipe"] });
    const timer = setTimeout(() => child.kill(), 60_000);
    let stdout = "";
    let stderr = "";
    child.stdout.on("data", (chunk) => (stdout += chunk));
    child.stderr.on("data", (chunk) => (stderr += chunk));
    child.on("error", reject);
    child.on("close", (code) => {
      clearTimeout(timer);
      resolve({ code, stdout, stderr });
    });
  });
}

/** An unfinished download in `dir`, as the command line leaves it after Ctrl+C: the same engine, the same files. */
async function unfinished(url, dir) {
  const d = new Download({ url, dir, connections: 4 }, TUNED);
  const run = d.start();
  await waitFor(() => d.received >= 2 * MB, "about 2 MiB");
  await d.pause();
  await run;
  return d;
}

test("the command line continues with a new link, or restarts, when asked", async () => {
  const help = await cli(["--help"]);
  assert.equal(help.code, 0);
  assert.match(help.stdout, /--continue/);
  assert.match(help.stdout, /--restart/);

  const body = randomBytes(8 * MB);
  let expired = false;
  const a = await serve(body, { delayFor: () => 25, accepts: () => !expired });
  const b = await serve(body);
  try {
    await withTemp(async (dir) => {
      const old = `${a.base}/file?sig=old`;
      const d = await unfinished(old, dir);
      expired = true;
      const part = sha(await readFile(d.partPath));

      const again = await cli([old, "-o", dir, "-c", "4"]);
      assert.equal(again.code, 1, again.stdout + again.stderr);
      assert.match(again.stderr, /Download failed: HTTP 403/);
      assert.match(again.stderr, /new link and --continue, or with --restart/);
      assert.equal(sha(await readFile(d.partPath)), part, "the part is kept");

      const both = await cli([`${b.base}/file`, "-o", dir, "--continue", "--restart"]);
      assert.equal(both.code, 1);
      assert.match(both.stderr, /not both/);

      const continued = await cli([`${b.base}/file`, "-o", dir, "-c", "4", "--continue"]);
      assert.equal(continued.code, 0, continued.stdout + continued.stderr);
      assert.match(continued.stdout, /Same file \(\d+ samples compared\)\. Continuing with the new link\./);
      assert.match(continued.stdout, /Resuming test file\.bin/);
      assert.equal(sha(await readFile(join(dir, "test file.bin"))), sha(body));
      assert.ok(b.stats.bytes < body.length - MB, `the new link served ${b.stats.bytes} bytes`);
      assert.deepEqual(await readdir(dir), ["test file.bin"]);
    });

    expired = false;
    await withTemp(async (dir) => {
      await unfinished(`${a.base}/file`, dir);
      const bodyB = randomBytes(6 * MB);
      a.replaceAfter(a.stats.requests, bodyB, '"v2"');

      const asked = await cli([`${a.base}/file`, "-o", dir, "-c", "4"]);
      assert.equal(asked.code, 1, asked.stdout + asked.stderr);
      assert.ok(asked.stderr.includes(`Download failed: ${ADDRESS_CHANGED}`), asked.stderr);
      assert.match(asked.stderr, /--restart to download from the beginning/);

      const restarted = await cli([`${a.base}/file`, "-o", dir, "-c", "4", "--restart"]);
      assert.equal(restarted.code, 0, restarted.stdout + restarted.stderr);
      assert.match(restarted.stdout, /Downloading test file\.bin/);
      assert.equal(sha(await readFile(join(dir, "test file.bin"))), sha(bodyB), "the file as it is now");
      assert.deepEqual(await readdir(dir), ["test file.bin"]);
    });
  } finally {
    await a.close();
    await b.close();
  }
});

test("the command line prints no control characters from its arguments", async () => {
  await withTemp(async (dir) => {
    // No server is asked: the name is given, and the limit is refused before the download starts.
    const odd = await cli(["http://127.0.0.1:9/file", "-n", "x.bin", "-o", dir, "-l", "1\u001b[2Kk\u202e"]);
    assert.equal(odd.code, 1);
    assert.match(odd.stderr, /Invalid size: 1\[2Kk/);
    assert.doesNotMatch(odd.stderr, /[\u001b\u202e]/);
    // Node's own message about a missing value takes several lines, and keeps them.
    const missing = await cli(["http://127.0.0.1:9/file", "-o", dir, "-l", "-5"]);
    assert.equal(missing.code, 1);
    assert.match(missing.stderr, /ambiguous\.\nDid you/);
  });
});

test("the queue starts and pauses at the schedule's times", async () => {
  const body = randomBytes(4 * MB);
  const srv = await serve(body, { delayFor: () => 40 });
  try {
    await withTemp(async (dir) => {
      const clock = { now: new Date(2026, 11, 14, 0, 59, 59) };
      const schedule = { start: "01:00", stop: "07:00" };
      const manager = new DownloadManager({ dataDir: join(dir, "data"), downloadDir: dir, settings: { maxConcurrent: 2, connections: 2, schedule }, now: () => clock.now });
      Object.assign(manager.settings.schedule, { lastStart: "2026-12-13T01:00", lastStop: "2026-12-13T07:00" }); // as load() restores them
      const said = [];
      manager.on("schedule", (text) => said.push(text));
      const items = [0, 1, 2].map((n) => manager.add({ url: `${srv.base}/file?n=${n}`, fileName: `f${n}.bin`, start: false }));
      manager.tick();
      assert.deepEqual(items.map((d) => d.status), ["paused", "paused", "paused"], "a second before the start");

      clock.now = new Date(2026, 11, 14, 1, 0, 0);
      manager.tick();
      assert.deepEqual(said, ["Scheduled start: 3 downloads."]);
      await waitFor(() => items.filter((d) => d.status === "downloading").length === 2 && items.some((d) => d.received > 0), "two downloads to run");
      assert.equal(items.filter((d) => d.status === "queued").length, 1, "the third waits for a slot");
      manager.tick();
      assert.equal(said.length, 1, "a start happens once");

      clock.now = new Date(2026, 11, 14, 7, 0, 0);
      manager.tick();
      await waitFor(() => items.every((d) => d.status === "paused" && !d.isRunning), "everything to be paused");
      assert.deepEqual(said.slice(1), ["Scheduled stop: the downloads are paused."]);
      assert.ok(items.some((d) => d.received > 0) && !items.some((d) => d.status === "completed"));

      clock.now = new Date(2026, 11, 15, 1, 0, 0); // the next night continues them
      manager.tick();
      await waitFor(() => items.every((d) => d.status === "completed"), "the downloads to finish the next night", 40_000);
      for (const n of [0, 1, 2]) assert.equal(sha(await readFile(join(dir, `f${n}.bin`))), sha(body), `f${n}.bin`);
      await manager.shutdown();
    });
  } finally {
    await srv.close();
  }
});

// ---- Checksums (1.8.0) ---------------------------------------------------------------------------

test("checksums are read the way they are copied, and from headers", () => {
  const value = sha(Buffer.from("test"));
  const want = `sha256:${value}`;
  const base64 = "n4bQgYhMfWWaL+qgxVrQFaO/TxsrC4Is0V1sFbDwCgg=";
  const pairs = value.match(/../g);
  for (const text of [
    value, value.toUpperCase(), `  ${value}\r\n`, `sha256:${value}`, `SHA-256=${value}`, `SHA256: ${value}`, `sha2-256:${value}`, `\`${value}\``,
    `${value}  tool.zip`, `${value} *tool.zip`, `SHA256 (tool.zip) = ${value}`, pairs.join(" "), pairs.join(":").toUpperCase(),
    `sha256-${base64}`, `sha-256=:${base64}:`, `SHA-256=${base64}`,
    `SHA256 hash of tool.zip:\r\n${value}\r\nCertUtil: -hashfile command completed successfully.`,
  ]) assert.equal(parseChecksum(text).checksum, want, text);
  assert.equal(parseChecksum("a".repeat(32)).checksum, `md5:${"a".repeat(32)}`);
  assert.equal(parseChecksum("a".repeat(40)).checksum, `sha1:${"a".repeat(40)}`);
  assert.equal(parseChecksum("c".repeat(128)).checksum, `sha512:${"c".repeat(128)}`);
  assert.deepEqual(parseChecksum(""), { checksum: null, problem: null });
  assert.match(parseChecksum("hello").problem, /isn't a checksum/);
  assert.match(parseChecksum(value.slice(0, 63)).problem, /this has 63/);
  assert.match(parseChecksum(`md5:${value}`).problem, /MD5 checksums have 32/);
  assert.match(parseChecksum(`sha3-256:${value}`).problem, /can't check sha3-256/);
  assert.match(parseChecksum("https://example.com/files/tool.zip").problem, /isn't a checksum/);
  assert.match(parseChecksum(`${value}\n${sha(Buffer.from("other"))}`).problem, /more than one/);
  assert.ok(isLegacy("md5") && isLegacy("sha1") && !isLegacy("sha256"));

  const md5 = createHash("md5").update("test").digest("base64");
  assert.equal(fromHeaders({ "repr-digest": `sha-512=:${createHash("sha512").update("test").digest("base64")}:, sha-256=:${base64}:` }, false), want);
  assert.equal(fromHeaders({ digest: `MD5=${md5}, SHA-256=${base64}` }, false), want);
  assert.match(fromHeaders({ "x-goog-hash": `crc32c=O77zAQ==, md5=${md5}` }, false), /^md5:/);
  assert.equal(fromHeaders({ "content-digest": `sha-256=:${base64}:`, "content-md5": md5 }, false), null, "about one part's content");
  assert.match(fromHeaders({ "content-md5": md5 }, true), /^md5:/);
  assert.equal(fromHeaders({ "repr-digest": "sha-256=:AAAA:" }, false), null);
  assert.equal(fromHeaders({}, false), null);
});

test("a finished file is compared with its checksum before it gets its name", async () => {
  const body = randomBytes(4 * MB);
  const srv = await serve(body);
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${srv.base}/file`, dir, connections: 4, checksum: `sha256:${sha(body)}`, checksumFrom: "you" });
      const seen = [];
      d.on("details", async () => seen.push({ status: d.status, verifying: d.verifying, files: await readdir(dir) }));
      let early = false;
      d.on("status", (status) => { if (status === "completed" && d.verify !== "verified") early = true; });
      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.equal(d.verify, "verified");
      assert.equal(d.toJSON().sha256, sha(body));
      assert.ok(!early, "complete before the check had its answer");
      await wait(50);
      assert.ok(seen.some((s) => s.status === "downloading" && s.verifying && s.files.includes("test file.bin.part")), JSON.stringify(seen));
      assert.ok(await d.hashIsCurrent());
      assert.deepEqual(await readdir(dir), ["test file.bin"]);
      const record = d.toRecord();
      assert.equal(record.verify, "verified");
      assert.equal(record.hashes.sha256, sha(body));
      assert.equal(record.verifying, undefined);

      const wrong = new Download({ url: `${srv.base}/file`, dir, connections: 4, checksum: `md5:${"0".repeat(32)}`, checksumFrom: "you" });
      await wrong.start();
      assert.equal(wrong.status, "completed", "a mismatch is a result, not a failure");
      assert.equal(wrong.verify, "mismatch");
      assert.equal(wrong.toJSON().sha256, sha(body), "the SHA-256 comes with another kind");
      assert.equal(sha(await readFile(wrong.targetPath)), sha(body), "the file is kept");
      await wrong.expect(`sha256:${sha(body)}`);
      assert.equal(wrong.verify, "verified", "a corrected value is compared at once");
    });
  } finally {
    await srv.close();
  }
});

test("a check that is stopped leaves a finished download; it can be made later", async () => {
  const body = randomBytes(4 * MB);
  const srv = await serve(body);
  try {
    await withTemp(async (dir) => {
      let blocks = 0;
      const slow = { tuning: { afterHashBlock: async () => { blocks++; await wait(300); } } };
      const d = new Download({ url: `${srv.base}/file`, dir, connections: 4, checksum: `sha256:${sha(body)}`, checksumFrom: "you" }, slow);
      const run = d.start();
      await waitFor(() => d.verifying && blocks > 0, "the check");
      assert.equal(d.status, "downloading");
      assert.ok(d.toJSON().verifyProgress > 0 && d.toJSON().verifyProgress < 1);
      const started = Date.now();
      await d.pause();
      await run;
      assert.ok(Date.now() - started < 1000, `stopping took ${Date.now() - started} ms`);
      assert.equal(d.status, "completed");
      assert.equal(d.verify, "unknown");
      assert.match(d.verifyNote, /stopped/);
      assert.deepEqual(await readdir(dir), ["test file.bin"]);
      d.tuning.afterHashBlock = undefined;
      assert.equal(await d.checkNow(), "verified");

      // The file changes on disk afterwards.
      await writeFile(d.targetPath, Buffer.concat([body, Buffer.from("x")]));
      assert.equal(await d.hashIsCurrent(), false);
      assert.equal(await d.checkNow(), "mismatch");
      await rm(d.targetPath);
      assert.equal(await d.checkNow(), "unknown");
      assert.match(d.verifyNote, /no longer/);
    });
  } finally {
    await srv.close();
  }
});

test("one connection hashes the file as it writes it; a resumed download is checked as it is on disk", async () => {
  const body = randomBytes(6 * MB);
  const srv = await serve(body, { delayFor: () => 10 });
  try {
    await withTemp(async (dir) => {
      let passes = 0;
      const counting = { tuning: { afterHashBlock: () => { passes++; } } };
      const single = new Download({ url: `${srv.base}/norange`, dir, connections: 8, checksum: `sha256:${sha(body)}`, checksumFrom: "you" }, counting);
      await single.start();
      assert.equal(single.status, "completed", single.error);
      assert.equal(single.verify, "verified");
      assert.equal(passes, 0, "hashed on the way, not read again");
      const plain = new Download({ url: `${srv.base}/norange`, dir, connections: 8 }, counting);
      await plain.start();
      assert.equal(plain.verify, null);
      assert.equal(plain.toJSON().sha256, sha(body), "nothing expected: the SHA-256 is there all the same");

      const d = new Download({ url: `${srv.base}/file`, dir, connections: 4, checksum: `sha256:${sha(body)}`, checksumFrom: "you" });
      const run = d.start();
      await waitFor(() => d.received > 2 * MB, "some progress");
      await d.pause();
      await run;
      // One byte of what the first run wrote goes wrong on the disk. No reply of the second run can show it.
      const written = d.segments.find((s) => s.received > 0);
      const part = await readFile(d.partPath);
      part[written.start] ^= 0xff;
      await writeFile(d.partPath, part);
      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.equal(d.verify, "mismatch", "the check reads the disk, not the network");
    });
  } finally {
    await srv.close();
  }
});

test("a server's digest headers are used, and never against the user's own value", async () => {
  const body = randomBytes(2 * MB);
  const right = createHash("sha256").update(body).digest("base64");
  const wrong = createHash("sha256").update("another file").digest("base64");
  const run = async (extra, { path = "/file", own } = {}) => {
    const srv = await serve(body, { extra });
    try {
      let item;
      await withTemp(async (dir) => {
        item = new Download({ url: `${srv.base}${path}`, dir, connections: 4, ...(own ? { checksum: own, checksumFrom: "you" } : {}) });
        await item.start();
        assert.equal(item.status, "completed", item.error);
      });
      return item;
    } finally {
      await srv.close();
    }
  };
  const good = await run(() => ({ "repr-digest": `sha-256=:${right}:` }));
  assert.deepEqual([good.verify, good.expectedFrom, good.expectedWhere], ["verified", "server", "127.0.0.1"]);
  assert.equal((await run(() => ({ digest: `SHA-256=${right}` }))).verify, "verified");
  assert.equal((await run(() => ({ "repr-digest": `sha-256=:${wrong}:` }))).verify, "mismatch");
  // A server that takes "Digest" to mean "of this reply": the probe's reply carries one byte.
  const misread = await run((r) => ({ digest: `SHA-256=${createHash("sha256").update(body.subarray(r.start, (r.end ?? body.length - 1) + 1)).digest("base64")}` }));
  assert.deepEqual([misread.verify, misread.expected], [null, null], "a digest of the reply is not held against the file");
  const part = await run(() => ({ "content-md5": createHash("md5").update("x").digest("base64") }));
  assert.equal(part.expected, null, "a header about one part's content is not used");
  const whole = await run(() => ({ "content-md5": createHash("md5").update(body).digest("base64") }), { path: "/norange" });
  assert.deepEqual([whole.verify, whole.expected.split(":")[0]], ["verified", "md5"]);
  const own = await run(() => ({ "repr-digest": `sha-256=:${wrong}:` }), { own: `sha256:${sha(body)}` });
  assert.deepEqual([own.verify, own.expectedFrom], ["verified", "you"]);

  // The link's own site names the checksum and sends the download on to another server (Metalink/HTTP).
  const mirror = await serve(body);
  const site = await serve(body, { location: () => `${mirror.base}/file`, extra: () => ({ digest: `SHA-256=${right}` }) });
  try {
    await withTemp(async (dir) => {
      const d = new Download({ url: `${site.base}/redirect`, dir, connections: 4 });
      await d.start();
      assert.equal(d.status, "completed", d.error);
      assert.deepEqual([d.verify, d.expectedFrom, d.expectedWhere], ["verified", "site", "127.0.0.1"]);
    });
  } finally {
    await site.close();
    await mirror.close();
  }
});

test("checksums are saved with the list; a download being checked gives up its place", async () => {
  const body = randomBytes(2 * MB);
  const srv = await serve(body);
  try {
    await withTemp(async (dir) => {
      const options = { dataDir: join(dir, "data"), downloadDir: join(dir, "files"), settings: { maxConcurrent: 1, connections: 2 } };
      const manager = new DownloadManager(options);
      assert.throws(() => manager.add({ url: `${srv.base}/file`, checksum: "sha256:abc" }), (err) => err.status === 400 && /this has 3/.test(err.message));
      assert.equal(manager.list().length, 0);
      const first = manager.add({ url: `${srv.base}/file`, fileName: "one.bin", checksum: `${sha(body)} *one.bin` });
      let held = true;
      first.tuning.afterHashBlock = async () => { while (held) await wait(20); };
      const second = manager.add({ url: `${srv.base}/file`, fileName: "two.bin", checksum: `SHA256: ${sha(Buffer.from("another file"))}` });
      await waitFor(() => first.verifying, "the first download being checked");
      await waitFor(() => second.status === "completed", "the second download, started while the first is checked");
      assert.equal(first.status, "downloading");
      held = false;
      await waitFor(() => first.status === "completed", "the first check");
      assert.deepEqual([first.verify, second.verify], ["verified", "mismatch"]);
      await manager.configure(second.id, { checksum: sha(body) });
      assert.equal(second.verify, "verified", "a corrected value, through the manager");
      await assert.rejects(manager.configure(second.id, { checksum: "nonsense" }), (err) => err.status === 400);
      await manager.shutdown();

      const again = new DownloadManager(options);
      await again.load();
      const [a, b] = ["one.bin", "two.bin"].map((name) => again.list().find((d) => d.fileName === name));
      assert.deepEqual([a.verify, a.sha256, a.checksumFrom], ["verified", sha(body), "you"]);
      assert.equal(b.verify, "verified");
      assert.throws(() => again.verify("missing"), (err) => err.status === 404);
      await again.shutdown();
    });
  } finally {
    await srv.close();
  }
});
