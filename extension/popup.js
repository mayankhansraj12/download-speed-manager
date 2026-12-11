// Toolbar popup: connection status, switches, media found on the page, and the link picker.
const $ = (id) => document.getElementById(id);
/** Say the outcome of an action through the page's polite status region (present from load). */
const announce = (text) => { $("announce").textContent = text; };

// ---- The extension's own version ------------------------------------------------------------------
// The background worker compares what the browser runs with the files in the extension's folder, and reloads
// the extension when they differ (DSM.selfUpdate in shared.js). This page says what the worker found. It
// reloads the extension itself in the two cases the worker can't: a worker from before 1.5.1 (the browser
// keeps the old one when it is restarted after an update), and a worker that doesn't answer.
const loaded = chrome.runtime.getManifest().version;
const SELF_TEXT = {
  reload: (s) =>
    s.held
      ? `Version ${s.target} of the extension is ready. It loads when you close the link list.`
      : `Updating the extension to version ${s.target}. Open this menu again in a moment.`,
  waiting: (s) => `Version ${s.target} of the extension is being installed.`,
  copying: (s) => `Version ${s.target} of the extension is being installed.`,
  stuck: (s) => `Version ${s.target} is in the extension's folder, but the browser didn't load it. Reload it here, or restart the browser.`,
  silent: () => "The extension's background part didn't start. Reload it here. If that doesn't help, restart the browser.",
  elsewhere: (s) =>
    `This extension is version ${loaded} and the app has version ${s.target}. The browser loads it from a folder the app doesn't update. ` +
    `Remove it on the extensions page, then choose “Load unpacked” and pick ${s.folder ? "this folder:" : "the folder that Options → Browser in the app opens."}`,
  store: (s) => `The app has version ${s.target}. The browser updates this extension by itself.`,
  updated: (s) => `The extension was updated to version ${s.target}.`,
};
let shown = null; // what the block says now
function showSelf(self) {
  const text = SELF_TEXT[self?.state]?.(self);
  shown = text ? self : null;
  $("self").hidden = !text;
  if (!text) return;
  // Said through the page's one status region, and only when it changes (1.5.0 says outcomes in one place).
  if ($("self-text").textContent !== text) announce(text);
  $("self-text").textContent = text;
  $("self-folder").hidden = !(self.state === "elsewhere" && self.folder);
  $("self-folder").textContent = self.folder ?? "";
  $("self-copy").hidden = $("self-folder").hidden;
  $("self-reload").hidden = !(["stuck", "silent"].includes(self.state) || (self.state === "reload" && self.held));
  $("self-open").hidden = !["stuck", "silent", "elsewhere"].includes(self.state) || DSM.browserName() === "Firefox";
}
/** Reload from this page. Counted like the worker's own reloads, so a reload that doesn't help isn't repeated for ever. */
async function reloadFromHere(target, { asked = false } = {}) {
  const { selfReload = null } = await chrome.storage.local.get("selfReload");
  const again = selfReload && DSM.compareVersions(selfReload.target, target) === 0;
  if (!asked && again && selfReload.count >= 3) return false; // tried: don't close this menu every time it opens
  await chrome.storage.local.set({ selfReload: { target, from: loaded, count: asked || !again ? 1 : selfReload.count + 1, lastAt: Date.now() } });
  setTimeout(() => chrome.runtime.reload(), asked ? 100 : 1500); // unasked: time to read what is happening
  return true;
}
$("self-reload").addEventListener("click", () => reloadFromHere(shown?.target ?? loaded, { asked: true }));
$("self-copy").addEventListener("click", async () => {
  await navigator.clipboard.writeText($("self-folder").textContent);
  $("self-copy").textContent = "Copied";
  announce("Folder path copied.");
});
$("self-open").addEventListener("click", () => {
  chrome.tabs.create({ url: `chrome://extensions/?id=${chrome.runtime.id}` }); // Edge and Brave open their own page for this address
  window.close();
});

(async () => {
  const pinned = Number(new URLSearchParams(location.search).get("tab")); // set when opened as a page (tests)
  const [tab] = pinned ? [await chrome.tabs.get(pinned)] : await chrome.tabs.query({ active: true, currentWindow: true });
  $("version").textContent = `Version ${loaded}`;
  // The worker answers in well under a second. One that never answers did not start: a reload reads its files again.
  const silent = setTimeout(() => {
    $("status").textContent = "The extension isn't answering";
    $("status").className = "pill error";
    showSelf({ state: "silent", target: loaded });
  }, 5000);
  const status = await chrome.runtime.sendMessage({ type: "status", tabId: tab?.id });
  clearTimeout(silent);
  const { settings } = status;

  let own = status.app === "native" || status.self?.state !== "elsewhere" ? status.self : null; // "the app has a newer one" needs the app
  if (status.code === undefined) {
    // The worker predates this check. Only a reload replaces it.
    own = { state: (await reloadFromHere(loaded)) ? "reload" : "stuck", target: loaded };
  } else if (own?.state === "current") {
    const { selfUpdated } = await chrome.storage.local.get("selfUpdated");
    if (selfUpdated) {
      own = { state: "updated", target: selfUpdated.to };
      chrome.storage.local.remove("selfUpdated"); // said once
    }
  }
  showSelf(own);

  // Green: the app will take downloads. Yellow: paused. Red: no app, the browser downloads as usual.
  const pill = $("status");
  const hint = $("hint");
  if (!status.app) {
    pill.textContent = "App not found";
    pill.className = "pill error";
    hint.textContent = "Install or start Download Speed Manager. Until then the browser downloads as usual.";
    hint.hidden = false;
  } else if (!settings.enabled) {
    pill.textContent = "Paused: the browser downloads";
    pill.className = "pill warn";
  } else {
    pill.textContent = status.app === "native" ? "Connected to Download Speed Manager" : "Connected to the local server";
    pill.className = "pill ok";
  }

  for (const key of ["enabled", "videoButton"]) {
    $(key).checked = settings[key];
    $(key).addEventListener("change", async () => {
      await chrome.storage.local.set({ [key]: $(key).checked });
      if (key === "enabled" && status.app) {
        pill.textContent = $(key).checked ? "Connected to Download Speed Manager" : "Paused: the browser downloads";
        pill.className = $(key).checked ? "pill ok" : "pill warn";
      }
    });
  }

  const list = $("media");
  if (!status.media.length) {
    const empty = document.createElement("li");
    empty.className = "empty";
    empty.textContent = "None found yet. Videos that are downloadable as one file appear here once they start playing.";
    list.append(empty);
  }
  status.media.forEach((media, index) => {
    const item = document.createElement("li");
    const info = document.createElement("span");
    info.className = "info";
    const name = document.createElement("span");
    name.className = "name";
    name.id = `media-name-${index}`;
    name.textContent = DSM.nameFromUrl(media.url) || media.url;
    name.title = media.url;
    const meta = document.createElement("span");
    meta.className = "meta";
    meta.textContent = [media.type, DSM.formatBytes(media.size)].filter(Boolean).join(" · ");
    info.append(name, meta);
    const send = document.createElement("button");
    send.className = "go";
    send.textContent = "Download";
    send.setAttribute("aria-describedby", name.id);
    send.addEventListener("click", async () => {
      if (send.getAttribute("aria-disabled") === "true") return;
      send.setAttribute("aria-disabled", "true"); // not `disabled`: that drops keyboard focus to <body>
      send.textContent = "Sending…";
      const reply = await chrome.runtime.sendMessage({ type: "download", url: media.url, referrer: tab?.url });
      // Sent: done. Failed: say why and let the user try again (for example after starting the app).
      send.textContent = reply.ok ? "Sent" : "Try again";
      if (!reply.ok) send.removeAttribute("aria-disabled");
      meta.textContent = reply.ok ? "Sent to Download Speed Manager" : reply.error;
      meta.className = `meta ${reply.ok ? "ok" : "error"}`;
      announce(reply.ok ? `${name.textContent} sent to Download Speed Manager.` : `${name.textContent}: ${reply.error}`);
    });
    item.append(info, send);
    list.append(item);
  });

  const canPick = DSM.isHttp(tab?.url);
  $("links").disabled = !canPick;
  if (!canPick) $("links").title = "Open a web page first";
  $("links").addEventListener("click", async () => {
    await chrome.runtime.sendMessage({ type: "pick-links", tabId: tab.id });
    window.close();
  });
  $("options").addEventListener("click", (event) => {
    event.preventDefault();
    chrome.runtime.openOptionsPage();
  });

  // Updates: the app checks GitHub every few hours. Show what it found; one click installs it, and the
  // extension reloads itself once the app has put the new files in place.
  let update = null;
  const showUpdate = (found) => {
    update = found?.state === "available" ? found : null;
    $("update").hidden = !update;
    if (!update) return;
    $("update-title").textContent = `Version ${update.latest} is available`;
    $("update-detail").textContent = update.installable
      ? `You have ${update.current}. The app and this extension update together.`
      : `You have ${update.current}. Get it from the releases page.`;
    $("update-install").textContent = update.installable ? "Update" : "Download";
  };
  if (status.app === "native") {
    $("update-links").hidden = false;
    chrome.runtime.sendMessage({ type: "update-status" }).then((reply) => showUpdate(reply?.status));
  }

  $("update-install").addEventListener("click", async () => {
    if (!update) return;
    if (!update.installable) {
      chrome.tabs.create({ url: update.notesUrl });
      window.close();
      return;
    }
    const button = $("update-install");
    if (button.getAttribute("aria-disabled") === "true") return;
    button.setAttribute("aria-disabled", "true");
    button.textContent = "Updating…";
    const reply = await chrome.runtime.sendMessage({ type: "install-update" });
    $("update-detail").textContent = reply?.ok
      ? "Download Speed Manager is installing the update and will restart."
      : reply?.error ?? "The update couldn't be started.";
    announce($("update-detail").textContent);
    if (!reply?.ok) {
      button.removeAttribute("aria-disabled");
      button.textContent = "Try again";
    }
  });
  $("update-notes").addEventListener("click", (event) => {
    event.preventDefault();
    if (update?.notesUrl) chrome.tabs.create({ url: update.notesUrl });
  });
  const checkLink = $("check-updates");
  checkLink.addEventListener("click", async (event) => {
    event.preventDefault();
    checkLink.textContent = "Checking…";
    const reply = await chrome.runtime.sendMessage({ type: "update-status", fresh: true });
    const found = reply?.status;
    showUpdate(found);
    // The extension itself too: "Up to date" is only true when the browser runs the files the app ships.
    if (reply?.self && !(reply.self.state === "current" && shown?.state === "updated")) showSelf(reply.self);
    const ownText = { reload: "Updating the extension…", waiting: "Updating the extension…", copying: "Updating the extension…", stuck: "Extension not updated", elsewhere: "Extension not updated" }[reply?.self?.state];
    checkLink.textContent =
      found?.state === "available" ? "Update available"
      : ownText ? ownText
      : found?.state === "uptodate" ? "Up to date"
      : found?.state === "notconfigured" ? "No update source"
      : "Couldn't check";
    announce(checkLink.textContent);
  });
})();
