import { test } from "node:test";
import assert from "node:assert/strict";
import http from "node:http";
import { spawn } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import { mkdir, mkdtemp, readdir, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { ADDRESS_CHANGED } from "../src/engine/download.js";
import { DownloadManager } from "../src/engine/manager.js";
import { startServer } from "../src/server.js";
import { VERSION } from "../src/version.js";
import { asRoot, whileInUse } from "./in-use.js";

const sha = (buf) => createHash("sha256").update(buf).digest("hex");
const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/** Raw HTTP call so Host and Origin can be set explicitly. */
function call(port, method, path, { headers = {}, body } = {}) {
  return new Promise((resolve, reject) => {
    const payload = body === undefined ? undefined : JSON.stringify(body);
    const req = http.request(
      {
        host: "127.0.0.1",
        port,
        method,
        path,
        headers: { host: `127.0.0.1:${port}`, ...(payload ? { "content-type": "application/json" } : {}), ...headers },
      },
      (res) => {
        const chunks = [];
        res.on("data", (c) => chunks.push(c));
        res.on("end", () => {
          const text = Buffer.concat(chunks).toString("utf8");
          resolve({ status: res.statusCode, json: text ? JSON.parse(text) : null });
        });
      },
    );
    req.on("error", reject);
    req.end(payload);
  });
}

test("API accepts the UI/extension, refuses websites, and completes a download", async () => {
  const body = randomBytes(2 * 1024 * 1024);
  const files = http.createServer((req, res) => {
    res.writeHead(200, { "content-length": body.length });
    res.end(body);
  });
  await new Promise((resolve) => files.listen(0, "127.0.0.1", resolve));
  const fileUrl = `http://127.0.0.1:${files.address().port}/payload.bin`;

  const dir = await mkdtemp(join(tmpdir(), "dsm-api-"));
  const app = await startServer({ port: 0, dataDir: join(dir, "data"), downloadDir: join(dir, "downloads") });
  try {
    const foreign = await call(app.port, "POST", "/api/downloads", {
      headers: { origin: "https://evil.example" },
      body: { url: fileUrl },
    });
    assert.equal(foreign.status, 403);

    const rebinding = await call(app.port, "GET", "/api/downloads", { headers: { host: `evil.example:${app.port}` } });
    assert.equal(rebinding.status, 403);

    const badUrl = await call(app.port, "POST", "/api/downloads", { body: { url: "not a url" } });
    assert.equal(badUrl.status, 400);

    const created = await call(app.port, "POST", "/api/downloads", {
      headers: { origin: "chrome-extension://abcdefghijklmnopabcdefghijklmnop" },
      body: { url: fileUrl, cookies: "session=1", referrer: "https://example.com/page" },
    });
    assert.equal(created.status, 201);
    assert.equal(created.json.headers, undefined, "cookies must never be echoed by the API");

    let entry;
    for (let i = 0; i < 200; i++) {
      entry = (await call(app.port, "GET", "/api/downloads")).json.find((d) => d.id === created.json.id);
      if (entry.status === "completed" || entry.status === "error") break;
      await wait(25);
    }
    assert.equal(entry.status, "completed", entry.error);
    assert.equal(sha(await readFile(join(dir, "downloads", "payload.bin"))), sha(body));

    const page = await call(app.port, "GET", "/api/ping");
    assert.equal(page.json.app, "download-speed-manager");
    assert.equal(page.json.version, VERSION);
  } finally {
    await app.close();
    files.closeAllConnections();
    await new Promise((resolve) => files.close(resolve));
    await rm(dir, { recursive: true, force: true });
  }
});

test("API answers 400, never 500, for input it can't use", async () => {
  const dir = await mkdtemp(join(tmpdir(), "dsm-api-"));
  const app = await startServer({ port: 0, dataDir: join(dir, "data"), downloadDir: join(dir, "downloads") });
  try {
    const kept = await call(app.port, "POST", "/api/downloads", { body: { url: "http://127.0.0.1:9/a.zip", start: false } });
    assert.equal(kept.status, 201);

    const bodies = [
      { url: "ftp://example.com/a.zip" },
      { url: "javascript:alert(1)" },
      { url: "file:///etc/passwd" },
      { url: "not a url" },
      { url: 123 },
      {},
      [],
      null,
    ];
    for (const body of bodies) {
      const reply = await call(app.port, "POST", "/api/downloads", { body });
      assert.equal(reply.status, 400, `POST ${JSON.stringify(body)}`);
      assert.ok(reply.json?.error, `POST ${JSON.stringify(body)} explains the problem`);
    }
    for (const [method, path] of [["PUT", "/api/settings"], ["PATCH", `/api/downloads/${kept.json.id}`]]) {
      const reply = await call(app.port, method, path, { body: null });
      assert.equal(reply.status, 400, `${method} ${path} with null`);
      assert.ok(reply.json?.error);
    }

    const list = (await call(app.port, "GET", "/api/downloads")).json;
    assert.deepEqual(list.map((d) => d.id), [kept.json.id], "nothing else was added");
    assert.equal((await call(app.port, "PATCH", "/api/downloads/does-not-exist", { body: {} })).status, 404);
  } finally {
    await app.close();
    await rm(dir, { recursive: true, force: true });
  }
});

/**
 * A file server that honours Range and If-Range, waiting `delay` ms after each 64 KiB. `source` is read at every
 * request, so a test can change the file (`body`, `etag`) or the pace. Keeps every request's headers.
 */
async function files(source) {
  const stats = { bytes: 0, log: [] };
  const server = http.createServer(async (req, res) => {
    stats.log.push({ url: req.url, headers: req.headers });
    const { body, etag = '"v1"', delay = 0 } = source;
    const range = /bytes=(\d+)-(\d*)/.exec(req.headers.range ?? "");
    const ifRange = req.headers["if-range"];
    const headers = { etag, "content-type": "application/octet-stream", "accept-ranges": "bytes" };
    let start = 0;
    let end = body.length - 1;
    let status = 200;
    if (range && (!ifRange || ifRange === etag)) {
      start = Number(range[1]);
      end = range[2] ? Math.min(Number(range[2]), end) : end;
      status = 206;
      headers["content-range"] = `bytes ${start}-${end}/${body.length}`;
    }
    headers["content-length"] = end - start + 1;
    res.writeHead(status, headers);
    for (let i = start; i <= end && !res.destroyed; i += 64 * 1024) {
      const chunk = body.subarray(i, Math.min(i + 64 * 1024, end + 1));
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
  return {
    base: `http://127.0.0.1:${server.address().port}`,
    stats,
    close: () => new Promise((resolve) => { server.closeAllConnections(); server.close(resolve); }),
  };
}

/** The download's entry in the list once it is complete or failed. */
async function finished(port, id) {
  let entry;
  for (let i = 0; i < 400; i++) {
    entry = (await call(port, "GET", "/api/downloads")).json.find((d) => d.id === id);
    if (entry.status === "completed" || entry.status === "error") break;
    await wait(25);
  }
  return entry;
}

test("API gives a download a new address, and refuses one that gives another file", async () => {
  const body = randomBytes(8 * 1024 * 1024);
  const a = await files({ body, delay: 80 });
  const b = await files({ body });
  const c = await files({ body: randomBytes(6 * 1024 * 1024) });
  const dir = await mkdtemp(join(tmpdir(), "dsm-api-"));
  const app = await startServer({ port: 0, dataDir: join(dir, "data"), downloadDir: join(dir, "downloads") });
  try {
    const created = await call(app.port, "POST", "/api/downloads", {
      body: { url: `${a.base}/payload.bin?token=OLD`, connections: 4, cookies: "session=OLD-SECRET" },
    });
    assert.equal(created.status, 201);
    const id = created.json.id;
    const download = app.manager.get(id);
    for (let i = 0; i < 400 && download.received < 1024 * 1024; i++) await wait(25);
    assert.ok(download.isRunning, "still downloading from the first address");
    const address = (body, headers) => call(app.port, "POST", `/api/downloads/${id}/address`, { body, headers });

    for (const bad of [{ url: "not a url" }, { url: "ftp://example.com/payload.bin" }, { url: "javascript:alert(1)" }, { url: 42 }, {}]) {
      const reply = await address(bad);
      assert.equal(reply.status, 400, JSON.stringify(bad));
      assert.equal(reply.json.reason, "bad-url", JSON.stringify(bad));
      assert.ok(reply.json.error);
    }
    assert.ok(download.isRunning, "a link that can't be used paused the download");
    assert.equal((await address({ url: `${b.base}/payload.bin` }, { origin: "https://evil.example" })).status, 403);
    assert.equal((await call(app.port, "POST", "/api/downloads/nope/address", { body: { url: `${b.base}/payload.bin` } })).status, 404);
    assert.equal(b.stats.log.length, 0, "nothing reached the new address");

    const other = await address({ url: `${c.base}/payload.bin` });
    assert.equal(other.status, 409);
    assert.equal(other.json.reason, "different-size");
    assert.ok(other.json.error.includes("6.00 MB"), other.json.error);
    assert.equal(download.url, `${a.base}/payload.bin?token=OLD`, "a refused address changed the download");
    assert.ok(["queued", "connecting", "downloading"].includes(download.status), `${download.status}: the download did not go on`);

    const moved = await address(
      { url: `${b.base}/payload.bin`, cookies: "session=NEW-SECRET", referrer: "https://b.example/page" },
      { origin: "chrome-extension://abcdefghijklmnopabcdefghijklmnop" },
    );
    assert.equal(moved.status, 200, JSON.stringify(moved.json));
    assert.equal(moved.json.url, `${b.base}/payload.bin`);
    assert.equal(moved.json.firstAddress, `${a.base}/payload.bin`, "the first address, without its query");
    assert.equal(moved.json.linkExpired, false);
    assert.equal(typeof moved.json.refreshedAt, "number");
    assert.deepEqual(
      [moved.json.check.validators, moved.json.check.progress, moved.json.check.samples > 0],
      ["same", true, true],
    );
    assert.equal(moved.json.headers, undefined, "headers are never echoed");
    assert.ok(!JSON.stringify(moved.json).includes("SECRET"), "cookies must never be echoed by the API");

    const entry = await finished(app.port, id);
    assert.equal(entry.status, "completed", entry.error);
    assert.equal(sha(await readFile(join(dir, "downloads", "payload.bin"))), sha(body));
    assert.ok(b.stats.bytes < body.length, `the new address served ${b.stats.bytes} bytes`);
    assert.ok(b.stats.log.every((r) => r.headers.cookie === "session=NEW-SECRET"), "the new session was used");
    assert.ok(!JSON.stringify(entry).includes("SECRET"));
    await app.manager.flush();
    const saved = JSON.parse(await readFile(app.manager.file, "utf8")).downloads.find((d) => d.id === id);
    assert.equal(saved.firstAddress, `${a.base}/payload.bin`, "the first address is saved");
    assert.equal(typeof saved.refreshedAt, "number");
    assert.ok(!JSON.stringify(saved).includes("OLD"), "nothing of the old link's token or session is kept");
  } finally {
    await app.close();
    for (const server of [a, b, c]) await server.close();
    await rm(dir, { recursive: true, force: true });
  }
});

test("API restarts a download from the beginning, and refuses to restart a complete one", async () => {
  const MiB = 1024 * 1024;
  const before = randomBytes(8 * MiB);
  const now = randomBytes(6 * MiB);
  const source = { body: before, delay: 40 };
  const server = await files(source);
  const dir = await mkdtemp(join(tmpdir(), "dsm-api-"));
  const app = await startServer({ port: 0, dataDir: join(dir, "data"), downloadDir: join(dir, "downloads") });
  try {
    const created = await call(app.port, "POST", "/api/downloads", { body: { url: `${server.base}/payload.bin`, connections: 4 } });
    const { id } = created.json;
    const download = app.manager.get(id);
    for (let i = 0; i < 400 && download.received < MiB; i++) await wait(25);
    assert.equal((await call(app.port, "POST", `/api/downloads/${id}/pause`)).status, 200);

    // The file on the server changed: Resume keeps what is on disk and says so.
    Object.assign(source, { body: now, etag: '"v2"', delay: 0 });
    assert.equal((await call(app.port, "POST", `/api/downloads/${id}/resume`)).status, 200);
    const asked = await finished(app.port, id);
    assert.equal(asked.status, "error");
    assert.equal(asked.error, ADDRESS_CHANGED);
    assert.equal(asked.linkExpired, true);
    const part = join(dir, "downloads", "payload.bin.part");
    assert.equal((await readFile(part)).length, before.length, "the part is kept");

    const restart = (headers) => call(app.port, "POST", `/api/downloads/${id}/restart`, { headers });
    assert.equal((await restart({ origin: "https://evil.example" })).status, 403);
    assert.equal((await call(app.port, "POST", "/api/downloads/nope/restart")).status, 404);
    const restarted = await restart();
    assert.equal(restarted.status, 200, JSON.stringify(restarted.json));
    assert.equal(restarted.json.linkExpired, false);
    const done = await finished(app.port, id);
    assert.equal(done.status, "completed", done.error);
    assert.equal(sha(await readFile(join(dir, "downloads", "payload.bin"))), sha(now), "the file as it is now");

    const again = await restart();
    assert.equal(again.status, 409);
    assert.equal(again.json.reason, "completed");
    await assert.rejects(app.manager.restart(id), { status: 409, reason: "completed" });
  } finally {
    await app.close();
    await server.close();
    await rm(dir, { recursive: true, force: true });
  }
});

test("the schedule is set through the settings, and a bad one is refused whole", async () => {
  const dir = await mkdtemp(join(tmpdir(), "dsm-api-"));
  const app = await startServer({ port: 0, dataDir: join(dir, "data"), downloadDir: join(dir, "downloads") });
  try {
    const before = (await call(app.port, "GET", "/api/settings")).json;
    assert.deepEqual(before.schedule, { start: null, stop: null, limits: [], lateStartMinutes: 60 });

    const set = await call(app.port, "PUT", "/api/settings", {
      body: { schedule: { start: "1:00", stop: "07:00", limits: [{ from: "00:00", to: "00:00", bytesPerSecond: 500_000 }] } },
    });
    assert.equal(set.status, 200);
    assert.deepEqual(
      { ...set.json.schedule, lastStart: undefined, lastStop: undefined },
      { start: "01:00", stop: "07:00", limits: [{ from: "00:00", to: "00:00", bytesPerSecond: 500_000 }], lateStartMinutes: 60, lastStart: undefined, lastStop: undefined },
    );

    for (const schedule of [{ start: "25:00" }, { start: "01:00", stop: "01:00" }, { limits: [{ from: "09:00" }] }, "01:00", []]) {
      const reply = await call(app.port, "PUT", "/api/settings", { body: { maxConcurrent: 9, schedule } });
      assert.equal(reply.status, 400, JSON.stringify(schedule));
      assert.ok(reply.json?.error);
    }
    const after = (await call(app.port, "GET", "/api/settings")).json;
    assert.equal(after.maxConcurrent, before.maxConcurrent, "a refused request changed another setting");
    assert.equal(after.schedule.start, "01:00");

    // The server's own timer carries the schedule out: the whole-day limit is in force within a moment.
    for (let i = 0; i < 100 && app.manager.speedLimit !== 500_000; i++) await wait(25);
    assert.equal(app.manager.speedLimit, 500_000);
    assert.equal(app.manager.limitScheduled, true);
  } finally {
    await app.close();
    await rm(dir, { recursive: true, force: true });
  }
});

test("API: a checksum with the download, a check when asked, and a value given later", async () => {
  const body = randomBytes(2 * 1024 * 1024);
  const files = http.createServer((req, res) => {
    res.writeHead(200, { "content-length": body.length });
    res.end(body);
  });
  await new Promise((resolve) => files.listen(0, "127.0.0.1", resolve));
  const fileUrl = `http://127.0.0.1:${files.address().port}/payload.bin`;
  const dir = await mkdtemp(join(tmpdir(), "dsm-api-"));
  const app = await startServer({ port: 0, dataDir: join(dir, "data"), downloadDir: join(dir, "downloads") });
  const entry = async (id, done) => {
    for (let i = 0; i < 200; i++) {
      const found = (await call(app.port, "GET", "/api/downloads")).json.find((d) => d.id === id);
      if (done(found)) return found;
      await wait(25);
    }
    throw new Error("timed out");
  };
  try {
    const bad = await call(app.port, "POST", "/api/downloads", { body: { url: fileUrl, checksum: "sha256:abc" } });
    assert.equal(bad.status, 400);
    assert.match(bad.json.error, /this has 3/);

    const waiting = await call(app.port, "POST", "/api/downloads", { body: { url: "http://127.0.0.1:9/a.zip", start: false } });
    assert.equal((await call(app.port, "POST", `/api/downloads/${waiting.json.id}/verify`)).status, 409, "only a finished download can be checked");

    const created = await call(app.port, "POST", "/api/downloads", { body: { url: fileUrl, checksum: `SHA256: ${sha(body)}` } });
    assert.equal(created.status, 201);
    assert.equal(created.json.checksum, `sha256:${sha(body)}`);
    const finished = await entry(created.json.id, (d) => d.status === "completed" || d.status === "error");
    assert.deepEqual([finished.status, finished.verify, finished.sha256, finished.checksumFrom], ["completed", "verified", sha(body), "you"]);

    const plain = await call(app.port, "POST", "/api/downloads", { body: { url: fileUrl, fileName: "second.bin" } });
    const second = await entry(plain.json.id, (d) => d.status === "completed" || d.status === "error");
    assert.deepEqual([second.verify, second.sha256], [null, sha(body)], "one connection: the SHA-256 is there without asking");

    const patched = await call(app.port, "PATCH", `/api/downloads/${plain.json.id}`, { body: { checksum: "0".repeat(64) } });
    assert.deepEqual([patched.status, patched.json.verify], [200, "mismatch"]);
    assert.equal((await call(app.port, "PATCH", `/api/downloads/${plain.json.id}`, { body: { checksum: "nonsense" } })).status, 400);
    const asked = await call(app.port, "POST", `/api/downloads/${plain.json.id}/verify`);
    assert.equal(asked.status, 202);
    const checked = await entry(plain.json.id, (d) => !d.verifying);
    assert.equal(checked.verify, "mismatch");
    const cleared = await call(app.port, "PATCH", `/api/downloads/${plain.json.id}`, { body: { checksum: "" } });
    assert.deepEqual([cleared.json.checksum, cleared.json.verify, cleared.json.sha256], [null, null, sha(body)]);
  } finally {
    await app.close();
    files.closeAllConnections();
    await new Promise((resolve) => files.close(resolve));
    await rm(dir, { recursive: true, force: true });
  }
});

// ---- A list that can't be read for a moment (1.9.2) ----

const SERVER = fileURLToPath(new URL("../src/server.js", import.meta.url));
const SAVED_LIST = JSON.stringify({
  version: 1,
  settings: { maxConcurrent: 7 },
  downloads: [{ id: "kept", url: "http://127.0.0.1:9/kept.bin", dir: ".", status: "paused", fileName: "kept.bin", size: 100, received: 50 }],
});

/** `fn(dataDir, file, start)` with a saved list; start() starts the server on it and closes it at the end. */
async function withList(text, fn) {
  const dir = await mkdtemp(join(tmpdir(), "dsm-api-"));
  const dataDir = join(dir, "data");
  const file = join(dataDir, "downloads.json");
  const apps = [];
  try {
    await mkdir(dataDir);
    await writeFile(file, text);
    await fn(dataDir, file, async () => {
      const app = await startServer({ port: 0, dataDir, downloadDir: join(dir, "downloads") });
      apps.push(app);
      return app;
    });
  } finally {
    for (const app of apps) await app.close();
    await rm(dir, { recursive: true, force: true });
  }
}

/** `node src/server.js` until it ends, or says that it runs (then it is stopped). */
async function runServer(dataDir) {
  const probe = http.createServer();
  await new Promise((resolve) => probe.listen(0, "127.0.0.1", resolve));
  const { port } = probe.address();
  await new Promise((resolve) => probe.close(resolve));
  return new Promise((resolve, reject) => {
    const env = { ...process.env, DSM_DATA_DIR: dataDir, DSM_DOWNLOAD_DIR: dataDir, DSM_PORT: String(port) };
    const child = spawn(process.execPath, [SERVER], { env, stdio: ["ignore", "pipe", "pipe"] });
    const timer = setTimeout(() => child.kill(), 60_000);
    let stdout = "";
    let stderr = "";
    child.stdout.on("data", (chunk) => {
      stdout += chunk;
      if (stdout.includes("is running")) child.kill();
    });
    child.stderr.on("data", (chunk) => (stderr += chunk));
    child.on("error", reject);
    child.on("close", (code) => {
      clearTimeout(timer);
      resolve({ code, stdout, stderr });
    });
  });
}

test("the server doesn't start over a list that can't be read, says why, and never writes over it", { skip: asRoot }, async () => {
  await withList(SAVED_LIST, async (dataDir, file, start) => {
    const manager = new DownloadManager({ dataDir, downloadDir: dataDir });
    await whileInUse(file, {}, async () => {
      await assert.rejects(manager.load(), (err) => err.code === "DSM_LIST_UNREADABLE" && err.message.includes(file) && /can't be read right now/.test(err.message));
      await assert.rejects(start(), { code: "DSM_LIST_UNREADABLE" });
      const run = await runServer(dataDir);
      assert.equal(run.code, 1, run.stdout);
      assert.equal(run.stdout, "");
      assert.match(run.stderr, /^Your download list can't be read right now\. [^\n]*downloads\.json[^\n]*\n$/, "one line, without a stack");
    });
    // The file is free again, but this manager has never seen what is in it.
    manager.updateSettings({ maxConcurrent: 2 });
    await manager.flush();
    await manager.shutdown();
    assert.equal(await readFile(file, "utf8"), SAVED_LIST);
    assert.deepEqual(await readdir(dataDir), ["downloads.json"]);

    const app = await start();
    assert.deepEqual([app.manager.list().map((d) => d.id), app.manager.settings.maxConcurrent], [["kept"], 7]);
  });
});

test("a list in use for a moment at the start is waited for", { skip: asRoot }, async () => {
  await withList(SAVED_LIST, async (dataDir, file, start) => {
    const app = await whileInUse(file, {}, async (release) => {
      const starting = start();
      starting.catch(() => {}); // judged below
      await Promise.race([starting, wait(400)]); // it goes on trying; one that takes the list for missing is done by now
      await release();
      return starting;
    });
    assert.deepEqual([app.manager.list().map((d) => d.id), app.manager.settings.maxConcurrent], [["kept"], 7]);
    await app.manager.flush();
    const saved = JSON.parse(await readFile(file, "utf8"));
    assert.deepEqual([saved.downloads.length, saved.settings.maxConcurrent], [1, 7]);
  });
});

test("a damaged list is kept under another name, never over an older one, and the list starts empty", async () => {
  for (const text of [SAVED_LIST.slice(0, 80), "", "null", "[]", '{"downloads":{}}', '{"downloads":[null]}']) {
    await withList(text, async (dataDir, file) => {
      const now = () => new Date(2026, 11, 22, 9, 5, 0);
      const taken = join(dataDir, "downloads-damaged-202612220905.json");
      await writeFile(taken, "an older one");
      const manager = new DownloadManager({ dataDir, downloadDir: dataDir, now });
      const warnings = [];
      manager.on("warning", (err) => warnings.push(err.message));
      await manager.load();
      assert.equal(manager.list().length, 0);
      const kept = join(dataDir, "downloads-damaged-202612220905-2.json");
      assert.equal(await readFile(kept, "utf8"), text);
      assert.equal(await readFile(taken, "utf8"), "an older one");
      assert.equal(warnings.length, 1);
      assert.ok(warnings[0].includes(kept) && /was damaged/.test(warnings[0]), warnings[0]);
      await manager.shutdown(); // from now on the list is saved again
      assert.deepEqual(JSON.parse(await readFile(file, "utf8")).downloads, []);
      assert.equal(await readFile(kept, "utf8"), text);
    });
  }
});

test("the last save waits for a list that is in use for a moment, and says when it stays in use", { skip: asRoot }, async () => {
  for (const stays of [false, true]) {
    await withList(SAVED_LIST, async (dataDir, file) => {
      const manager = new DownloadManager({ dataDir, downloadDir: dataDir });
      const warnings = [];
      manager.on("warning", (err) => warnings.push(err));
      await manager.load();
      await whileInUse(file, { reader: true }, async (release) => {
        manager.updateSettings({ maxConcurrent: 2 });
        const ending = manager.shutdown();
        if (!stays) {
          await Promise.race([ending, wait(400)]);
          await release();
        }
        await ending;
      });
      assert.equal(JSON.parse(await readFile(file, "utf8")).settings.maxConcurrent, stays ? 7 : 2);
      const last = warnings.filter((err) => err.code === "DSM_LIST_UNSAVED").map((err) => err.message);
      assert.equal(last.length, stays ? 1 : 0, warnings.join("\n"));
      if (stays) assert.ok(last[0].startsWith("Your download list could NOT be saved: ") && last[0].includes(file), last[0]);
    });
  }
});

test("a list that was only partly taken in is not written over", async () => {
  const { downloads: [record] } = JSON.parse(SAVED_LIST);
  const text = JSON.stringify({ version: 1, downloads: [record, { ...record, id: "odd", suggestedName: { toString: null } }, { ...record, id: "last" }] });
  await withList(text, async (dataDir, file) => {
    const manager = new DownloadManager({ dataDir, downloadDir: dataDir });
    await assert.rejects(manager.load());
    assert.equal(manager.list().length, 1, "the load ended in the middle");
    await manager.shutdown();
    assert.equal(await readFile(file, "utf8"), text);
  });
});
