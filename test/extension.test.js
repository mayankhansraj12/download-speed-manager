import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import vm from "node:vm";
import { formatBytes } from "../public/format.js";
import { formatBytes as cliFormatBytes } from "../src/cli.js";

await import("../extension/shared.js"); // a classic script: it puts DSM on globalThis
const { DSM } = globalThis;

const MiB = 1024 * 1024;
const TiB = 1024 * 1024 * MiB;
const SIZES = [
  [0, "0 B"],
  [1023, "1023 B"],
  [1024, "1.00 KB"],
  [1536, "1.50 KB"],
  [10239, "10.0 KB"],
  [Math.floor(6 * MiB), "6.00 MB"],
  [Math.floor(6.03 * MiB), "6.03 MB"],
  [Math.floor(6.1 * MiB), "6.10 MB"],
  [Math.floor(99.94 * MiB), "99.9 MB"],
  [Math.floor(99.96 * MiB), "100 MB"],
  [Math.floor(1023.4 * MiB), "1023 MB"],
  [Math.floor(1023.6 * MiB), "1.00 GB"],
  [5000 * TiB, "5000 TB"],
];

test("sizes keep a steady width in the page, the CLI and the extension", () => {
  for (const [name, format] of [["page", formatBytes], ["CLI", cliFormatBytes]]) {
    assert.equal(format(null), "?", name);
    for (const [bytes, text] of SIZES) assert.equal(format(bytes), text, `${name}: ${bytes}`);
    const widths = new Set();
    for (let b = Math.floor(5.9 * MiB); b <= 6.2 * MiB; b += 1024) widths.add(format(b).length);
    assert.equal(widths.size, 1, `${name}: widths ${[...widths]}`);
  }
  for (const [bytes, text] of SIZES.filter(([bytes]) => bytes > 0)) assert.equal(DSM.formatBytes(bytes), text, `extension: ${bytes}`);
  assert.equal(DSM.formatBytes(0), "", "the extension shows nothing for an unknown size");
});

test("the extension names its browser without guessing", () => {
  const chromium = (...brands) => ({ userAgentData: { brands: brands.map((brand) => ({ brand, version: "131" })) }, userAgent: "Mozilla/5.0 Chrome/131" });
  assert.equal(DSM.browserName(chromium("Not A(Brand", "Brave", "Chromium")), "Brave");
  assert.equal(DSM.browserName(chromium("Microsoft Edge", "Chromium", "Not A(Brand")), "Edge");
  assert.equal(DSM.browserName(chromium("Google Chrome", "Chromium", "Not A(Brand")), "Chrome");
  assert.equal(DSM.browserName(chromium("Chromium", "Not A(Brand")), "Other");
  assert.equal(DSM.browserName({ userAgent: "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:133.0) Gecko/20100101 Firefox/133.0" }), "Firefox");
  assert.equal(DSM.browserName({ userAgent: "Mozilla/5.0 Safari/605.1.15" }), "Other");
});

test("versions are compared by number", () => {
  const cmp = DSM.compareVersions;
  assert.equal(cmp("1.4.0", "1.4.0"), 0);
  assert.equal(cmp("1.4", "1.4.0"), 0, "missing parts are zero");
  assert.equal(cmp("1.4.0.0", "1.4"), 0);
  assert.equal(cmp("1.10.0", "1.9.0"), 1, "not by text: 10 is more than 9");
  assert.equal(cmp("1.2.1", "1.4.0"), -1);
  assert.equal(cmp("2.0.0", "1.99.99"), 1);
  assert.equal(cmp("1.4.0.1", "1.4.0"), 1);
  for (const bad of ["", "1.4.0-beta", "v1.4.0", "1.4.x", "1..4", "1.2.3.4.5", " 1.4.0", null, undefined, 14]) {
    assert.equal(cmp(bad, "1.4.0"), null, `not a version: ${bad}`);
    assert.equal(cmp("1.4.0", bad), null, `not a version: ${bad}`);
  }
  assert.deepEqual(DSM.parseVersion("1.4"), [1, 4, 0, 0]);
});

test("the extension knows when the browser runs other files than its folder holds", () => {
  const now = 1_000_000_000;
  const decide = (facts) => DSM.selfUpdate({ now, ...facts });
  const same = { running: "1.4.0", code: "1.4.0", disk: { manifest: "1.4.0", code: "1.4.0" } };
  const state = (facts) => decide(facts).state;

  // Nothing to do.
  assert.deepEqual(decide(same), { state: "current", target: null });
  assert.equal(state({ ...same, app: "1.4.0", bundled: "1.4.0" }), "current");
  assert.equal(state({ ...same, app: "1.0.0" }), "current", "a development build of the app is 1.0.0: an older app is no reason");
  assert.equal(state({ ...same, disk: null }), "current", "an unreadable folder alone is no reason");
  assert.equal(state({ ...same, disk: { manifest: "1.4", code: "1.4.0.0" } }), "current", "1.4 is 1.4.0");

  // The reported bug: the app replaced the files while the browser was running.
  assert.deepEqual(decide({ running: "1.2.1", code: "1.2.1", disk: { manifest: "1.4.0", code: "1.4.0" }, app: "1.4.0" }), { state: "reload", target: "1.4.0" });
  // Files from before 1.5.1 have no VERSION in shared.js: the manifest decides.
  assert.equal(state({ running: "1.5.1", code: "1.5.1", disk: { manifest: "1.4.0", code: null } }), "reload", "an older folder is loaded too: the browser would load it at its next start");
  // The app was updated while the browser was closed: new manifest, old worker (seen in Chrome and Edge 158).
  assert.deepEqual(decide({ running: "1.6.0", code: "1.5.1", disk: { manifest: "1.6.0", code: "1.6.0" } }), { state: "reload", target: "1.6.0" });
  assert.equal(state({ running: "1.6.0", code: "1.5.1", disk: null }), "reload", "the old worker is reason enough");

  // Half-written folders are never loaded.
  assert.equal(state({ running: "1.5.1", code: "1.5.1", disk: { manifest: "1.6.0", code: "1.5.1" } }), "copying");
  assert.equal(state({ running: "1.6.0", code: "1.5.1", disk: { manifest: "1.6.0", code: "1.5.1" } }), "copying", "a build whose two numbers disagree never reloads in a loop");
  assert.equal(state({ running: "1.5.1", code: "1.5.1", disk: { manifest: "not a version", code: "1.6.0" } }), "current");
  assert.equal(state({ running: "1.5.1", code: "1.5.1", disk: { manifest: undefined, code: undefined } }), "current");

  // A reload that doesn't help is not repeated for ever.
  const stale = { running: "1.2.1", code: "1.2.1", disk: { manifest: "1.4.0", code: "1.4.0" } };
  assert.equal(state({ ...stale, tries: { target: "1.4.0", count: 1, lastAt: now - 10_000 } }), "waiting", "not twice within a minute");
  assert.equal(state({ ...stale, tries: { target: "1.4.0", count: 1, lastAt: now - 61_000 } }), "reload");
  assert.equal(state({ ...stale, tries: { target: "1.4.0", count: 2, lastAt: now - 61_000 } }), "reload");
  assert.equal(state({ ...stale, tries: { target: "1.4.0", count: 3, lastAt: now - 3_600_000 } }), "stuck", "three tries, then it says so");
  assert.equal(state({ ...stale, tries: { target: "1.3.0", count: 3, lastAt: now - 1000 } }), "reload", "tries for another version don't count");

  // Loaded from a folder the app doesn't update (a source checkout, an old portable copy).
  assert.deepEqual(decide({ ...same, bundled: "1.6.0", app: "1.6.0" }), { state: "elsewhere", target: "1.6.0" });
  assert.equal(state({ ...same, app: "1.6.0" }), "elsewhere", "an app from before 1.5.1 only says its own version");
  assert.equal(decide({ ...same, bundled: "1.6.0", app: "1.0.0" }).target, "1.6.0", "the folder's version counts, not the app's");
  assert.equal(state({ ...same, bundled: "1.3.0", app: "1.3.0" }), "current", "an extension newer than the app is left alone");
  assert.equal(state({ ...same, disk: null, bundled: "1.6.0" }), "elsewhere", "also when its own folder is gone");
  assert.equal(state({ running: "1.2.1", code: "1.2.1", disk: { manifest: "1.4.0", code: "1.4.0" }, bundled: "1.6.0" }), "reload", "first load what its own folder holds");

  // A copy from a browser's store never reloads itself.
  assert.deepEqual(decide({ ...same, unpacked: false }), { state: "current", target: null });
  assert.deepEqual(decide({ ...same, unpacked: false, bundled: "1.6.0" }), { state: "store", target: "1.6.0" });
  assert.equal(state({ running: "1.6.0", code: "1.5.1", disk: { manifest: "1.7.0", code: "1.7.0" }, unpacked: false }), "current");
});

/**
 * The background worker in a sandbox, with a stand-in for chrome.* whose native host is always there. Returns what the
 * worker sent to the host (as JSON, which is how native messages travel), its event listeners, and its globals.
 */
function backgroundWorker() {
  const sent = [];
  const listeners = {};
  const event = (name) => ({ addListener: (listener) => (listeners[name] = listener) });
  const storage = { get: async () => ({}), set: async () => {}, remove: async () => {} };
  const chrome = {
    runtime: {
      id: "test",
      getManifest: () => ({ version: DSM.VERSION }),
      getURL: (path) => `chrome-extension://test/${path}`,
      async sendNativeMessage(host, message) {
        sent.push(JSON.parse(JSON.stringify(message)));
        return message.type === "ping" ? { ok: true, version: DSM.VERSION } : { ok: true };
      },
      onInstalled: event("installed"),
      onStartup: event("startup"),
      onMessage: event("message"),
    },
    storage: { local: storage, session: storage, onChanged: event("storage") },
    cookies: { getAll: async () => [] },
    downloads: { cancel: async () => {}, erase: async () => {}, download() {}, onDeterminingFilename: event("filename") },
    webRequest: { onHeadersReceived: event("headers") },
    tabs: { create() {}, onUpdated: event("tabUpdated"), onRemoved: event("tabRemoved") },
    alarms: { get() {}, create() {}, clear() {}, onAlarm: event("alarm") },
    contextMenus: { create() {}, removeAll() {}, onClicked: event("menu") },
  };
  const sandbox = vm.createContext({
    chrome, console, URL, URLSearchParams, AbortSignal,
    navigator: { userAgent: "Mozilla/5.0 Test" },
    fetch: async () => {
      throw new Error("no network in this test");
    },
    setTimeout: () => 0, // the worker's own timers (version checks) never run here
    setInterval: () => 0,
    clearTimeout() {},
  });
  for (const file of ["shared.js", "background.js"]) {
    vm.runInContext(readFileSync(new URL(`../extension/${file}`, import.meta.url), "utf8"), sandbox, { filename: file });
  }
  return { sent, listeners, sandbox };
}

test("the extension sends a size only when the browser knows it", async () => {
  assert.equal(DSM.knownSize(5_046_586_573), 5_046_586_573);
  for (const unknown of [-1, 0, 1.5, Number.NaN, Infinity, 2 ** 53, "5046586573", null, undefined]) {
    assert.equal(DSM.knownSize(unknown), undefined, String(unknown));
  }

  const item = { id: 1, url: "https://example.com/get/42", finalUrl: "https://cdn.example.com/f/movie.mkv?sig=NEW", referrer: "https://example.com/watch/42", filename: "C:\\Users\\someone\\Downloads\\movie.mkv" };
  for (const [totalBytes, size] of [[5_046_586_573, 5_046_586_573], [-1, undefined], [0, undefined]]) {
    const worker = backgroundWorker();
    await worker.sandbox.handleDownload({ ...item, totalBytes });
    const downloads = worker.sent.filter((m) => m.type === "download");
    assert.equal(downloads.length, 1, `totalBytes ${totalBytes}: one download sent`);
    const [message] = downloads;
    assert.equal(message.url, item.finalUrl);
    assert.equal(message.fileName, "movie.mkv");
    assert.equal(message.size, size, `totalBytes ${totalBytes}`);
    assert.equal("size" in message, size !== undefined, `totalBytes ${totalBytes}: an unknown size is left out`);
  }

  // Many links at once carry no sizes: they are added without a dialog and never matched.
  const worker = backgroundWorker();
  const reply = await new Promise((resolve) => {
    const items = [{ url: "https://example.com/a.zip", fileName: "a.zip", size: 1000 }];
    worker.listeners.message({ type: "batch", items, referrer: "https://example.com/" }, { url: "chrome-extension://test/links.html" }, resolve);
  });
  assert.equal(reply.ok, true, reply.error);
  const batch = worker.sent.find((m) => m.type === "batch");
  assert.deepEqual(batch.items.map((i) => Object.keys(i).sort()), [["cookies", "fileName", "url"]]);
});
