// Toolbar popup: connection status, switches, media found on the page, and the link picker.
const $ = (id) => document.getElementById(id);
/** Say the outcome of an action through the page's polite status region (present from load). */
const announce = (text) => { $("announce").textContent = text; };

(async () => {
  const pinned = Number(new URLSearchParams(location.search).get("tab")); // set when opened as a page (tests)
  const [tab] = pinned ? [await chrome.tabs.get(pinned)] : await chrome.tabs.query({ active: true, currentWindow: true });
  const status = await chrome.runtime.sendMessage({ type: "status", tabId: tab?.id });
  const { settings } = status;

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
  $("version").textContent = `Version ${chrome.runtime.getManifest().version}`;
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
    const found = (await chrome.runtime.sendMessage({ type: "update-status", fresh: true }))?.status;
    showUpdate(found);
    checkLink.textContent =
      found?.state === "available" ? "Update available"
      : found?.state === "uptodate" ? "Up to date"
      : found?.state === "notconfigured" ? "No update source"
      : "Couldn't check";
    announce(checkLink.textContent);
  });
})();
