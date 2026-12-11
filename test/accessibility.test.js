// Accessibility checks for the browser extension's pages, its video button and the local web page, in a
// headless Chromium-based browser (Edge or Chrome, whichever is installed). The extension pages are served
// over a local static server with a small chrome.* stand-in, so no extension has to be loaded and no native
// host is involved. Needs two packages, installed apart from the engine: npm ci --prefix test/a11y.
// Skips cleanly when they or a browser are missing, unless DSM_A11Y_REQUIRED is set (as in CI): then it fails.
import { test, after } from "node:test";
import assert from "node:assert/strict";
import http from "node:http";
import { createRequire } from "node:module";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, extname, join, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";
import { startServer } from "../src/server.js";

const ROOT = join(dirname(fileURLToPath(import.meta.url)), "..");
const EXTENSION = join(ROOT, "extension");
const require = createRequire(join(ROOT, "test", "a11y", "package.json"));
const REQUIRED = Boolean(process.env.DSM_A11Y_REQUIRED);
const WCAG = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"];

/** Without the packages or a browser: skip, or fail when the check must run. */
function missing(reason) {
  if (REQUIRED) throw new Error(`DSM_A11Y_REQUIRED is set, but ${reason}`);
  return { skip: reason };
}

async function setup() {
  let chromium, axeSource;
  try {
    ({ chromium } = require("playwright-core"));
    axeSource = await readFile(require.resolve("axe-core/axe.min.js"), "utf8");
  } catch {
    return missing("playwright-core and axe-core are not installed (npm ci --prefix test/a11y)");
  }
  const candidates = [
    process.env.DSM_A11Y_BROWSER && { executablePath: process.env.DSM_A11Y_BROWSER },
    { channel: "msedge" },
    { channel: "chrome" },
    { channel: "chromium" },
  ].filter(Boolean);
  for (const options of candidates) {
    try {
      return { browser: await chromium.launch({ headless: true, ...options }), axeSource };
    } catch {
      // not installed: try the next one
    }
  }
  return missing("no Chromium-based browser found (install Edge or Chrome, or set DSM_A11Y_BROWSER)");
}
const env = await setup();
after(() => env.browser?.close());

// ---- Helpers ---------------------------------------------------------------------------------

const MIME = { ".html": "text/html", ".js": "text/javascript", ".css": "text/css", ".png": "image/png" };
/** The extension's files, plus a fake video and a page with a <video> for the content script. */
function staticServer() {
  const server = http.createServer(async (req, res) => {
    const path = new URL(req.url, "http://127.0.0.1").pathname;
    if (path === "/clip.mp4") {
      res.writeHead(200, { "content-type": "video/mp4", "content-length": 4096 });
      return res.end(Buffer.alloc(4096));
    }
    if (path === "/video.html") {
      res.writeHead(200, { "content-type": "text/html" });
      return res.end(`<!doctype html><html lang="en"><title>Video</title><a href="#">Before</a>
        <video src="/clip.mp4" width="640" height="360" controls></video><button>After</button>`);
    }
    // Only files inside extension/: whatever the address says, nothing outside that folder is served.
    let file;
    try {
      file = resolve(ROOT, `.${decodeURIComponent(path)}`);
    } catch {
      return res.writeHead(400).end();
    }
    if (!file.startsWith(EXTENSION + sep)) return res.writeHead(404).end();
    try {
      const body = await readFile(file);
      res.writeHead(200, { "content-type": MIME[extname(file)] ?? "application/octet-stream" });
      res.end(body);
    } catch {
      res.writeHead(404).end();
    }
  });
  return new Promise((done) => server.listen(0, "127.0.0.1", () => done(server)));
}

/** Stands in for chrome.* in the extension pages (runs before their scripts). */
function chromeStub(state) {
  const SELF_CURRENT = { state: "current", target: null, running: "1.3.0" };
  const tab = { id: 7, url: "https://example.test/page" };
  const stub = {
    runtime: {
      id: "test",
      getManifest: () => ({ version: "1.3.0" }),
      openOptionsPage() {},
      reload() {},
      async sendMessage(message) {
        await new Promise((r) => setTimeout(r, 50)); // a request in flight, as with the real worker
        switch (message.type) {
          case "status":
            // `code` says this is a worker that checks its own version (without it the popup reloads the extension).
            return { ok: true, app: "native", settings: { enabled: true, videoButton: false, fileTypes: "zip", minSizeKb: 0, localPort: 9614 }, media: state.media ?? [], code: "1.3.0", self: state.self ?? SELF_CURRENT };
          case "update-status":
            return { ok: true, status: state.update ?? null, self: state.self ?? SELF_CURRENT };
          case "batch":
            return { ok: true, sent: message.items.length };
          case "media":
            return { ok: true, media: [] };
          default:
            return { ok: true };
        }
      },
    },
    tabs: { query: async () => [tab], get: async () => tab, create() {} },
    management: { getSelf: async () => ({ installType: "development" }) },
    storage: { local: { get: async (keys) => (keys && typeof keys === "object" && !Array.isArray(keys) ? { ...keys } : {}), set: async () => {}, remove: async () => {} }, onChanged: { addListener() {} } },
    scripting: { executeScript: async () => [{ frameId: 0, result: { title: "Fixture", url: tab.url, links: state.links ?? [] } }] },
  };
  Object.defineProperty(window, "chrome", { value: stub, configurable: true, writable: true });
}

async function newPage(state, { width = 1000, height = 800 } = {}) {
  const page = await env.browser.newPage({ viewport: { width, height } });
  await page.addInitScript(chromeStub, state);
  return page;
}
const settle = (page) => page.evaluate(() => new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(() => setTimeout(r, 100)))));
const focused = (page) => page.evaluate(() => (document.activeElement === document.body ? "<body>" : document.activeElement.outerHTML.slice(0, 90)));
async function violations(page) {
  if (!(await page.evaluate(() => Boolean(window.axe)))) await page.evaluate(env.axeSource);
  const result = await page.evaluate((tags) => window.axe.run(document, { runOnly: { type: "tag", values: tags } }), WCAG);
  return result.violations.flatMap((v) => v.nodes.map((n) => `${v.id} ${n.target.join(" ")} ${n.any[0]?.message ?? ""}`.trim()));
}
async function mode(page, colorScheme, forcedColors = "none") {
  // After goto (a navigation can drop emulation). Reduced motion: no transitions, so styles are read settled.
  await page.emulateMedia({ colorScheme, forcedColors, reducedMotion: "reduce" });
}

const MEDIA = [{ url: "https://example.test/clip.mp4", type: "video/mp4", size: 1048576 }];
const UPDATE = { state: "available", current: "1.3.0", latest: "1.5.0", installable: true, notesUrl: "https://example.test/notes" };
const FILE_LINKS = ["a.zip", "b.mp4", "c.mp3", "d.pdf", "e.exe"].map((n) => ({ url: `https://example.test/${n}`, text: n }));
// The extension was added from a folder the app doesn't update: the notice with text, a path and two buttons.
const ELSEWHERE = { state: "elsewhere", target: "1.5.0", running: "1.3.0", folder: "C:\\Users\\someone\\AppData\\Local\\Programs\\Download Speed Manager\\extension" };
const PAGE_LINKS = [{ url: "https://example.test/about", text: "About" }, { url: "https://example.test/help", text: "Help" }];

// ---- Extension pages ---------------------------------------------------------------------------

test("extension pages have no WCAG A/AA violations in light and dark", { skip: env.skip }, async () => {
  const files = await staticServer();
  const base = `http://127.0.0.1:${files.address().port}/extension/`;
  try {
    for (const [file, ready] of [["popup.html", "#media li"], ["links.html", "#rows tr"], ["options.html", "#fileTypes"]]) {
      for (const scheme of ["light", "dark"]) {
        const page = await newPage({ media: MEDIA, update: UPDATE, links: FILE_LINKS });
        await page.goto(base + file);
        await mode(page, scheme);
        await page.waitForSelector(ready);
        assert.deepEqual(await violations(page), [], `${file} (${scheme})`);
        await page.close();
      }
    }
  } finally {
    files.closeAllConnections();
    files.close();
  }
});

test("extension switches and the pressed filter stay visible in forced colours", { skip: env.skip }, async () => {
  const files = await staticServer();
  const base = `http://127.0.0.1:${files.address().port}/extension/`;
  try {
    for (const scheme of ["light", "dark"]) {
      const popup = await newPage({});
      await popup.goto(base + "popup.html");
      await mode(popup, scheme, "active");
      await popup.waitForFunction(() => document.getElementById("status").textContent !== "Checking…");
      const sw = await popup.evaluate(() => {
        const look = (el) => `${getComputedStyle(el).backgroundColor}|${getComputedStyle(el, "::after").backgroundColor}`;
        const on = document.getElementById("enabled"); // checked by the stub's settings
        const off = document.getElementById("videoButton"); // unchecked
        // What is really behind the knob: the first non-transparent background up the tree.
        const behind = (el) => { for (let n = el; n; n = n.parentElement) { const c = getComputedStyle(n).backgroundColor; if (!/^rgba\(.*, 0\)$|^transparent$/.test(c)) return c; } return "rgb(255, 255, 255)"; };
        return { on: look(on), off: look(off), knobVisible: getComputedStyle(off, "::after").backgroundColor !== behind(off) };
      });
      assert.ok(sw.knobVisible, `switch knob disappears in forced colours (${scheme}): ${sw.off}`);
      assert.notEqual(sw.on, sw.off, `on and off switches look the same in forced colours (${scheme})`);
      await popup.close();

      const links = await newPage({ links: FILE_LINKS });
      await links.goto(base + "links.html");
      await mode(links, scheme, "active");
      await links.waitForSelector("#filters button");
      const [pressed, other] = await links.$$eval("#filters button", (bs) => bs.slice(0, 2).map((b) => getComputedStyle(b).backgroundColor));
      assert.notEqual(pressed, other, `the pressed filter looks like the others in forced colours (${scheme})`);
      await links.close();
    }
  } finally {
    files.closeAllConnections();
    files.close();
  }
});

test("extension keeps keyboard focus when a button sends something or a list is rebuilt", { skip: env.skip }, async () => {
  const files = await staticServer();
  const base = `http://127.0.0.1:${files.address().port}/extension/`;
  try {
    const popup = await newPage({ media: MEDIA });
    await popup.goto(base + "popup.html");
    await popup.focus("#media button");
    await popup.keyboard.press("Enter");
    await popup.waitForFunction(() => document.querySelector("#media button").textContent === "Sent");
    await settle(popup);
    assert.notEqual(await focused(popup), "<body>", "popup: media Download");
    // The result is said through the status region, as the focus stays on the button.
    assert.match(await popup.textContent("#announce"), /sent to Download Speed Manager/, "popup: result announced");
    await popup.close();

    const links = await newPage({ links: FILE_LINKS });
    await links.goto(base + "links.html");
    await links.waitForSelector("#rows tr");
    await links.focus("#filters button:nth-child(2)");
    await links.keyboard.press("Enter");
    await settle(links);
    assert.match(await focused(links), /aria-pressed="true"/, "link picker: filter chip");
    await links.click("#filters button:first-child");
    await links.focus("#download");
    await links.keyboard.press("Enter");
    await links.waitForFunction(() => /^Sent/.test(document.getElementById("result").textContent));
    await settle(links);
    assert.notEqual(await focused(links), "<body>", "link picker: Download");
    await links.close();

    const pages = await newPage({ links: PAGE_LINKS });
    await pages.goto(base + "links.html");
    await pages.waitForSelector("#show-all:not([hidden])");
    await pages.focus("#show-all");
    await pages.keyboard.press("Enter");
    await settle(pages);
    assert.notEqual(await focused(pages), "<body>", "link picker: Show all links");
    await pages.close();
  } finally {
    files.closeAllConnections();
    files.close();
  }
});

test("the extension's notice about its own version is accessible and reachable from the keyboard", { skip: env.skip }, async () => {
  const files = await staticServer();
  const base = `http://127.0.0.1:${files.address().port}/extension/`;
  try {
    for (const [scheme, forced] of [["light", "none"], ["dark", "none"], ["light", "active"], ["dark", "active"]]) {
      const popup = await newPage({ media: MEDIA, self: ELSEWHERE });
      await popup.goto(base + "popup.html");
      await mode(popup, scheme, forced);
      await popup.waitForSelector("#self:not([hidden]) #self-copy:not([hidden])");
      const what = `${scheme}, forced colours ${forced}`;
      assert.deepEqual(await violations(popup), [], `popup with the notice (${what})`);
      assert.match(await popup.textContent("#self-text"), /folder the app doesn't update/, what);
      assert.match(await popup.textContent("#self-folder"), /Download Speed Manager\\extension$/, what);
      assert.match(await popup.textContent("#announce"), /version 1\.3\.0 and the app has version 1\.5\.0/, `the notice is announced (${what})`);
      // Its border stays visible: the box is told apart from the page also when colours are forced.
      const border = await popup.$eval("#self", (el) => getComputedStyle(el).borderTopStyle !== "none" && getComputedStyle(el).borderTopWidth !== "0px");
      assert.ok(border, `the notice has a border (${what})`);
      // Tab reaches both buttons, in order.
      const reached = [];
      await popup.focus("#status").catch(() => {});
      await popup.evaluate(() => document.activeElement?.blur());
      for (let i = 0; i < 12 && reached.length < 2; i++) {
        await popup.keyboard.press("Tab");
        const id = await popup.evaluate(() => document.activeElement?.id);
        if (id === "self-copy" || id === "self-open") reached.push(id);
      }
      assert.deepEqual(reached, ["self-copy", "self-open"], `Tab reaches the notice's buttons (${what})`);
      await popup.close();
    }
  } finally {
    files.closeAllConnections();
    files.close();
  }
});

test("the video button can be reached from the keyboard and does not vanish while focused", { skip: env.skip }, async () => {
  const files = await staticServer();
  const origin = `http://127.0.0.1:${files.address().port}`;
  try {
    const page = await newPage({});
    await page.goto(`${origin}/video.html`);
    await page.addScriptTag({ url: "/extension/shared.js" });
    await page.addScriptTag({ url: "/extension/content.js" });
    await page.focus("video");
    await page.waitForTimeout(300);
    await page.keyboard.press("Tab");
    assert.equal(await page.evaluate(() => document.activeElement.localName), "dsm-video-download", "Tab from the focused video");
    await page.mouse.move(5, 790);
    await page.mouse.move(8, 795);
    await page.waitForTimeout(1800);
    await settle(page);
    assert.equal(await page.evaluate(() => document.activeElement.localName), "dsm-video-download", "button hid itself while focused");
    await page.close();
  } finally {
    files.closeAllConnections();
    files.close();
  }
});

// ---- Web page ----------------------------------------------------------------------------------

/** Files for the engine to download: slow (stays "downloading"), fast, and missing (404). */
function fileServer() {
  const server = http.createServer((req, res) => {
    const path = new URL(req.url, "http://127.0.0.1").pathname;
    if (path.startsWith("/missing/")) return res.writeHead(404).end();
    const size = path.startsWith("/slow/") ? 64 * 1024 * 1024 : 4096;
    const m = /bytes=(\d+)-(\d*)/.exec(req.headers.range ?? "");
    const start = m ? Number(m[1]) : 0;
    const end = m?.[2] ? Math.min(Number(m[2]), size - 1) : size - 1;
    res.writeHead(m ? 206 : 200, { "accept-ranges": "bytes", "content-length": end - start + 1, ...(m ? { "content-range": `bytes ${start}-${end}/${size}` } : {}) });
    if (!path.startsWith("/slow/")) return res.end(Buffer.alloc(end - start + 1));
    const timer = setInterval(() => res.write(Buffer.alloc(1024)), 100); // ~10 KB/s per connection
    res.on("close", () => clearInterval(timer));
  });
  return new Promise((done) => server.listen(0, "127.0.0.1", () => done(server)));
}

test("web page: no violations live or offline, named row buttons, focus kept, reflows at 320 px", { skip: env.skip }, async () => {
  const dir = await mkdtemp(join(tmpdir(), "dsm-a11y-"));
  const files = await fileServer();
  const app = await startServer({ port: 0, dataDir: join(dir, "data"), downloadDir: join(dir, "downloads") });
  const src = `http://127.0.0.1:${files.address().port}`;
  try {
    app.manager.add({ url: `${src}/fast/invoice.pdf.exe` });
    app.manager.add({ url: `${src}/missing/broken.zip` });
    app.manager.add({ url: `${src}/slow/big.iso` });
    const page = await env.browser.newPage({ viewport: { width: 1280, height: 900 } });
    await page.goto(app.url);
    await page.waitForFunction(() => {
      const statuses = [...document.querySelectorAll("#downloads .status")].map((s) => s.textContent);
      return ["completed", "error", "downloading"].every((s) => statuses.includes(s));
    });
    for (const scheme of ["light", "dark"]) {
      await mode(page, scheme);
      assert.deepEqual(await violations(page), [], `web page (${scheme})`);
    }
    await mode(page, "light");
    assert.equal(await page.getByRole("button", { name: "Pause big.iso" }).count(), 1, "row buttons name their file");

    const pause = page.locator("#downloads li", { hasText: "big.iso" }).locator('[data-action="pause"]');
    await pause.focus();
    await page.waitForTimeout(1500); // three live updates
    assert.equal(await pause.evaluate((b) => b === document.activeElement), true, "focus kept across live updates");

    await page.setViewportSize({ width: 320, height: 900 });
    await settle(page);
    const reflow = await page.evaluate(() => ({
      scroll: document.scrollingElement.scrollWidth,
      squeezed: [...document.querySelectorAll("#downloads .name")].filter((n) => n.getBoundingClientRect().width < 1).map((n) => n.textContent),
    }));
    assert.ok(reflow.scroll <= 320, `horizontal scrolling at 320 px (${reflow.scroll} px wide)`);
    assert.deepEqual(reflow.squeezed, [], "file names squeezed to nothing at 320 px");
    await page.close();

    // Offline: one snapshot, then the event stream ends, as when the app stops.
    const offline = await env.browser.newPage({ viewport: { width: 1280, height: 900 } });
    const snapshot = JSON.stringify({ downloads: app.manager.list(), settings: app.manager.settings });
    await offline.route("**/api/events", (r) => r.fulfill({ status: 200, contentType: "text/event-stream", body: `retry: 600000\ndata: ${snapshot}\n\n` }));
    await offline.goto(app.url);
    await offline.waitForFunction(() => document.body.dataset.connection === "offline");
    assert.deepEqual(await violations(offline), [], "web page while the app is unreachable");
    await offline.close();
  } finally {
    await app.close();
    files.closeAllConnections();
    files.close();
    await rm(dir, { recursive: true, force: true });
  }
});

test("web page: a row's new-address form is accessible, keeps the focus and survives live updates", { skip: env.skip }, async () => {
  const dir = await mkdtemp(join(tmpdir(), "dsm-a11y-"));
  const files = await fileServer();
  const app = await startServer({ port: 0, dataDir: join(dir, "data"), downloadDir: join(dir, "downloads") });
  const src = `http://127.0.0.1:${files.address().port}`;
  try {
    app.manager.add({ url: `${src}/missing/broken.zip` }); // 404: the link no longer works
    app.manager.add({ url: `${src}/slow/big.iso` }); // keeps the live list changing
    const page = await env.browser.newPage({ viewport: { width: 1280, height: 900 } });
    await page.goto(app.url);
    const row = page.locator("#downloads li", { hasText: "broken.zip" });
    await row.locator(".status", { hasText: "error" }).waitFor();
    assert.match(await row.locator(".row-error").textContent(), /HTTP 404 .*The link may have expired\. Give the download a new address/);
    assert.equal(await page.getByRole("button", { name: "Restart broken.zip" }).count(), 1, "Restart for a link that stopped working");
    const opener = page.getByRole("button", { name: "New address… broken.zip" });

    await opener.focus();
    await page.keyboard.press("Enter");
    const field = page.getByRole("textbox", { name: "New address broken.zip" });
    assert.equal(await field.evaluate((el) => el === document.activeElement), true, "the focus moves into the field");
    await page.keyboard.type(`${src}/half-typed`);
    await page.waitForTimeout(1500); // three live updates
    assert.equal(await field.inputValue(), `${src}/half-typed`, "the live list wiped the typed address");
    assert.equal(await field.evaluate((el) => el === document.activeElement), true, "focus kept across live updates");
    for (const scheme of ["light", "dark"]) {
      await mode(page, scheme);
      assert.deepEqual(await violations(page), [], `web page with the form open (${scheme})`);
    }
    await mode(page, "light");

    // A link that can't be used: said in the row's error line, which describes the field.
    await field.fill("ftp://example.com/broken.zip");
    await page.keyboard.press("Enter");
    await page.waitForFunction(() => document.querySelector(".address-form input[aria-invalid='true']"));
    const described = await field.evaluate((el) => document.getElementById(el.getAttribute("aria-describedby"))?.textContent);
    assert.match(described ?? "", /^Only http and https links are supported\./);
    assert.match(await page.textContent("#announcer"), /broken\.zip: Only http and https/);
    assert.deepEqual(await violations(page), [], "web page with a refused address");

    // An address the app refuses keeps the form open, with the reason.
    await field.fill(`${src}/missing/other.zip`);
    await page.keyboard.press("Enter");
    await page.waitForFunction(() => /answers HTTP 404/.test(document.getElementById("announcer").textContent));
    assert.equal(await field.isVisible(), true, "the form stays open after a refusal");
    assert.equal(await field.getAttribute("aria-invalid"), "true");

    // Esc closes it, with the focus back on the button that opened it.
    await field.focus();
    await page.keyboard.press("Escape");
    assert.equal(await field.isVisible(), false);
    assert.equal(await opener.evaluate((el) => el === document.activeElement), true, "Esc puts the focus back on New address…");

    await page.setViewportSize({ width: 320, height: 900 });
    await opener.click();
    await settle(page);
    const scroll = await page.evaluate(() => document.scrollingElement.scrollWidth);
    assert.ok(scroll <= 320, `horizontal scrolling at 320 px with the form open (${scroll} px wide)`);
    await page.setViewportSize({ width: 1280, height: 900 });

    // A link that works: the form closes, the focus stays in the row, and the result is said.
    await field.fill(`${src}/fast/broken.zip`);
    await page.keyboard.press("Enter");
    await page.waitForFunction(() => /broken\.zip: Nothing was on disk to compare/.test(document.getElementById("announcer").textContent));
    assert.equal(await field.isVisible(), false);
    assert.notEqual(await focused(page), "<body>", "the focus fell to the page");
    await row.locator(".status", { hasText: "completed" }).waitFor();
    await page.close();
  } finally {
    await app.close();
    files.closeAllConnections();
    files.close();
    await rm(dir, { recursive: true, force: true });
  }
});
