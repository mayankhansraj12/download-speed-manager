// Shared by the background worker, the extension pages and the content script.
// eslint-disable-next-line no-var
var DSM =
  globalThis.DSM ??
  (globalThis.DSM = (() => {
    // The version of the extension's files. The build stamps it together with manifest.json, and a test keeps
    // the two equal in the source. An extension page reads this file from the folder every time it opens; the
    // background worker keeps the copy it was registered with. So a worker whose VERSION differs from
    // chrome.runtime.getManifest().version is older code than the manifest the browser has loaded.
    const VERSION = "1.7.0";

    // Same categories as the Windows app.
    const CATEGORIES = {
      Video: "mp4 mkv avi mov wmv flv webm m4v mpg mpeg 3gp ts m2ts vob",
      Audio: "mp3 flac wav aac m4a ogg opus wma aiff",
      Documents: "pdf doc docx xls xlsx ppt pptx txt rtf odt ods odp epub csv",
      Archives: "zip rar 7z tar gz tgz bz2 xz zst iso cab",
      Software: "exe msi msix msixbundle appx appxbundle apk dmg pkg deb rpm appimage",
      Images: "jpg jpeg png gif webp bmp tif tiff svg heic psd",
    };
    const byExtension = new Map();
    for (const [category, list] of Object.entries(CATEGORIES)) {
      for (const ext of list.split(" ")) byExtension.set(ext, category);
    }
    // Extensions of scripts that usually *serve* a file rather than being one.
    const PAGE_LIKE = new Set(["php", "asp", "aspx", "jsp", "cgi", "html", "htm", "do", "action", "pl"]);

    const DEFAULTS = {
      enabled: true, // catch downloads started in the browser
      videoButton: true, // show "Download video" over videos
      fileTypes: [CATEGORIES.Video, CATEGORIES.Audio, CATEGORIES.Archives, CATEGORIES.Software, "pdf epub bin img"].join(" "),
      minSizeKb: 0, // leave smaller downloads to the browser
      localPort: 9614, // the cross-platform (Node.js) app's local API
    };

    const extensionOf = (name) => {
      const match = /\.([a-z0-9]{1,10})$/i.exec(name ?? "");
      const ext = match ? match[1].toLowerCase() : null;
      return ext && !PAGE_LIKE.has(ext) ? ext : null;
    };

    const nameFromUrl = (url) => {
      try {
        const last = new URL(url).pathname.split("/").filter(Boolean).pop() ?? "";
        return decodeURIComponent(last);
      } catch {
        return "";
      }
    };

    // ---- Is the browser running the files that are on disk? ---------------------------------------
    const MAX_RELOADS = 3; // reloads tried for one version before the extension stops and says so
    const RELOAD_GAP_MS = 60 * 1000; // and never two of them within a minute

    /** [1, 4, 0, 0] for "1.4" or "1.4.0"; null for anything but one to four whole numbers (all a manifest allows). */
    const parseVersion = (text) => {
      if (typeof text !== "string" || !/^\d{1,9}(\.\d{1,9}){0,3}$/.test(text)) return null;
      const parts = text.split(".").map(Number);
      while (parts.length < 4) parts.push(0);
      return parts;
    };

    /** -1, 0 or 1 by number, so "1.10.0" is newer than "1.9.0" and "1.4" equals "1.4.0". null when either isn't a version. */
    const compareVersions = (a, b) => {
      const x = parseVersion(a);
      const y = parseVersion(b);
      if (!x || !y) return null;
      for (let i = 0; i < 4; i++) if (x[i] !== y[i]) return x[i] < y[i] ? -1 : 1;
      return 0;
    };
    const differs = (a, b) => (compareVersions(a, b) ?? 0) !== 0; // two real versions that are not the same

    /**
     * What the background worker should do about its own version. Pure: every fact is passed in.
     *   running   chrome.runtime.getManifest().version, the manifest the browser has loaded
     *   code      VERSION of the code that is asking
     *   disk      { manifest, code } read from the extension's folder just now; null when it can't be read
     *   bundled   the version of the extension in the app's folder, from the native host (null: an older app)
     *   app       the app's version, from the native host's ping (null: no app)
     *   unpacked  loaded from a folder ("Load unpacked", a temporary add-on); false for a store copy
     *   tries     { target, count, lastAt }: reloads already tried, or null
     * Returns { state, target }:
     *   current    nothing to do
     *   reload     the folder holds other files than the browser runs: reload to load them
     *   copying    the folder is being written (its files disagree with each other): look again shortly
     *   waiting    a reload for this version was tried less than a minute ago
     *   stuck      reloading did not help three times: the user has to reload it, or restart the browser
     *   elsewhere  the app ships a newer extension than this folder holds: it was added from another folder
     *   store      a store copy older than the app: the browser updates it by itself
     */
    function selfUpdate({ running, code, disk = null, bundled = null, app = null, unpacked = true, tries = null, now = Date.now() }) {
      const expected = parseVersion(bundled) ? bundled : parseVersion(app) ? app : null;
      const behind = expected !== null && compareVersions(expected, running) > 0;
      if (!unpacked) return { state: behind ? "store" : "current", target: behind ? expected : null };

      const mixed = disk !== null && disk.code != null && compareVersions(disk.code, disk.manifest) !== 0;
      let target = null;
      if (differs(code, running)) target = running; // the browser took the new manifest but kept the old worker
      else if (disk !== null && differs(disk.manifest, running)) target = disk.manifest;
      if (target !== null) {
        if (mixed) return { state: "copying", target };
        if (tries && compareVersions(tries.target, target) === 0) {
          if (tries.count >= MAX_RELOADS) return { state: "stuck", target };
          if (now - tries.lastAt < RELOAD_GAP_MS) return { state: "waiting", target };
        }
        return { state: "reload", target };
      }
      return behind ? { state: "elsewhere", target: expected } : { state: "current", target: null };
    }

    return {
      VERSION,
      CATEGORIES,
      DEFAULTS,
      parseVersion,
      compareVersions,
      selfUpdate,
      isHttp: (url) => /^https?:\/\//i.test(url ?? ""),
      baseName: (path) => (path ? path.split(/[\\/]/).pop() || "" : ""),
      // The browser's totalBytes when it knows the size (it is -1 or 0 when not); undefined is left out of a message.
      knownSize: (bytes) => (Number.isSafeInteger(bytes) && bytes > 0 ? bytes : undefined),
      extensionOf,
      nameFromUrl,
      categoryOf: (name) => byExtension.get(extensionOf(name) ?? "") ?? "Other",
      fileTypes: (text) => new Set(String(text).toLowerCase().split(/[\s,;.]+/).filter(Boolean)),
      // Which browser this is, for the app's Options → Browser. It never guesses Chrome for an unknown
      // Chromium browser: anything it can't tell is "Other".
      browserName(nav = globalThis.navigator) {
        const brands = nav?.userAgentData?.brands;
        if (Array.isArray(brands)) {
          const names = brands.map((b) => b?.brand);
          if (names.includes("Brave")) return "Brave";
          if (names.includes("Microsoft Edge")) return "Edge";
          if (names.includes("Google Chrome")) return "Chrome";
          return "Other";
        }
        return /Firefox\//.test(nav?.userAgent ?? "") ? "Firefox" : "Other";
      },
      async settings() {
        return { ...DEFAULTS, ...(await chrome.storage.local.get(Object.keys(DEFAULTS))) };
      },
      // The same rule as public/format.js (a test keeps the two copies together): three significant
      // digits with zeros kept, so "6.00 MB" never jumps to "6 MB". Nothing for an unknown size.
      formatBytes(bytes) {
        if (!(bytes > 0)) return "";
        const units = ["B", "KB", "MB", "GB", "TB"];
        let value = bytes;
        if (value < 1024) return `${Math.round(value)} B`;
        let unit = 0;
        for (;;) {
          value /= 1024;
          unit++;
          const decimals = value < 9.995 ? 2 : value < 99.95 ? 1 : 0;
          const text = value.toFixed(decimals);
          if (Number(text) < 1024 || unit === units.length - 1) return `${text} ${units[unit]}`;
        }
      },
    };
  })());
