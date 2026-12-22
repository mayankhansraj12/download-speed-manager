// Download Speed Manager UI: live list over Server-Sent Events, actions over the JSON API.
import { formatBytes } from "./format.js";

const $ = (selector) => document.querySelector(selector);
const list = $("#downloads");
const addUrl = $("#add-url");
const rows = new Map();
let lastDownloads = [];
let settingsDirty = false;
let lastSettings = null; // the settings as the server last sent them: limits the page doesn't show are kept
let snapshots = 0; // live updates received

// Same colours as the desktop app: green = running or done, yellow = paused or waiting, red = failed.
const TONE = {
  downloading: "ok",
  completed: "ok",
  queued: "warn",
  connecting: "warn",
  paused: "warn",
  error: "danger",
  cancelled: "danger",
};

// After the error of a download whose link stopped working (d.linkExpired), unless the error says so already.
const EXPIRED_ADVICE = "The link may have expired. Give the download a new address to carry on.";

// What the engine found in a file name (d.risk): the type runs code, or the name poses as another type.
const RISK_TEXT = {
  program: "program",
  disguised: "looks like another type, is a program",
};

function formatEta(seconds) {
  if (seconds === null || seconds === undefined) return "";
  const h = Math.floor(seconds / 3600);
  const m = Math.floor((seconds % 3600) / 60);
  const s = Math.floor(seconds % 60);
  if (h) return `${h}h ${m}m left`;
  return m ? `${m}m ${s}s left` : `${s}s left`;
}

/** Until the server has named the file, show the last part of the link rather than the whole URL. */
function displayName(d) {
  if (d.fileName) return d.fileName;
  try {
    const url = new URL(d.url);
    const last = url.pathname.split("/").filter(Boolean).pop();
    if (!last) return url.host;
    try {
      return decodeURIComponent(last);
    } catch {
      return last;
    }
  } catch {
    return d.url;
  }
}

/** Only touch text that changed, so live updates don't wipe a selection or re-announce content. */
function setText(el, text) {
  if (el.textContent !== text) el.textContent = text;
}

async function api(method, path, body) {
  let res;
  try {
    res = await fetch(path, {
      method,
      headers: body ? { "content-type": "application/json" } : {},
      body: body ? JSON.stringify(body) : undefined,
    });
  } catch {
    throw new Error("Couldn't reach Download Speed Manager. Is the app still running?");
  }
  if (!res.ok) {
    const detail = await res.json().catch(() => ({}));
    throw new Error(detail.error ?? `Request failed (${res.status})`);
  }
  return res.status === 204 ? null : res.json();
}

/** Show a message under the add form ("" hides it); `invalid` marks the link field as the cause. */
function showFormError(message, { invalid = false } = {}) {
  const el = $("#form-error");
  el.textContent = message;
  el.hidden = !message;
  if (message && invalid) {
    addUrl.setAttribute("aria-invalid", "true");
    addUrl.setAttribute("aria-describedby", "form-error");
  } else {
    addUrl.removeAttribute("aria-invalid");
    addUrl.removeAttribute("aria-describedby");
  }
}

// ---- Add a download -------------------------------------------------------
const addButton = $("#add-form button[type=submit]");
let adding = false;
$("#add-form").addEventListener("submit", async (event) => {
  event.preventDefault();
  if (adding) return; // a double click must not add the same link twice
  adding = true;
  addButton.setAttribute("aria-disabled", "true");
  showFormError("");
  try {
    await api("POST", "/api/downloads", {
      url: addUrl.value.trim(),
      connections: Number($("#add-connections").value),
      checksum: $("#add-checksum").value.trim() || undefined, // a 400 comes back as the form's error, as for a bad link
    });
    addUrl.value = "";
    $("#add-checksum").value = "";
  } catch (err) {
    showFormError(err.message, { invalid: true });
  } finally {
    adding = false;
    addButton.removeAttribute("aria-disabled");
  }
});
addUrl.addEventListener("input", () => {
  if (addUrl.hasAttribute("aria-invalid")) showFormError("");
});

// ---- Settings (debounced; live snapshots never overwrite unsaved edits) ---
let settingsTimer;
function saveSettings() {
  settingsDirty = true;
  clearTimeout(settingsTimer);
  settingsTimer = setTimeout(async () => {
    try {
      await api("PUT", "/api/settings", {
        globalSpeedLimit: Math.max(0, Number($("#set-limit").value) || 0) * 1024,
        maxConcurrent: Number($("#set-concurrent").value) || 1,
        downloadDir: $("#set-dir").value,
        schedule: {
          start: $("#set-start").value || null,
          stop: $("#set-stop").value || null,
          // The page edits the first limit. Others, set through the API, are kept as they are.
          limits: [
            ...($("#set-from").value && $("#set-to").value
              ? [{ from: $("#set-from").value, to: $("#set-to").value, bytesPerSecond: Math.max(0, Number($("#set-rate").value) || 0) * 1024 }]
              : []),
            ...(lastSettings?.schedule?.limits ?? []).slice(1),
          ],
        },
      });
    } catch (err) {
      showFormError(err.message);
    } finally {
      settingsDirty = false;
    }
  }, 500);
}
for (const id of ["#set-limit", "#set-concurrent", "#set-dir", "#set-start", "#set-stop", "#set-from", "#set-to", "#set-rate"]) {
  $(id).addEventListener("input", saveSettings);
}

function applySettings(settings) {
  if (settingsDirty || !settings) return;
  lastSettings = settings;
  const schedule = settings.schedule ?? {};
  const first = schedule.limits?.[0];
  const fields = [
    ["#set-limit", Math.round(settings.globalSpeedLimit / 1024)],
    ["#set-concurrent", settings.maxConcurrent],
    ["#set-dir", settings.downloadDir],
    ["#set-start", schedule.start ?? ""],
    ["#set-stop", schedule.stop ?? ""],
    ["#set-from", first?.from ?? ""],
    ["#set-to", first?.to ?? ""],
    ["#set-rate", first ? Math.round(first.bytesPerSecond / 1024) : 0],
  ];
  for (const [id, value] of fields) {
    if (document.activeElement !== $(id)) $(id).value = value;
  }
}

// ---- Row actions -----------------------------------------------------------
list.addEventListener("click", async (event) => {
  const button = event.target.closest("button[data-action]");
  // aria-disabled (not disabled) marks a request in flight, so keyboard focus stays on the button.
  if (!button || button.getAttribute("aria-disabled") === "true") return;
  const row = button.closest(".download");
  const { id } = row.dataset;
  const { action } = button.dataset;
  // Opening and closing the new-address form asks the app nothing.
  if (action === "address") return openAddressForm(row);
  if (action === "address-cancel") return closeAddressForm(row);
  const download = row.downloadData;
  const name = displayName(download);
  row.actionError = null;
  showRowError(row, download);
  button.setAttribute("aria-disabled", "true");
  try {
    if (action === "remove") {
      if (download.status !== "completed" && !confirm(`Remove this download and delete its partial file?\n\n${name}`)) return;
      await api("DELETE", `/api/downloads/${id}`);
    } else if (action === "cancel") {
      if (!confirm(`Cancel this download and delete the partial file?\n\n${name}`)) return;
      await api("POST", `/api/downloads/${id}/cancel`);
    } else if (action === "copy-hash") {
      await navigator.clipboard.writeText(download.sha256);
      $("#announcer").textContent = `SHA-256 of ${name} copied.`;
    } else if (action === "verify") {
      await api("POST", `/api/downloads/${id}/verify`);
    } else if (action === "restart") {
      if (!confirm(`Download this file again from the beginning? What is already downloaded will be discarded.\n\n${name}`)) return;
      await api("POST", `/api/downloads/${id}/restart`);
    } else {
      await api("POST", `/api/downloads/${id}/${action}`);
    }
  } catch (err) {
    // Kept until the download's state changes, so the next live update doesn't hide it at once.
    row.actionError = { message: err.message, status: download.status };
    showRowError(row, download);
    $("#announcer").textContent = `${name}: ${err.message}`; // the row's error text is not a live region
  } finally {
    button.removeAttribute("aria-disabled");
  }
});

function showRowError(row, d) {
  const stale = row.actionError && row.actionError.status !== d.status;
  if (stale) row.actionError = null;
  const advice = d.error && d.linkExpired && !/expired/i.test(d.error) ? ` ${EXPIRED_ADVICE}` : "";
  const own = d.error ? d.error + advice : row.actionError?.message ?? "";
  // A refused new address first: the field it describes is what the user is working on.
  const message = [row.addressError, own].filter(Boolean).join(" ");
  const el = row.querySelector(".row-error");
  setText(el, message);
  el.hidden = !message;
}

// ---- A new address for a download -------------------------------------------
const firstButton = (row) => row.querySelector(".actions button:not([hidden])");

/** Why a link can't be used, or null. The link is parsed, never matched as text. */
function linkProblem(text) {
  if (!text) return "Paste the new link first.";
  let url;
  try {
    url = new URL(text);
  } catch {
    return "That isn't a valid link.";
  }
  return url.protocol === "http:" || url.protocol === "https:" ? null : "Only http and https links are supported.";
}

/** What the check of a new address compared, in a sentence. */
function checkSentence({ check, size }) {
  if (check?.damaged) return "The address is saved, but the download's progress file is damaged and can't be used. Restart it from the beginning.";
  if (!check?.progress) return "Nothing was on disk to compare. The download starts with the new address.";
  const tag = check.validators === "same" ? "the same version tag" : "the server gives no version tag to compare";
  const samples = check.samples === 1 ? "1 sample" : `${check.samples} samples`;
  return `The same file: ${size ? `${formatBytes(size)}, ` : ""}${tag}, ${samples} of the downloaded part match. The download continues with the new address.`;
}

/** A refusal in the row's error line, tied to the field it is about ("" clears it). */
function setAddressError(row, message) {
  row.addressError = message || null;
  const input = row.querySelector(".address-form input");
  if (message) {
    input.setAttribute("aria-invalid", "true");
    input.setAttribute("aria-describedby", row.querySelector(".row-error").id);
  } else {
    input.removeAttribute("aria-invalid");
    input.removeAttribute("aria-describedby");
  }
  showRowError(row, row.downloadData);
}

function openAddressForm(row) {
  row.querySelector(".address-form").hidden = false;
  row.querySelector(".address-form input").focus();
}

/** Close the form; the focus goes back to New address…, or to the row's first button when that is gone. */
function closeAddressForm(row, { refocus = true } = {}) {
  const form = row.querySelector(".address-form");
  form.hidden = true;
  form.querySelector("input").value = "";
  setAddressError(row, "");
  if (!refocus) return;
  const opener = row.querySelector('[data-action="address"]');
  (opener.hidden ? firstButton(row) : opener)?.focus();
}

list.addEventListener("submit", async (event) => {
  const form = event.target.closest(".address-form");
  if (!form) return;
  event.preventDefault();
  const submit = form.querySelector("button[type=submit]");
  if (submit.getAttribute("aria-disabled") === "true") return; // one check at a time
  const row = form.closest(".download");
  const name = displayName(row.downloadData);
  const url = form.querySelector("input").value.trim();
  const problem = linkProblem(url);
  if (problem) {
    setAddressError(row, problem);
    $("#announcer").textContent = `${name}: ${problem}`;
    return;
  }
  setAddressError(row, "");
  submit.setAttribute("aria-disabled", "true");
  try {
    const result = await api("POST", `/api/downloads/${row.dataset.id}/address`, { url });
    closeAddressForm(row, { refocus: false });
    firstButton(row)?.focus();
    $("#announcer").textContent = `${name}: ${checkSentence(result)}`;
  } catch (err) {
    // The form stays open with what was typed, so another link can be tried.
    setAddressError(row, err.message);
    $("#announcer").textContent = `${name}: ${err.message}`;
  } finally {
    submit.removeAttribute("aria-disabled");
  }
});
list.addEventListener("input", (event) => {
  const form = event.target.closest(".address-form");
  if (form && event.target.hasAttribute("aria-invalid")) setAddressError(form.closest(".download"), "");
});
list.addEventListener("keydown", (event) => {
  const form = event.key === "Escape" ? event.target.closest(".address-form") : null;
  if (!form) return;
  event.preventDefault();
  closeAddressForm(form.closest(".download"));
});

// ---- Rendering ---------------------------------------------------------------
function createRow(d) {
  const row = $("#row-template").content.firstElementChild.cloneNode(true);
  row.dataset.id = d.id;
  // Name the progress bar, and each button with its action and the file ("Pause ubuntu.iso").
  const name = row.querySelector(".name");
  name.id = `name-${d.id}`;
  row.querySelector(".map").setAttribute("aria-labelledby", name.id);
  for (const button of row.querySelectorAll(".actions button")) {
    button.id = `${button.dataset.action}-${d.id}`;
    button.setAttribute("aria-labelledby", `${button.id} ${name.id}`);
  }
  // The new-address field is named with the file too ("New address ubuntu.iso"); a refusal is read with it.
  const label = row.querySelector(".address-label");
  label.id = `address-label-${d.id}`;
  row.querySelector(".address-form input").setAttribute("aria-labelledby", `${label.id} ${name.id}`);
  row.querySelector(".row-error").id = `row-error-${d.id}`;
  return row;
}

/** "Verified" only for a strong checksum from the user or the link's own site; any other match is "intact". */
const vouched = (d) => d.verify === "verified" && d.checksumFrom !== "server" && !/^(md5|sha1):/.test(d.checksum ?? "");

/** The word beside the status: "verifying… 42%", "verified", "intact", "checksum doesn't match", "not verified", or "". */
function verdictOf(d) {
  if (d.verifying) return `verifying… ${d.verifyProgress === null ? "" : `${Math.floor(d.verifyProgress * 100)}%`}`.trim();
  if (d.verify === "verified") return vouched(d) ? "verified" : "intact";
  if (d.verify === "mismatch") return "checksum doesn't match";
  return d.checksum && d.status === "completed" ? "not verified" : "";
}

/** What is said about a finished file's checksum, after "… finished downloading." */
function toldOf(d) {
  return { verified: vouched(d) ? "It is verified." : "It arrived intact.", mismatch: "It doesn't match its checksum.", unknown: "It was not checked." }[d.verify] ?? "";
}

function renderRow(d) {
  let row = rows.get(d.id);
  if (!row) {
    row = createRow(d);
    rows.set(d.id, row);
  }
  row.downloadData = d;
  row.dataset.tone = d.waiting ? "warn" : TONE[d.status] ?? ""; // waiting for the network looks like paused

  const label = displayName(d);
  const name = row.querySelector(".name");
  setText(name, label);
  // Say what the file really is: a program, or a program whose name poses as another type.
  const risk = RISK_TEXT[d.risk] ?? "";
  const riskNote = row.querySelector(".risk");
  setText(riskNote, risk);
  riskNote.hidden = !risk;
  riskNote.dataset.risk = d.risk ?? "none";
  const title = label === d.url ? d.url : `${label}\n${d.url}`;
  name.title = risk ? `${risk[0].toUpperCase()}${risk.slice(1)}\n${title}` : title;
  const status = row.querySelector(".status");
  setText(status, d.waiting ? `waiting for the ${d.waiting}` : d.status);
  status.dataset.status = d.status;
  status.title = d.waiting ? "The download continues by itself when the connection is back." : "";
  // The checksum: a word beside the status, not colour alone. A file that doesn't match makes the row red.
  const verdict = verdictOf(d);
  const verify = row.querySelector(".verify");
  setText(verify, verdict);
  verify.hidden = !verdict;
  verify.dataset.verify = d.verifying ? "running" : d.verify ?? "none";
  verify.title = d.verifyNote ?? (d.checksum ? `Expected ${d.checksum}` : "");
  if (d.status === "completed" && d.verify === "mismatch" && !d.verifying) row.dataset.tone = "danger";

  const cancelled = d.status === "cancelled"; // no progress to show: the size alone, or nothing
  const pct = d.size && !cancelled ? Math.floor((d.received / d.size) * 100) : null;
  const sizes = cancelled
    ? (d.size ? formatBytes(d.size) : "")
    : d.size ? `${formatBytes(d.received)} of ${formatBytes(d.size)} (${pct}%)` : formatBytes(d.received);
  setText(row.querySelector(".sizes"), sizes);
  const map = row.querySelector(".map");
  const value = d.status === "completed" ? 100 : pct;
  if (value === null) map.removeAttribute("aria-valuenow");
  else map.setAttribute("aria-valuenow", String(value));
  map.setAttribute("aria-valuetext", sizes);

  const active = d.status === "downloading" && !d.waiting;
  setText(row.querySelector(".speed"), active ? `${formatBytes(d.speed)}/s` : "");
  setText(row.querySelector(".eta"), active ? formatEta(d.eta) : "");
  setText(
    row.querySelector(".conns"),
    active ? (d.resumable ? `${d.activeConnections}/${d.connections} connections` : "1 connection (server can't resume)") : "",
  );

  // When the pressed button goes away (Pause turns into Resume), keep keyboard focus in the row.
  const focused = row.contains(document.activeElement) ? document.activeElement : null;
  const show = (action, visible) => {
    row.querySelector(`[data-action="${action}"]`).hidden = !visible;
  };
  show("pause", ["queued", "connecting", "downloading"].includes(d.status));
  show("resume", ["paused", "error", "cancelled"].includes(d.status));
  show("cancel", !["completed", "cancelled"].includes(d.status));
  show("address", d.status !== "completed");
  show("restart", d.status === "error" && (d.linkExpired || d.progressDamaged));
  show("verify", d.status === "completed" && !d.verifying);
  show("copy-hash", d.status === "completed" && !!d.sha256);
  if (focused?.hidden) firstButton(row)?.focus();
  // The new-address form is left alone, so the live list never wipes a half-typed link; a finished download needs none.
  const form = row.querySelector(".address-form");
  if (d.status === "completed" && !form.hidden) closeAddressForm(row, { refocus: form.contains(document.activeElement) });

  showRowError(row, d);
  return row;
}

/** Progress map: one bar per file, filled where each segment has data, with thin gaps at segment starts. */
function drawMap(canvas, d, css) {
  const width = canvas.clientWidth;
  const height = canvas.clientHeight;
  if (!width) return;
  const ratio = window.devicePixelRatio || 1;
  if (canvas.width !== Math.round(width * ratio) || canvas.height !== Math.round(height * ratio)) {
    canvas.width = Math.round(width * ratio);
    canvas.height = Math.round(height * ratio);
  }
  const ctx = canvas.getContext("2d");
  ctx.setTransform(ratio, 0, 0, ratio, 0, 0);
  ctx.clearRect(0, 0, width, height);
  ctx.fillStyle = css.getPropertyValue(`--${(d.waiting ? "warn" : TONE[d.status]) ?? "muted"}`).trim();
  if (d.status === "completed") return ctx.fillRect(0, 0, width, height);
  if (!d.size) return;
  if (!d.segments.length) return ctx.fillRect(0, 0, (d.received / d.size) * width, height);

  for (const s of d.segments) {
    if (s.received) ctx.fillRect((s.start / d.size) * width, 0, Math.max(1, (s.received / d.size) * width), height);
  }
  ctx.fillStyle = css.getPropertyValue("--panel").trim();
  for (const s of d.segments) if (s.start > 0) ctx.fillRect((s.start / d.size) * width, 0, 1, height);
}

function render(downloads) {
  lastDownloads = downloads;
  const sorted = [...downloads].sort((a, b) => b.createdAt - a.createdAt);
  const seen = new Set();
  const news = [];
  sorted.forEach((d, index) => {
    // Say when a download finishes or fails, and nothing else. The first snapshot is the list as it was: not news.
    const was = rows.get(d.id)?.downloadData;
    const before = was?.status ?? (snapshots ? "new" : null);
    if (before && before !== d.status && (d.status === "completed" || d.status === "error")) {
      const name = displayName(d);
      news.push(d.status === "completed" ? `${name} finished downloading. ${toldOf(d)}`.trim() : d.error ? `${name} failed: ${d.error}` : `${name} failed.`);
    } else if (was?.verifying && !d.verifying && d.status === "completed") {
      // A check asked for later says its own result, once, when it ends.
      news.push(`${displayName(d)}: ${toldOf(d) || "the SHA-256 is worked out."}`);
    }
    const row = renderRow(d);
    seen.add(d.id);
    if (list.children[index] !== row) list.insertBefore(row, list.children[index] ?? null);
  });
  if (news.length) $("#announcer").textContent = news.join(" ");
  let refocus = null;
  for (const [id, row] of rows) {
    if (!seen.has(id)) {
      // A removed row took keyboard focus with it: move to a neighbour, not the top of the page.
      if (row.contains(document.activeElement)) refocus = row.nextElementSibling ?? row.previousElementSibling ?? addUrl;
      row.remove();
      rows.delete(id);
    }
  }
  if (refocus) {
    const target = refocus.isConnected ? refocus.querySelector(".actions button:not([hidden])") : null;
    (target ?? addUrl).focus();
  }
  const css = getComputedStyle(document.documentElement);
  for (const d of sorted) drawMap(rows.get(d.id).querySelector(".map"), d, css);

  $("#empty").hidden = downloads.length > 0;
  const active = downloads.filter((d) => d.status === "downloading");
  setText($("#total-speed"), `${formatBytes(active.reduce((sum, d) => sum + d.speed, 0))}/s`);
  setText($("#total-active"), `${active.length} active`);
}

window.addEventListener("resize", () => render(lastDownloads));
// Progress maps are painted with theme colours; repaint when the system theme flips.
window.matchMedia("(prefers-color-scheme: dark)").addEventListener("change", () => render(lastDownloads));

// ---- Live updates --------------------------------------------------------------
function setConnection(state, text) {
  document.body.dataset.connection = state;
  setText($("#connection-state"), text);
}

const source = new EventSource("/api/events");
source.onopen = () => setConnection("live", "Live");
source.onmessage = (event) => {
  const data = JSON.parse(event.data);
  render(data.downloads);
  snapshots++;
  applySettings(data.settings);
  // The limit in force, when it is the schedule's: the limit box keeps showing the overall limit.
  const scheduled = $("#limit-state");
  scheduled.hidden = !data.limitScheduled;
  setText(scheduled, data.limitScheduled ? (data.speedLimit > 0 ? `limit ${formatBytes(data.speedLimit)}/s (schedule)` : "no limit (schedule)") : "");
};
source.onerror = () => setConnection("offline", "Reconnecting… is the app still running?");
