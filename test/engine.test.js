import { test } from "node:test";
import assert from "node:assert/strict";
import http from "node:http";
import { createHash, randomBytes } from "node:crypto";
import { mkdtemp, readdir, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { Download } from "../src/engine/download.js";
import { DownloadManager } from "../src/engine/manager.js";
import { isDone, planSegments, splitForHelper, validSegments } from "../src/engine/segments.js";
import { fileNameFrom, sanitizeFileName } from "../src/engine/http-client.js";

const MB = 1024 * 1024;
const sha = (buf) => createHash("sha256").update(buf).digest("hex");
const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/**
 * Local file server. /file (and any other path) honours Range and If-Range, /norange ignores both,
 * /redirect points at /file. `delayFor(start)` returns a per-64KiB-chunk delay for a request starting
 * at byte `start`. `faultFor(request)` makes chosen replies misbehave: "wrong-total", "wrong-start",
 * "no-content-range", "ignore-range", "forbidden" (403), "server-error" (500) or "headers-only"; and
 * `replaceAfter(requests, body, etag)` changes the file on the server: requests numbered above
 * `requests` see the new one, while transfers already running keep sending the old body.
 */
async function serve(body, { delayFor = () => 0, stallFor = () => false, faultFor = () => "none" } = {}) {
  const stats = { open: 0, maxOpen: 0, bytes: 0, requests: 0, faults: 0, log: [] };
  let replacement = null;
  const server = http.createServer(async (req, res) => {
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
    };
    stats.log.push(request);
    if (req.url === "/redirect") {
      res.writeHead(302, { location: "/file" });
      return res.end();
    }
    let [file, etag] = replacement && number > replacement.after ? [replacement.body, replacement.etag] : [body, '"v1"'];
    const fault = faultFor(request) ?? "none";
    if (fault !== "none") stats.faults++;
    if (fault === "forbidden" || fault === "server-error") {
      res.writeHead(fault === "forbidden" ? 403 : 500, { "content-length": 0 });
      return res.end();
    }

    const ranges = req.url !== "/norange";
    const honour = ranges && range && fault !== "ignore-range" && (!ifRange || ifRange === etag);
    const headers = {
      "content-type": "application/octet-stream",
      "content-disposition": 'attachment; filename="test file.bin"',
      etag,
    };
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
    if (fault === "headers-only") {
      res.flushHeaders();
      await new Promise((resolve) => (res.socket?.destroyed ? resolve() : res.once("close", resolve)));
      return;
    }
    if (fault === "wrong-total") file = Buffer.alloc(file.length, 0xee);

    const delay = delayFor(start);
    const stall = stallFor(start);
    for (let i = start; i <= end && !res.destroyed; i += 64 * 1024) {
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
  await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
  const base = `http://127.0.0.1:${server.address().port}`;
  return {
    base,
    stats,
    replaceAfter: (after, newBody, etag) => {
      replacement = { after, body: newBody, etag };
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
