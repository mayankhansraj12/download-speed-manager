# Changelog

Every release needs a section here before it is tagged: the release workflow publishes the section
for that version as the GitHub Release notes, and refuses to release a version that has none.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/): MAJOR for breaking changes (for example to settings or the
command line), MINOR for new features, PATCH for fixes.

## [Unreleased]

## [1.9.2] - 2026-12-22

### Fixed

- **A file in use no longer costs a download** (Windows app and Node.js engine). When another program, such
  as a virus scanner or a backup, held a download's progress file at the wrong moment, the download started
  over from the beginning, and in rare cases the finished file was wrong although it said it was complete.
  Now the app tries again for two seconds. If that doesn't help, the download stops, says why, and keeps
  everything: resume it to go on. It starts over only when you ask for that.
- If a download started over by itself in an earlier version and you need to be sure of the file, compare
  its checksum with the one on the website, or download it again.
- **The download list and the settings are never replaced by empty ones** (both). A list or settings file
  that can't be read is left as it is. The Windows app says so, reads it as soon as it can, and keeps what
  you add meanwhile. The Node.js engine doesn't start until its list can be read. A damaged file is kept
  under another name.
- **A list that can't be saved when the Windows app closes** is kept in a file of its own, and the next start
  uses it.
- **Downloads that started over after a pause** (both). When a connection had not received anything yet, or
  (Windows app) a range was split just as it was written, the next resume refused the saved progress. Such
  downloads now continue, also those paused in an earlier version.
- **A finished file gets a free name** (Windows app), also when the name was taken in the last moment, and
  waits when another program holds the file.
- **Cancel** (Node.js engine). Resuming, cancelling or removing a download while its files are still being
  deleted always ends the way you asked last. A file in use there no longer stops the server.

## [1.9.1] - 2026-12-22

### Fixed

- **Updates** (Windows app). The installer of an update is always saved under a plain file name inside
  its own folder, and in a fresh folder when the usual one can't be emptied. Nothing else can sit next to
  it when it runs.
- **Command line** (Node.js engine). The saved path and error messages are printed without control
  characters, like every other line.

### Changed

- Housekeeping after a code scan of the whole project: how paths are joined, how a few resources are
  released, and small clean-ups in the tests. Nothing you see or use changes.

## [1.9.0] - 2026-12-11

### Added

- **Several networks at once** (Windows app). A PC with more than one way to the internet, such as
  broadband and a phone plugged in, or Ethernet and Wi-Fi on two lines, can use them together for one
  download, so their speeds add up. Turn it on in **Options → Networks** and tick the networks to use. It
  is off until you do.
- The network Windows chooses carries every download as before. The ticked networks are added to
  downloads with 16 MB or more to go, each with its own **Connections per download** (64 connections in
  all at most). A server's limit on connections is kept per network.
- Before a network carries any of a file, the app checks that the server gives the same file over it:
  the same size, the same version, and the same bytes as the part already on disk. If not, that network is
  not used for that download, and the progress window says why. A network that fails later is rested and
  tried again; it never fails or pauses the download.
- **Metered networks** (mobile data, hotspots, and every phone) are used only with **Use metered networks
  too**, and never while a speed limit is set. The status bar shows how much mobile data was used.
- **A VPN is never bypassed.** While Windows sends downloads through a VPN, or through a proxy, no other
  network is used.
- The list shows "Downloading, 2 networks"; the progress window has a **Networks** row and a **Network**
  column in its connection list; the status bar shows each network's speed. Screen readers are told once
  when a download starts or stops using a network.
- **Downloads → Use one network only**, for a download whose site ties it to one address.

### Changed

- Options has a new section, **Networks**.

The Node.js engine and the web interface download over the network the system chooses, as before.

## [1.8.0] - 2026-12-11

### Added

- **Checksums.** Give a download the checksum its website shows (**New download → Checksum**, or
  **Downloads → Checksum…** at any time) and the finished file is compared with it before it gets its name.
  SHA-256, SHA-384 and SHA-512 are read in every form they are usually copied in, also as a line of a
  checksum file or the output of `certutil`; **Paste** takes one from the clipboard. MD5 and SHA-1 are
  accepted too, with a note that they only show the file arrived undamaged.
- The list says what was found: **Complete, verified** or **Complete, intact** in green, **Checksum
  doesn't match** in red, **Complete, not verified** in yellow. Properties, the completion dialog and the
  notification say whose checksum the file was compared with.
- A file that doesn't match is **kept**. Nothing is deleted or downloaded again by itself: the completion
  dialog and the Checksum window offer **Download again…** and **Delete file…**, and opening the file
  from the app asks first.
- Checksums that servers publish are used without asking: the `Repr-Digest`, `Digest`, `x-goog-hash` and
  (for a reply with the whole file) `Content-Digest` and `Content-MD5` headers, also when the download's
  own site names the checksum and sends the download on to a mirror; and, for programs, archives and disc
  images, a checksum file next to the address (`name.sha256`, `SHA256SUMS`, `checksums.txt`,
  `SHA256SUMS.txt`, `name.sha512`). That search sends neither the download's sign-in nor its link's token,
  and **Options → Save to** turns it off. A file is called "verified" only against a checksum you gave or
  its own site named; a match with what its server says is called "intact".
- **The SHA-256 of any finished file**: **Downloads → Checksum…**, **Check now**, **Copy**. Properties
  shows it once it is known.
- While a file is checked the list shows **Verifying… 42%**. **Pause** (in the progress window: **Skip
  check**) ends the check and keeps the finished download; **Check now** does it later. A download that is
  only being checked no longer counts against **Downloads at the same time**.
- `--checksum <value>` on the command line.
- Node.js engine and web interface: `checksum` when a download is added or changed, `POST
  /api/downloads/<id>/verify`, the digest headers, a checksum field and **Verify** and **Copy SHA-256**
  buttons in the page, and `--checksum` on the command line (exit code 3 when the file doesn't match).

### Changed

- A download whose transfer is done is finished only after its checksum was compared, when it has one.
  On a large file that takes a moment: about a second per gigabyte on a fast drive, longer on a hard disk.
- Node.js engine: the progress file is no longer written once the transfer is done.

## [1.7.0] - 2026-12-11

### Added

- A scheduler. **Options → Scheduler** starts the downloads at a time and pauses them at another, every
  day, on the days you choose, or once. A start does what **Resume all** does, so downloads added with
  **Download later** wait for it. If the PC was asleep or the app wasn't running at that time, the start
  runs when they are back, as long as the pause time hasn't passed (or within an hour, when there is
  none). A night's run that a restart of Windows interrupts continues afterwards.
- A start time for a single download: tick **Start at** in **New download**, or use **Downloads → Start
  at…**. The download waits, shows "Starts 01:00" in the list, its progress window and Properties, and
  starts by itself.
- Speed limits by time of day (**Options → Connection**): for example 1 MB/s from 09:00 to 18:00 on
  weekdays and no limit at night. During its hours such a limit replaces the overall limit. A limit you
  choose in the speed menu during those hours holds until the schedule's limit changes.
- After the downloads: exit the app, put the PC to sleep, hibernate it or shut it down. **Tools → When
  downloads finish** sets it for one time; **Options → Scheduler** sets it for the runs the schedule
  starts. A countdown of 60 seconds comes first, and Cancel, Esc or Enter stops it. It never happens while
  someone else is signed in to the PC, never closes a program with unsaved work by force, and never
  follows a pause by hand. On battery below 20 %, sleep becomes hibernate. Only what your PC can do is
  offered: a PC with Modern Standby has no "sleep" in the list.
- **Wake the PC from sleep for a start** (off by default). Windows decides whether it wakes; Options
  says what your power plan allows.
- The status bar shows what the schedule does next ("Next start tomorrow 01:00", "Scheduled downloads run
  until 07:00, then hibernate") and a scheduled limit ("Limit 1 MB/s until 18:00 (schedule)").
- Node.js engine: a daily start and stop and speed limits by time of day, through `schedule` in
  `PUT /api/settings` and a small form in the web page.

### Changed

- **Resume all** and `/s` leave a download alone while it waits for a start time of its own.
- The Options window is taller, so the Connection page shows its list of limits without scrolling.
- A copy started with a test data folder (`DSM_DATA_DIR`) never sleeps, hibernates or shuts down the PC
  and arms no wake timer. It shows where it would have.

## [1.6.0] - 2026-12-11

### Added

- **Refresh address.** Many sites hand out download links that stop working after a while. Give such a
  download a new link and it continues where it stopped, instead of starting again: paste the link, or start
  the same download again in your browser while the **Refresh address** window is open, and it is offered
  there. A new address is used only when it gives the same file: the same size, no different version tag or
  date, and the same bytes wherever the part already downloaded is compared.
- **New download** notices when a link is the rest of a download whose link stopped working, and offers to
  continue that download instead.
- **Properties** (Alt+Enter) is a window of its own: the whole address, the page it came from, where the file
  is saved, its size, version tag and dates, and whether a sign-in is saved with it. Every field can be
  reached with Tab, read by a screen reader and copied.
- **Restart from the beginning** in the **Downloads** menu and a download's menu.
- Web interface and Node.js engine: **New address** and **Restart** for a download, the API routes
  `POST /api/downloads/<id>/address` and `/restart`, and `--continue` and `--restart` on the command line.

### Changed

- **Resume never throws away what is already downloaded.** When the address now gives a different file, the
  download stops and says so, and you choose: refresh the address, or restart from the beginning. Before,
  Resume started over without asking.
- A download whose address redirects to a link that expires (GitHub releases, many file hosts) asks for a
  fresh link by itself and carries on.
- A download that fails because its link stopped working says so, and its progress window has a **Refresh
  address** button.
- **Properties** used to open the progress window. That is now **Show progress**.
- The browser extension tells the app the size of a download it hands over, when the browser knows it.

### Security

- A saved sign-in stays with its site. A new address on another site gets none of it, unless the browser
  sends a fresh one with the download.

## [1.5.1] - 2026-12-11

### Fixed

- The browser extension updates itself within about a minute of an app update, and at once when you open
  its menu. It used to take up to 30 minutes. **Check for updates** in the extension's menu now checks the
  extension too.
- After an app update while the browser was closed, the browser could keep running the old extension in
  the background. The extension now notices this and reloads itself. **If your browser was closed during
  this update, open the extension's menu once** to finish it.
- An extension added from a folder the app doesn't update now says so in its menu and shows **!** on its
  icon. **Options → Browser** says when a browser's extension is behind the app.

### Security

- Sign-in cookies and login headers are no longer sent to another site when a download redirects there. Both
  engines kept sending them on every connection after the first.
- The Node.js engine no longer stops when a server sends a broken redirect; the download fails instead.

## [1.5.0] - 2026-12-11

### Added

- Screen readers. Narrator and NVDA now get a name for every button, list and field, read each
  download with its size, progress and status, and read the progress window's bar as a progress bar
  with its value. The sidebar says "Video, 3 downloads", and a progress window's title starts with
  the download's state ("Paused – 45.0% holiday.mp4"). The app says a short sentence when a download
  finishes or fails, when an update is available, after a command such as Pause, and when a search or
  a link check has a result. It never talks while a download is simply running.
- Keyboard. Every command works without a mouse: F6 moves between the search box, the update bar,
  the categories and the list; Shift+F10 or the Menu key opens a download's menu at its row; Space
  pauses or resumes; Alt+Enter opens its properties; Ctrl+C copies its link; Ctrl+Tab changes the
  section in Options; every dialog and the update bar have Alt shortcuts. Tab goes through each window
  in the order it is read, and the focus is always visible.
- Windows contrast themes. The app and the installer use the theme's colours everywhere and never tell
  a state by colour alone. Switching a contrast theme while the app runs rebuilds its windows in the
  new colours.
- A notification when a download fails while the app is in the background.
- A `dpiMode` setting in `settings.json` (no box in Options) to try sharp text on a second screen with
  another scale. The default is unchanged.

### Changed

- Windows' **Text size** setting no longer breaks layouts: columns, rows, menus and dialogs grow with
  the text, and Options scrolls when its page no longer fits.
- Green and yellow status text in the light theme is a shade darker, and red in the dark theme a shade
  lighter, so they stay readable on a selected row. The bottom edge of a text field is darker in the
  light theme.
- A selected download keeps its marker while the list doesn't have the keyboard, and a menu item
  reached with the keyboard has an edge.
- Several downloads that finish together make one notification instead of one each. When a window of
  the app is in front, the screen reader is told instead and nothing pops up.
- Installer: every step is read as "Step 2 of 4: Options, current step", each page is announced when it
  appears, a folder error is read with the folder box, and the window grows with the Text size setting.
- Browser extension: buttons keep the keyboard focus while they send, results are announced, the
  switches and the pressed link filter stay visible in forced colours, and the video button can be
  reached with Tab and stays while it has the focus.
- Web page: each row's buttons name their file ("Pause big.iso"), finished and failed downloads and
  failed actions are announced, and the page no longer scrolls sideways on narrow screens or loses its
  contrast while the app is unreachable.

### Fixed

- A file name with "&" in it lost the "&" in the progress and completion windows.
- The progress bar and the segment map were stops for Tab with nothing to show it.
- Tab went through the buttons of every dialog from right to left.
- Esc now closes a progress window (the download carries on).
- The installer's progress bar was a stop for Tab.

## [1.4.0] - 2026-12-11

### Added

- Downloads wait for the network instead of failing. When the connection drops, a download says
  "Waiting for the network…" and continues by itself when it is back, also after the PC wakes from
  sleep or moves to another network. It gives up after 24 hours without a network, or 10 minutes
  without the server, and you can resume it then.
- The PC stays awake while downloads are running. The screen can still turn off, and closing the lid
  or pressing the power button still puts the PC to sleep. Turn this off in **Options → General**.
- Free disk space is checked before a download starts and while it runs. A file that can't fit is
  refused before anything is downloaded, and **New download** shows how much space is free.

### Changed

- A download that can't reach its server keeps trying for about 12 minutes before it shows an error,
  instead of 2. It keeps its place among the running downloads while it does.
- A download whose first request fails for a moment (a busy server, a name that doesn't resolve right
  away) is tried a few more times before it shows an error.
- Network errors are in plain words, such as "The server didn't answer in time."
- A full disk stops a download at once, with what to do, instead of after two minutes of retries.

### Fixed

- Resuming a download behind a Wi-Fi sign-in page, or after its link expired, no longer replaces the
  part already downloaded with a web page.
- After a short interruption, downloading starts again as soon as the network is back, not up to
  30 seconds later.
- Node.js engine: the same waiting when a server can't be reached, the same check of free space before
  a download starts, and the same fixes. It does not keep the computer awake.

## [1.3.0] - 2026-12-11

### Added

- Finished downloads are marked as coming from the internet, the way browsers mark them. Windows
  SmartScreen then checks downloaded programs, and Office opens downloaded documents in Protected View.
  Windows may ask before it runs a program you downloaded. Turn this off in **Options → Save to**.
  Drives formatted as FAT32 or exFAT can't keep the mark. Files from intranet and trusted sites are
  left unmarked, as browsers leave them.
- **New download** and **Download complete** tell you when a file is a program, and warn when a name is
  made to look like another type, such as "report.pdf.exe". The download list and the Node.js web page
  say so too.

### Changed

- File names sent by servers are cleaned more strictly, in the same way by the app and the Node.js
  engine. Hidden characters are removed, runs of spaces are closed up, long names are shortened to fit
  the folder without losing the extension, and names Windows reserves are avoided.

### Security

- Sign-in cookies saved with unfinished downloads are encrypted with your Windows account, and removed
  as soon as a download finishes. The list from an older version is converted the first time the app
  starts. A list moved to another PC or Windows account still opens, but its downloads resume without
  the sign-in.
- A file that your antivirus or a security policy removes is shown as blocked, not as complete.
- Node.js engine: cookies are removed from the saved list when a download finishes, and on Linux and
  macOS only your account can read the list. They are not encrypted there.

## [1.2.1] - 2026-12-11

### Fixed

- A download no longer fails because one of its connections has trouble. The app carries on with the
  connections that work and tries the missing part again.
- A reply that belongs to a different file is never written to disk. If the file changes on the server
  during a download, the download stops and says so, and **Resume** starts it again.
- A server that accepts a connection and then sends nothing now ends in an error instead of waiting
  for ever.
- Closing the app no longer starts the next queued download on its way out.
- Deleting a download at the moment it finishes now respects "Also delete downloaded files from disk".
- **Options → Browser** shows what is really known for each browser, Brave included: off, ready, the
  extension's own switch is off, or connected. It updates as you tick the box.
- Sizes and speeds keep a steady width ("6.00 MB", "6.03 MB") instead of jumping between "6 MB" and
  "6.03 MB". The status bar shows the speed limit as you chose it ("Limit 1 MB/s").
- Problems on background threads are written to `errors.log` too.
- File names can no longer hide their real extension with invisible characters.
- The progress window says "Waiting for data" for a connection that has gone quiet, instead of
  "Receiving data".
- The app still closes if pausing the downloads fails on the way out.
- Web interface: an unsupported link gets a clear message instead of a server error, a cancelled
  download no longer shows its old progress, and stopping the server no longer starts a queued download.

### Changed

- The app, the browser extension and the Node.js engine report the same version number.
- A copy started with `DSM_DATA_DIR` no longer changes the browser registration or the
  start-with-Windows entry.

## [1.2.0] - 2026-11-19

### Changed

- A polished look across the app, installer, browser extension and web interface: clearer selection,
  hover and focus states, rounded controls, brand-blue buttons with readable contrast, and consistent
  spacing in the dark and light themes.
- Main window: a themed search box (Ctrl+F to search, Esc to clear), readable selected rows, full dates,
  long names shortened in the middle so the extension stays visible, and helpful messages when a list is
  empty.
- Setup: full keyboard support (Enter, Esc and Alt shortcuts), clearer notices, and layouts that scale
  properly on high-DPI screens.
- Browser extension: restyled status and update banner, a link picker that keeps its header and
  Download bar in view, and clearer empty states and errors.
- Web interface: no sideways scrolling on phones, keyboard focus is kept after actions, and states are
  colour-coded the same way as in the app.

### Fixed

- Pressing Enter on the first page of setup closed it instead of moving on.
- A double-click on Download in the web interface added the download twice.
- In the extension, a long file name pushed the popup's Download buttons out of view, and the
  "Download video" button could spill past the edge of the video.

## [1.1.0] - 2026-11-19

### Added

- Updates in the browser extension: the toolbar icon shows when a new version is out, the popup has a
  one-click **Update** button and a **Check for updates** link, and the extension reloads itself after the
  app has installed its new files.
- **Options → Updates**: choose how often to check (every hour, 6 hours or day) and see when the last
  check ran.
- **Check for updates** and **Install update** in the notification-area menu, and `--update` on the
  command line.

## [1.0.0] - 2026-11-19

### Added

- Windows app: multi-connection downloads (1–32 connections per file) with dynamic segment takeover,
  stall recovery, connection-cap detection (HTTP 429/503), pause and resume, and per-download and
  overall speed limits.
- Main window with categories, colour-coded states, a progress window per download, a notification-area
  icon, taskbar progress, and dark, light and system themes.
- Installer with Start menu and desktop shortcuts, an entry in Settings → Apps and an uninstaller;
  a portable zip for running without installing.
- Browser extension for Chrome, Edge and Firefox: catches downloads, adds a "Download video" button
  over single-file videos, and picks links from a page. It talks to the app through native messaging.
- Clipboard catching that ignores links restored to the clipboard by dictation tools such as Wispr Flow,
  and content that other apps mark as private.
- Automatic updates from GitHub Releases. Update information is signed (ECDSA P-256) and the installer is
  checked against its published SHA-256 before it runs. Downloads continue after the update.
- Node.js engine and web interface for other platforms.
