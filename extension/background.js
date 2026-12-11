// Download Speed Manager extension: background worker.
// Works like IDM's browser integration: downloads, links and videos are handed to a native-messaging
// host that relays them to the running Windows app. The cross-platform Node.js app's local API is a
// fallback. If neither answers, or a hand-off fails, the browser simply keeps its download.
if (typeof importScripts === "function") importScripts("shared.js"); // Chrome/Edge service worker

const HOST = "com.downloadspeedmanager.host";
const browserFallback = new Set(); // URLs deliberately given back to the browser
let bypassUntil = 0; // Alt+click: let the browser handle downloads until this time
let appCache = { at: 0, value: null };

// ---- Talking to the app -----------------------------------------------------------------

async function nativeSend(message) {
  try {
    return (await chrome.runtime.sendNativeMessage(HOST, message)) ?? null;
  } catch {
    return null; // host not registered, or the app could not start
  }
}

async function localFetch(path, init = {}) {
  const { localPort } = await DSM.settings();
  const { timeout = 2000, ...rest } = init;
  return fetch(`http://127.0.0.1:${localPort}${path}`, { ...rest, signal: AbortSignal.timeout(timeout) });
}

/** The ping also tells the app which browser this is and whether catching is on, for its Options → Browser. */
async function pingMessage() {
  return {
    type: "ping",
    browser: DSM.browserName(),
    enabled: (await DSM.settings()).enabled,
    extension: chrome.runtime.getManifest().version,
    code: DSM.VERSION, // the worker's own files: an old worker under a new manifest sends none, or an older one
    self: (await chrome.storage.session.get("self")).self?.state,
  };
}

/** "native" (Windows app), "local" (Node.js app) or null. Cached briefly so a burst of downloads pings once. */
async function availableApp(fresh = false) {
  if (!fresh && Date.now() - appCache.at < 5000) return appCache.value;
  let value = null;
  const reply = await nativeSend(await pingMessage());
  if (reply?.ok) {
    value = "native";
    await noteApp(reply);
  } else {
    await chrome.storage.session.remove("appInfo"); // no app: nothing to compare this extension with
    try {
      if ((await localFetch("/api/ping", { timeout: 800 })).ok) value = "local";
    } catch {
      // not running
    }
  }
  appCache = { at: Date.now(), value };
  return value;
}

async function cookieHeader(url) {
  try {
    const cookies = await chrome.cookies.getAll({ url });
    return cookies.map((c) => `${c.name}=${c.value}`).join("; ");
  } catch {
    return "";
  }
}

/**
 * One download. The Windows app shows its "New download" dialog unless `silent`. `size`, when the browser knows it,
 * lets the app recognise a download that is waiting for a new address.
 */
async function sendDownload({ url, referrer, fileName, size, silent = false }) {
  const target = await availableApp();
  if (!target) throw new Error("Download Speed Manager isn't running or isn't installed.");
  const payload = { url, referrer, fileName, size, cookies: await cookieHeader(url), userAgent: navigator.userAgent };
  if (target === "native") {
    const reply = await nativeSend({ type: "download", silent, ...payload });
    if (!reply?.ok) throw new Error(reply?.error ?? "The app did not accept the download.");
    return;
  }
  const res = await localFetch("/api/downloads", {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify(payload),
    timeout: 5000,
  });
  if (!res.ok) throw new Error(`The app refused the download (HTTP ${res.status}).`);
}

/** Many links at once (link picker): queued in the app without a dialog for each. */
async function sendBatch(items, referrer, later = false) {
  const target = await availableApp();
  if (!target) throw new Error("Download Speed Manager isn't running or isn't installed.");
  const withCookies = await Promise.all(
    items.map(async (i) => ({ url: i.url, fileName: i.fileName, cookies: await cookieHeader(i.url) })),
  );
  if (target === "native") {
    const reply = await nativeSend({ type: "batch", referrer, later, userAgent: navigator.userAgent, items: withCookies });
    if (!reply?.ok) throw new Error(reply?.error ?? "The app did not accept the links.");
    return reply.sent ?? items.length;
  }
  let sent = 0;
  for (const item of withCookies) {
    const res = await localFetch("/api/downloads", {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify({ ...item, referrer, userAgent: navigator.userAgent, start: !later }),
    }).catch(() => null);
    if (res?.ok) sent++;
  }
  if (!sent) throw new Error("The app did not accept the links.");
  return sent;
}

// ---- Catching downloads the browser starts ----------------------------------------------

/**
 * Take a download when its type is in the list, or when it has no recognisable type (most
 * file-host links). Leave known types the user didn't list, and files below the minimum size.
 */
function shouldCatch(item, settings) {
  if (!settings.enabled || Date.now() < bypassUntil) return false;
  const name = DSM.baseName(item.filename) || DSM.nameFromUrl(item.finalUrl || item.url);
  const ext = DSM.extensionOf(name);
  if (ext && !DSM.fileTypes(settings.fileTypes).has(ext)) return false;
  if (settings.minSizeKb > 0 && item.totalBytes > 0 && item.totalBytes < settings.minSizeKb * 1024) return false;
  return true;
}

function handleDownload(item) {
  const url = item.finalUrl || item.url;
  if (!DSM.isHttp(url) || item.byExtensionId === chrome.runtime.id) return;
  if (browserFallback.delete(url)) return;
  // Counted from the first line: the browser's download is cancelled before the app has the link.
  return handOff(async () => {
    if (!shouldCatch(item, await DSM.settings())) return;
    if (!(await availableApp())) return; // no app: the browser keeps it
    try {
      await hideDownloadBubble();
      await chrome.downloads.cancel(item.id);
      await chrome.downloads.erase({ id: item.id });
      await sendDownload({
        url,
        referrer: item.referrer,
        fileName: DSM.baseName(item.filename) || undefined,
        size: DSM.knownSize(item.totalBytes),
      });
    } catch (err) {
      console.warn("Hand-off to Download Speed Manager failed; downloading in the browser.", err);
      giveBackToBrowser(url);
    }
  });
}

function giveBackToBrowser(url) {
  browserFallback.add(url);
  chrome.downloads.download({ url });
}

/** Briefly hide the browser's download bubble so a handed-off download doesn't flash in it. */
async function hideDownloadBubble() {
  if (!chrome.downloads.setUiOptions) return; // Chrome/Edge 115+ only
  try {
    await chrome.downloads.setUiOptions({ enabled: false });
    setTimeout(() => chrome.downloads.setUiOptions({ enabled: true }).catch(() => {}), 1500);
  } catch {
    // permission missing or unsupported
  }
}

if (chrome.downloads.onDeterminingFilename) {
  // Chrome/Edge: decide once the server has named the file (better type information).
  chrome.downloads.onDeterminingFilename.addListener((item, suggest) => {
    suggest(); // keep the browser's own name; we only decide who downloads it
    handleDownload(item);
  });
} else {
  chrome.downloads.onCreated.addListener(handleDownload); // Firefox
}

// ---- Video and audio files on pages ---------------------------------------------------------

const header = (headers, name) => headers?.find((h) => h.name.toLowerCase() === name)?.value;

function sizeFrom(headers, statusCode) {
  const total = /\/(\d+)\s*$/.exec(header(headers, "content-range") ?? "");
  if (total) return Number(total[1]);
  const length = header(headers, "content-length");
  return statusCode === 200 && length ? Number(length) : null;
}

// Streaming pieces (HLS/DASH segments and playlists) aren't one downloadable file.
const STREAM_PIECE = /\.(m3u8|mpd|ts|m4s)(\?|$)|[?&](range|bytestart|byteend)=/i;

chrome.webRequest.onHeadersReceived.addListener(
  (details) => {
    if (details.tabId < 0 || details.method !== "GET" || details.statusCode >= 400) return;
    const type = (header(details.responseHeaders, "content-type") ?? "").toLowerCase();
    if (!/^(video|audio)\//.test(type) || /mpegurl|dash/.test(type) || STREAM_PIECE.test(details.url)) return;
    const size = sizeFrom(details.responseHeaders, details.statusCode);
    if (size !== null && size < 512 * 1024) return; // ignore short sounds and clips
    rememberMedia(details.tabId, { url: details.url, type: type.split(";")[0], size });
  },
  { urls: ["http://*/*", "https://*/*"], types: ["media", "xmlhttprequest", "other"] },
  ["responseHeaders"],
);

async function rememberMedia(tabId, entry) {
  const key = `media:${tabId}`;
  const list = (await chrome.storage.session.get(key))[key] ?? [];
  await chrome.storage.session.set({ [key]: [entry, ...list.filter((m) => m.url !== entry.url)].slice(0, 12) });
}

async function mediaFor(tabId) {
  if (tabId === undefined || tabId < 0) return [];
  const key = `media:${tabId}`;
  return (await chrome.storage.session.get(key))[key] ?? [];
}

chrome.tabs.onUpdated.addListener((tabId, change) => {
  if (change.status === "loading" && change.url) chrome.storage.session.remove(`media:${tabId}`);
});
chrome.tabs.onRemoved.addListener((tabId) => {
  chrome.storage.session.remove(`media:${tabId}`);
  if (reloadWanted) reloadSoon(reloadWanted); // perhaps the link list that held a reload back
});

// ---- Right-click menu, toolbar badge, messages ------------------------------------------------

function openLinkPicker(tabId, selectionOnly) {
  const query = new URLSearchParams({ tab: String(tabId ?? "") });
  if (selectionOnly) query.set("selection", "1");
  chrome.tabs.create({ url: chrome.runtime.getURL(`links.html?${query}`) });
}

// ---- Updates -------------------------------------------------------------------------------
// The Windows app updates itself from GitHub Releases, and the extension's files with it (they
// live in the app's folder). The browser goes on running the files it loaded, so the extension
// compares what it runs with what is in its folder (DSM.selfUpdate) and reloads itself when the
// folder holds something else. It looks every time the worker wakes up, once a minute while it
// stays awake, every five minutes when nothing wakes it, when the app answers with another
// version, and when the popup opens. Every few hours it also asks the app whether an update is
// waiting, to show it on the badge.

const UPDATE_ALARM = "dsm-updates"; // every 30 minutes: tell the app this browser is connected, and the checks below
const SELF_ALARM = "dsm-self-check"; // every few minutes: only a look at the extension's own folder
const RELOAD_ALARM = "dsm-reload-check"; // every minute for ten minutes after the popup's Update button
const UPDATE_CHECK_MS = 6 * 60 * 60 * 1000;
const SELF_CHECK_MINUTES = 5; // the alarm, for a browser in which nothing happens
const SELF_CHECK_AWAKE_MS = 60 * 1000; // and while the worker stays awake
const RELOAD_DELAY_MS = 1500; // time for a page to say what is happening, and for a hand-off to begin
const PICKER_WAIT_MS = 10 * 60 * 1000; // an open link list holds a reload back this long at most
const NEEDS_THE_USER = ["elsewhere", "stuck"]; // answers of DSM.selfUpdate that don't go away by themselves

let busy = 0; // hand-offs to the app in flight
let reloadWanted = null; // the reload that is due: { target, running }
let reloadTimer = null;
let lookAgainTimer = null;
let lookAgainLeft = 5; // quick second looks while the folder is being written; after that the alarms
let selfQueue = Promise.resolve();

/** Run a hand-off to the app. A reload that becomes due meanwhile waits until it is over. */
async function handOff(work) {
  busy++;
  try {
    return await work();
  } finally {
    busy--;
    if (!busy && reloadWanted) reloadSoon(reloadWanted);
  }
}

/** Loaded from a folder (the app's, or a source checkout), not installed from a browser's store. */
async function isUnpacked() {
  try {
    return (await chrome.management.getSelf()).installType === "development";
  } catch {
    return !chrome.runtime.getManifest().update_url; // a store adds update_url
  }
}

/** The versions in the folder right now: manifest.json, and VERSION in shared.js. null when it can't be read. */
async function readDisk() {
  try {
    const read = (name) => fetch(chrome.runtime.getURL(name), { cache: "no-store" });
    const [manifest, shared] = await Promise.all([read("manifest.json").then((r) => r.json()), read("shared.js").then((r) => r.text())]);
    return { manifest: manifest.version, code: /\bVERSION = "([^"]*)"/.exec(shared)?.[1] ?? null };
  } catch {
    return null; // the files are being replaced, or the folder is gone
  }
}

/**
 * Can every file the manifest names be read, and is none of them empty? Asked only before a reload: one onto
 * a folder that misses a file leaves the extension switched off until the browser is restarted.
 */
async function folderComplete() {
  try {
    const read = (name) => fetch(chrome.runtime.getURL(name), { cache: "no-store" });
    const manifest = await (await read("manifest.json")).json();
    const names = [
      manifest.background?.service_worker,
      ...(manifest.background?.scripts ?? []),
      ...(manifest.content_scripts ?? []).flatMap((c) => [...(c.js ?? []), ...(c.css ?? [])]),
      ...Object.values(manifest.icons ?? {}),
      ...Object.values(manifest.action?.default_icon ?? {}),
      manifest.action?.default_popup,
      manifest.options_ui?.page,
    ].filter((name) => typeof name === "string");
    const sizes = await Promise.all([...new Set(names)].map(async (name) => (await (await read(name)).arrayBuffer()).byteLength));
    return sizes.every((size) => size > 0);
  } catch {
    return false;
  }
}

/** What the app said in its ping: its version and, from 1.5.1, the version and folder of the extension it ships. */
async function noteApp(reply) {
  const appInfo = { app: reply.appVersion ?? reply.version ?? null, bundled: reply.extensionVersion ?? null, folder: reply.extensionDir ?? null };
  await chrome.storage.session.set({ appInfo });
  // The app has another version than this extension: look at the folder now, not at the next alarm.
  if (DSM.compareVersions(appInfo.bundled ?? appInfo.app, chrome.runtime.getManifest().version) !== 0) checkSelf();
}

/** Is the link list open? Reloading closes every page of the extension, and that one holds the user's choices. */
async function pickerOpen() {
  const isPicker = (address) => {
    try {
      return new URL(address).pathname === "/links.html";
    } catch {
      return false;
    }
  };
  try {
    if (chrome.runtime.getContexts) {
      return (await chrome.runtime.getContexts({ contextTypes: ["TAB"] })).some((c) => isPicker(c.documentUrl));
    }
    return chrome.extension.getViews({ type: "tab" }).some((view) => isPicker(view.location.href)); // Firefox before 127
  } catch {
    return false;
  }
}

/**
 * Compare the versions and reload when the folder holds other files than the browser runs. One look at a
 * time. `fresh` is for a page that is waiting for the answer: otherwise an answer from the last two
 * seconds will do (a ping and a timer often ask at the same moment).
 */
function checkSelf({ fresh = false } = {}) {
  const run = selfQueue.then(() => lookAtSelf(fresh));
  selfQueue = run.catch(() => {});
  return run;
}

async function lookAtSelf(fresh) {
  const running = chrome.runtime.getManifest().version;
  const stored = await chrome.storage.session.get(["self", "selfCheckedAt", "appInfo"]);
  if (!fresh && stored.self && Date.now() - (stored.selfCheckedAt ?? 0) < 2000) {
    if (stored.self.state === "reload") reloadSoon({ target: stored.self.target, running });
    return stored.self;
  }

  const unpacked = await isUnpacked();
  const [{ selfReload = null }, disk] = await Promise.all([chrome.storage.local.get("selfReload"), unpacked ? readDisk() : null]);
  const self = {
    ...DSM.selfUpdate({ running, code: DSM.VERSION, disk, bundled: stored.appInfo?.bundled, app: stored.appInfo?.app, unpacked, tries: selfReload }),
    running,
    folder: stored.appInfo?.folder ?? null,
  };
  if (self.state === "reload" && !(await folderComplete())) self.state = "copying"; // not onto half a folder
  if (self.state === "reload") {
    self.held = await pickerOpen();
    reloadSoon({ target: self.target, running });
  } else {
    reloadWanted = null;
    await chrome.storage.session.remove("reloadHeldSince");
    // The reload worked, or the folder changed again: forget the tries.
    if (selfReload && ["current", "elsewhere", "store"].includes(self.state)) await chrome.storage.local.remove("selfReload");
    if (self.state !== "copying") lookAgainLeft = 5; // a later copy of the folder gets its quick looks too
    if (self.state === "copying" && !lookAgainTimer && lookAgainLeft-- > 0) {
      lookAgainTimer = setTimeout(() => {
        lookAgainTimer = null;
        checkSelf();
      }, 3000);
    }
  }
  await chrome.storage.session.set({ self, selfCheckedAt: Date.now() });
  if (self.state !== stored.self?.state) {
    updateBadge();
    if (NEEDS_THE_USER.includes(self.state)) availableApp(true); // so the app's Options → Browser can say it too
  }
  return self;
}

/** Reload in a moment, unless a hand-off is in flight or the link list is open; then when that is over. */
function reloadSoon(wanted) {
  reloadWanted = wanted;
  reloadTimer ??= setTimeout(async () => {
    reloadTimer = null;
    const due = reloadWanted;
    if (!due || busy > 0) return; // handOff() comes back here
    if (await pickerOpen()) {
      const { reloadHeldSince = Date.now() } = await chrome.storage.session.get("reloadHeldSince");
      await chrome.storage.session.set({ reloadHeldSince });
      if (Date.now() - reloadHeldSince < PICKER_WAIT_MS) return; // tabs.onRemoved and the alarm come back here
    }
    const { selfReload = null } = await chrome.storage.local.get("selfReload");
    const again = selfReload && DSM.compareVersions(selfReload.target, due.target) === 0;
    if (busy > 0) return; // a hand-off began meanwhile: handOff() comes back here
    await chrome.storage.local.set({ selfReload: { target: due.target, from: due.running, count: again ? selfReload.count + 1 : 1, lastAt: Date.now() } });
    if (busy > 0) {
      // A hand-off began during the write. This turn reloaded nothing, so it must not count as a try.
      await (selfReload ? chrome.storage.local.set({ selfReload }) : chrome.storage.local.remove("selfReload"));
      return;
    }
    chrome.runtime.reload();
  }, RELOAD_DELAY_MS);
}

/** Ask the app (through the native host) whether a newer version is out, and remember the answer. */
async function checkForUpdate() {
  const reply = await nativeSend({ type: "update-status" });
  const updateStatus = reply?.state ? { ...reply, checkedAt: Date.now() } : null;
  await chrome.storage.local.set({ updateStatus });
  await updateBadge();
  return updateStatus;
}

async function updateBadge() {
  const { enabled } = await DSM.settings();
  const { updateStatus } = await chrome.storage.local.get("updateStatus");
  const update = updateStatus?.state === "available" ? updateStatus : null;
  const { self } = await chrome.storage.session.get("self");
  const behind = NEEDS_THE_USER.includes(self?.state); // the extension is older than the app and can't fix that itself
  if (!enabled) {
    await chrome.action.setBadgeText({ text: "off" });
    await chrome.action.setBadgeBackgroundColor({ color: "#a16207" }); // yellow: paused
  } else {
    await chrome.action.setBadgeText({ text: behind ? "!" : update ? "↑" : "" });
    await chrome.action.setBadgeBackgroundColor({ color: behind ? "#a16207" : "#2563eb" }); // yellow: needs you; blue: an update is waiting
  }
  await chrome.action.setTitle({
    title: behind
      ? "Download Speed Manager: this extension is older than the app. Open this menu to see why."
      : update
        ? `Download Speed Manager: version ${update.latest} is available`
        : "Download Speed Manager",
  });
}

// Alarms are cleared when the extension reloads, and the browser may drop them: make sure of them at every start.
for (const [name, minutes] of [[UPDATE_ALARM, 30], [SELF_ALARM, SELF_CHECK_MINUTES]]) {
  chrome.alarms.get(name, (alarm) => {
    if (alarm?.periodInMinutes !== minutes) chrome.alarms.create(name, { delayInMinutes: 1, periodInMinutes: minutes });
  });
}
// Every wake-up of the worker (a moment later, so the event that woke it is handled first), then once a
// minute for as long as events keep it awake. A timer doesn't keep a worker alive, so this ends with it.
setTimeout(() => checkSelf(), 1000);
setInterval(() => checkSelf(), SELF_CHECK_AWAKE_MS);

chrome.alarms.onAlarm.addListener(async (alarm) => {
  if (alarm.name === RELOAD_ALARM) {
    // Just after the Update button: watch for the new files every minute, for ten minutes.
    const { reloadWatchUntil = 0 } = await chrome.storage.local.get("reloadWatchUntil");
    if (Date.now() > reloadWatchUntil) chrome.alarms.clear(RELOAD_ALARM);
    await checkSelf();
    return;
  }
  if (alarm.name === SELF_ALARM) {
    await checkSelf();
    return;
  }
  if (alarm.name !== UPDATE_ALARM) return;
  await availableApp(true); // lets the app's Options → Browser know this browser is still connected
  await checkSelf();
  const { updateStatus } = await chrome.storage.local.get("updateStatus");
  if (!updateStatus || Date.now() - updateStatus.checkedAt > UPDATE_CHECK_MS) await checkForUpdate();
});

chrome.runtime.onInstalled.addListener((details) => {
  const running = chrome.runtime.getManifest().version;
  if (details.reason === "update" && DSM.compareVersions(details.previousVersion, running)) {
    chrome.storage.local.set({ selfUpdated: { from: details.previousVersion, to: running, at: Date.now() } });
  }
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({ id: "dsm-link", title: "Download with Download Speed Manager", contexts: ["link"] });
    chrome.contextMenus.create({ id: "dsm-media", title: "Download this video or audio with Download Speed Manager", contexts: ["video", "audio"] });
    chrome.contextMenus.create({ id: "dsm-all", title: "Download all links with Download Speed Manager…", contexts: ["page", "selection"] });
  });
  updateBadge();
  availableApp(true);
});
chrome.runtime.onStartup.addListener(() => {
  updateBadge();
  availableApp(true);
});
chrome.storage.onChanged.addListener((changes, area) => {
  if (area === "local" && changes.enabled) {
    updateBadge();
    availableApp(true); // the app shows when the extension's own switch is off
  }
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  if (info.menuItemId === "dsm-all") {
    openLinkPicker(tab?.id, Boolean(info.selectionText));
    return;
  }
  let url = info.linkUrl || (DSM.isHttp(info.srcUrl) ? info.srcUrl : null);
  if (!url && info.menuItemId === "dsm-media") url = (await mediaFor(tab?.id))[0]?.url; // streamed player: use the file it loaded
  if (!url) return;
  try {
    await handOff(() => sendDownload({ url, referrer: info.pageUrl }));
  } catch {
    giveBackToBrowser(url);
  }
});

const fromExtensionPage = (sender) => sender.url?.startsWith(chrome.runtime.getURL(""));

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  (async () => {
    switch (message?.type) {
      case "status": {
        const app = await availableApp(true);
        // `code` tells a page that this worker knows about `self` (a worker from before 1.5.1 sends neither).
        return { ok: true, app, settings: await DSM.settings(), media: await mediaFor(message.tabId), code: DSM.VERSION, self: await checkSelf({ fresh: true }).catch(() => null) };
      }
      case "media":
        return { ok: true, media: await mediaFor(sender.tab?.id ?? message.tabId) };
      case "bypass":
        bypassUntil = Date.now() + 4000;
        return { ok: true };
      case "download":
        if (!DSM.isHttp(message.url)) throw new Error("Only http and https links can be downloaded.");
        await handOff(() => sendDownload({ url: message.url, referrer: message.referrer ?? sender.tab?.url, fileName: message.fileName }));
        return { ok: true };
      case "batch":
        if (!fromExtensionPage(sender)) throw new Error("Not allowed.");
        return { ok: true, sent: await handOff(() => sendBatch(message.items.filter((i) => DSM.isHttp(i.url)), message.referrer, message.later)) };
      case "pick-links":
        openLinkPicker(message.tabId, false);
        return { ok: true };
      case "update-status": {
        if (!fromExtensionPage(sender)) throw new Error("Not allowed.");
        const { updateStatus } = await chrome.storage.local.get("updateStatus");
        const stale = !updateStatus || Date.now() - updateStatus.checkedAt > UPDATE_CHECK_MS;
        // "Check for updates" looks at the extension itself too: first the app (its ping says which version it ships).
        if (message.fresh) await availableApp(true);
        const self = await checkSelf({ fresh: Boolean(message.fresh) }).catch(() => null);
        return { ok: true, status: message.fresh || stale ? await checkForUpdate() : updateStatus, self };
      }
      case "install-update": {
        if (!fromExtensionPage(sender)) throw new Error("Not allowed.");
        const reply = await handOff(() => nativeSend({ type: "install-update" }));
        if (!reply?.ok) throw new Error(reply?.error ?? "Download Speed Manager couldn't be reached.");
        // The app takes it from here; reload as soon as it has put the new files in place.
        await chrome.storage.local.set({ updateStatus: null, reloadWatchUntil: Date.now() + 10 * 60 * 1000 });
        await updateBadge();
        chrome.alarms.create(RELOAD_ALARM, { delayInMinutes: 1, periodInMinutes: 1 });
        return { ok: true };
      }
      default:
        throw new Error("Unknown message.");
    }
  })().then(sendResponse, (err) => sendResponse({ ok: false, error: String(err?.message ?? err) }));
  return true; // answer asynchronously
});
