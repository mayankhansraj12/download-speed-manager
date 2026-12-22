# Download Speed Manager for Windows

A native Windows download manager (C# / .NET 10 WinForms) that works the way classic Windows download
managers do: a main window with categories, a progress window per download, a notification-area icon,
link catching from the clipboard and the browser, and a command line compatible with IDM's switches.
The design and artwork are original; no IDM code, images or branding are used.

For an overview, screenshots and downloads, see the [main README](../README.md). This page is the
detailed reference for the Windows app.

## Themes

The dark theme is the default. *Options → General → Theme* switches to Light or follows Windows (System).

### Colours

Status colours follow the convention Windows uses for progress, the same green, yellow and red that
taskbar buttons and File Explorer copy dialogs show:

| Colour | Meaning | Where |
|---|---|---|
| Green | Running fine, or done | Downloading and Complete status, a file that matches its checksum, progress bars and segment maps, *Resume* and *Start download* / *Open* buttons, "Receiving data", resume supported, a browser whose extension is connected, live speed |
| Yellow | Paused, waiting or limited | Paused, Queued and Connecting status, waiting for the network or the server, Unfinished, *Pause* / *Pause all*, waiting to retry, "can't resume", an active speed limit, a download that waits for its start time, a browser that is ready but hasn't heard from its extension yet, a file that was not checked against its checksum |
| Red | Failed or destructive | Error and Cancelled status, a file that doesn't match its checksum, *Delete* and *Stop*, error messages, a browser that isn't set up |
| Blue | Brand and selection | Logo, *Add URL*, the selected category, *OK* buttons |

The app's taskbar button and every progress window's taskbar button show progress in the same colours:
green while downloading, yellow when paused or when every running download waits for the network, and red after an error.

Colour never carries a state alone: the Status column, the window titles and the icons' shapes say it in words too.
In a Windows contrast theme the app uses that theme's colours everywhere (whatever theme Options says), selected
rows use the theme's selection colours, and states are told by their words. Switching a contrast theme while the
app runs rebuilds the main window and the open progress windows in the new colours.

## Keyboard and screen readers

Every command works from the keyboard, and Tab goes through each window in the order it is read. Narrator and
NVDA get a name for every control, read each download with its size, progress and status, and read the progress
window's bar as a progress bar. The app says a short sentence when a download finishes or fails, when an update is
available, and after a command such as Pause; never while a download is simply running. Windows' **Text size**
setting is followed: columns, rows, menus and dialogs grow with the text.

| Key | Where | Does |
|---|---|---|
| F6, Shift+F6 | Main window | Next or previous part: search box, update bar (when shown), categories, downloads |
| Ctrl+F | Main window | Search box |
| Tab, Shift+Tab | Main window | Update bar buttons (when shown), categories, downloads |
| Shift+F10, Menu key | Download list | The download's menu, at the focused row |
| Enter | Download list | Open the file, or the progress window |
| Alt+Enter | Download list | Properties |
| Space | Download list | Pause what runs in the selection; if nothing runs, resume |
| Delete | Download list | Delete… |
| Ctrl+C | Download list | Copy the link |
| Ctrl+A | Download list | Select all |
| Esc | Search box | Clear, then back to the list |
| Esc | Progress window | Close the window; the download carries on |
| Esc | Properties, Refresh address, Checksum | Close the window |
| Ctrl+Tab, Ctrl+Shift+Tab, Ctrl+Page Down, Ctrl+Page Up | Options | Next or previous section |
| Up, Down | A time field | A quarter of an hour later or earlier |
| Enter, Delete | Options → Connection, the list of limits | Edit or remove the selected limit |
| Enter, Esc | The countdown before an action after the downloads | Cancel |
| Alt+letter | Every dialog, the update bar | The underlined letter of a button, check box or field |

## Install

1. Download **`DownloadSpeedManager-Setup-<version>.exe`** from the repository's **Releases** page and run it.
   To build it yourself, run `powershell -ExecutionPolicy Bypass -File windows\build.ps1`. The installer is
   then in `dist\`, but a copy you build has no update source.
   - The wizard (Welcome → Options → Install → Finish) installs for your Windows account only, without
     administrator rights, to `%LOCALAPPDATA%\Programs\Download Speed Manager`. You can choose another folder.
   - It adds a Start menu shortcut (a desktop shortcut is optional) and an entry in **Settings → Apps** with
     the icon, version, size and an **Uninstall** button.
   - Running a newer setup updates in place: the app is closed cleanly first (downloads pause and resume
     later), and your settings and download list are kept.
   - Uninstalling removes the app, its shortcuts, start-with-Windows entry and browser registration.
     Downloaded files are never touched; your settings are deleted only if you tick the box.
   - Requires the free [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). If it's
     missing, Windows offers the download when setup starts.
   - Silent use for scripts: `Setup.exe /S [/D=folder] [/desktop | /nodesktop] [/run]`, and
     `"%LOCALAPPDATA%\Programs\Download Speed Manager\Uninstall.exe" /uninstall /S [/removedata]`.
     Without `/desktop` or `/nodesktop`, a silent install keeps the desktop shortcut as it is.
2. Prefer not to install? `DownloadSpeedManager-<version>-portable.zip` runs from any folder. It tells you
   about new versions but can't install them itself.
3. Add the browser extension (see below).

## Browser extension

The extension in `extension\` (also installed next to the app) connects Chrome, Edge, Brave and Firefox
to the app. Like IDM's integration, it talks to the app through native messaging: the browser starts
`DownloadSpeedManager.exe` as a small host, which hands everything to the running app and starts the app
if needed. No local web server is involved.

| Feature | What it does |
|---|---|
| Catch downloads | Downloads you start in the browser go to the app's *New download* dialog, with cookies and referrer carried over. File types and a minimum size are configurable. Links with no visible type, which is common on file hosts, are caught too. If the app isn't installed, the browser downloads as usual. |
| <kbd>Alt</kbd>+click | Hold Alt while clicking a link to let the browser download it. |
| Download video | A button over videos that come from a single downloadable file, like *Save video as*. Streamed or protected video (HLS/DASH/DRM) is not offered. |
| Right-click menu | *Download with Download Speed Manager* (links), *Download this video or audio…*, and *Download all links…* (page or selection). |
| Link picker | Lists every link on a page, filtered by type (All files, Video, Audio, Documents, Archives, Software, Images), with files pre-selected. *Download N* queues them in the app in one go, without a dialog for each. |
| Toolbar popup | Connection status: green when connected, yellow when paused, red when the app isn't found. Also on/off switches, video and audio found on the page, the link picker, and settings. |

**Install it:** open `chrome://extensions` (or `edge://extensions`), turn on **Developer mode**, choose
**Load unpacked** and select the `extension` folder inside the install folder. The extension's ID is fixed
(`glhkcjbcocbmlopkkbepbchghfkmplob`), so the app recognises it. Firefox:
`about:debugging#/runtime/this-firefox` → **Load Temporary Add-on** → `extension\manifest.json`.

## What it does

| Feature | How |
|---|---|
| Multi-connection downloads (1–32 per file) | Byte-range requests over real HTTP/1.1 connections, written to a pre-sized sparse `.part` file |
| Finishes fast, no "stuck at 99%" | Speed-aware takeover: an idle connection takes over the tail of the segment that would finish last, cut so both finish together |
| Waits for the network | A download whose network or server goes away says *Waiting for the network…* or *Waiting for the server…* and continues by itself, also after sleep or a change of network. See [When the network goes away](#when-the-network-goes-away) |
| Keeps the PC awake | While downloads run, Windows doesn't put the PC to sleep by itself; the screen can still turn off. **Options → General** turns it off |
| Checks free disk space | A file that can't fit is refused before anything is downloaded; *New download* shows the free space; a running download stops cleanly when the disk fills up |
| Survives bad connections | Silent connections are reconnected after 6 s; a connection that keeps failing hands its part back while the others carry on; servers that refuse extra connections (HTTP 429/503) get fewer, re-tested every 10 s |
| Pause / resume, even after a restart or crash | Progress is kept in a `.part.dsm` file next to the download; ETag/Last-Modified guard against changed files, and Resume never discards progress without asking |
| Several networks at once | With two separate ways to the internet (broadband and a phone on USB, Ethernet and Wi-Fi on two lines), a large download also uses the networks ticked in **Options → Networks**, and their speeds add up. Off until you turn it on. See [Several networks at once](#several-networks-at-once) |
| Refresh address | A download whose link stopped working takes a new one, pasted or from the browser, and continues from what is on disk when it is the same file. See [When a link expires](#when-a-link-expires) |
| Checksums | Give a download the checksum its website shows (*New download → Checksum*, **Downloads → Checksum…**, `--checksum`); the finished file is compared with it before it gets its name. Checksums servers publish are used by themselves. See [Checksums](#checksums) |
| SHA-256 of any finished file | **Downloads → Checksum…**, **Check now**, **Copy**; Properties shows it once it is known |
| Properties | **Alt+Enter** on a download: its whole address, the page it came from, where it is saved, size, version tag and dates, in fields Tab reaches and that can be copied. **Show progress** opens the progress window |
| Queue | Set how many downloads run at once; *Download later* adds paused |
| Speed limits | Overall (toolbar, tray), per download (progress window), and by time of day (**Options → Connection**) |
| Scheduler | Start the downloads at a time and pause them at another, every day, on chosen days or once (**Options → Scheduler**). See [The scheduler](#the-scheduler) |
| Speed limits by time of day | Up to eight, each with days, from, to and a limit; during its hours a rule replaces the overall limit |
| After the downloads | Exit the app, or sleep, hibernate or shut down the PC, after a countdown you can cancel: for one time (**Tools → When downloads finish**, the tray menu) or after scheduled runs (**Options → Scheduler**) |
| Start at | One download waits for a time of its own: **Downloads → Start at…**, the row's menu, or **Start at** in *New download* |
| Categories | Video, Audio, Documents, Archives, Software, Images; optionally saved into matching subfolders |
| Browser capture | Extension → native-messaging host → running app, which shows the *New download* dialog with cookies and referrer carried over |
| Clipboard catching | Copy a link to a downloadable file and the *New download* dialog appears |
| Notification area | Keeps running when the window is closed; tray menu for add, pause all, speed limit, exit |
| Start with Windows | Optional, per user |
| IPv4 first | Like IDM; IPv6 is used automatically when IPv4 fails |
| Marked like browser downloads | Finished files get the `Zone.Identifier` mark (Mark of the Web) before they take their final name, then Windows and the antivirus check them; a file they remove is shown as blocked. Intranet and trusted sites are left unmarked, as browsers do. **Options → Save to** turns it off |
| Honest file names | Hidden and direction characters are removed, runs of spaces close up, reserved names get a `_`, and long names are shortened to fit the folder without losing the extension. *New download* and *Download complete* say when a file is a program, or a program named to look like another type |
| Private sign-ins | Cookies and Authorization headers saved with unfinished downloads are encrypted for your Windows account (DPAPI) and tied to the site; they are removed when the download finishes |
| Dark and light themes | Windows 11-style colours with a blue accent; dark title bars, menus, lists and dialogs |

## When the network goes away

- **No network** (Wi-Fi off, cable out, sleep): the download stops its connections within seconds and says
  *Waiting for the network…*. It keeps its place among the running downloads.
- **The server can't be reached** while the network works: after about two minutes of retries the download
  says *Waiting for the server…*.
- While waiting it asks its own server again after 2, 4, 8 and 16 seconds, then every 30 seconds, and at once
  when Windows reports a change of network or the PC wakes up. It continues only when the reply is the same
  file; a Wi-Fi sign-in page never replaces what was downloaded.
- It gives up after 24 hours without a network (time asleep doesn't count) or 10 minutes without the server.
  The partial file stays, and **Resume** continues from there.
- **Keep the PC awake** (**Options → General**) stops Windows from sleeping by itself while downloads run. It
  can't stop a sleep you ask for: closing the lid, the power button or *Start → Sleep* still put the PC to
  sleep, and a laptop on battery with Modern Standby may sleep a few minutes after its usual time. The request
  is released after 5 minutes of waiting for the network, and while battery saver is on.

## When a link expires

Many sites hand out download links that stop working after minutes or hours. Such a download fails with an error
like *HTTP 403*, and its progress window offers **Refresh address…** (also in the **Downloads** menu, the
download's menu and Properties). Three ways to give it a new link:

- **Paste it** into the **Refresh address** window and press **Continue download**.
- **Start the same download again in the browser** while that window is open: instead of a new download, it
  appears in the window with the site it came from. **Open the page it came from** opens the page when the
  download remembers one. Continuing always takes one press; a download from another site says so.
- **Add the link as usual**: when *New download* finds that it can hardly be anything but the rest of a download
  whose link stopped working (the same site, size and name), it offers **Continue that download**.

The new link is used only when it gives the same file:

- the same size;
- no version tag (ETag) or date (Last-Modified) that differs from what was downloaded;
- the same bytes wherever the downloaded part is compared: 8 samples of 16 KB when the version tags agree, 24
  when the server gives none to compare.

Otherwise nothing changes, and the window says which rule failed. A saved sign-in stays with its site: a new link
on another site gets none of it, unless the browser sends a fresh one with the download.

**Resume** no longer starts over when the address gives a different file: the download stops and says so, and the
part stays on disk. Refresh the address, or choose **Restart from the beginning…**, which asks first. A download
whose address redirects to a link that expires (release downloads on GitHub, many file hosts) asks its own address
for a fresh one by itself and carries on.

## The scheduler

**Options → Scheduler** has the times, the days and what follows; **Options → Connection** has the limits by time of day.

- **A start** does what **Resume all** does: everything paused or failed is queued, except a download that waits for
  a start time of its own. **A pause** does what **Pause all** does.
- **The PC was asleep, or the app wasn't running**, at the start time: the start runs when they are back, as long as
  the pause time hasn't passed, or within an hour when there is no pause time. A start that is too late is skipped,
  and that is said to someone who is in the app. A pause time that passed while the PC slept pauses what runs when
  it wakes; one that passed before the app started pauses nothing.
- **A restart of Windows** in the middle of a night's run: the run continues when the app is back, while its time
  lasts. **Exit** ends a run; the next start of the app continues nothing.
- **An edit** counts from now: ticking "Start at 01:00" at 01:30 starts nothing tonight. Daylight saving runs every
  start once, and a clock put back a few minutes repeats nothing.
- **Only once (the next time)** means the next time that time comes; the boxes untick themselves afterwards.
- **Limits by time of day** replace the overall limit during their hours, also when they are higher, so "no limit at
  night" works. When two cover the same time, the one higher in the list applies. A limit chosen in the speed menu
  during those hours holds until the schedule's limit changes. A download's own limit still applies when it is lower.
- **When those downloads have finished** (Options) applies to runs the schedule started. **Tools → When downloads
  finish** is for one time and anything downloading, and comes first. Either is due when the last download finishes
  or fails with nothing left waiting, or when the pause time pauses a scheduled run. Never after a pause or a delete
  by hand.
- **The countdown** lasts 60 seconds; **Cancel** is the default button, so Enter, Esc and the window's X cancel. A
  countdown the PC slept through does nothing.
- **Nothing is forced.** With someone else signed in to the PC nothing happens, and a notice says why. A program with
  unsaved work makes Windows ask, and the PC stays on until someone answers. On battery below 20 %, sleep becomes
  hibernate. Only what the PC can do is offered: a PC with Modern Standby has no "sleep" in the lists.
- **Wake the PC from sleep for a start** asks Windows to wake the PC half a minute before the next start, on mains
  power only. Windows decides; the line under the box says what the power plan allows:

| The line under the box | Means |
|---|---|
| Windows allows this on mains power | "Allow wake timers" is on for mains power. A PC that is shut down is not woken |
| Windows is set not to allow it | "Allow wake timers" is off: Control Panel, Power Options, Change plan settings, Change advanced power settings, Sleep |
| Windows is set to allow only its own wake timers | "Important wake timers only": the app's timer probably doesn't count |
| This PC has no sleep or hibernate to be woken from | Nothing to wake from |

The app must be running at the start time: turn on **Start Download Speed Manager when Windows starts**. A copy started
with `DSM_DATA_DIR` never sleeps, hibernates or shuts down the PC and arms no wake timer; it says where it would have.

## Several networks at once

**Options → Networks** turns it on and lists the other networks of this PC, each with what it is good for: "internet
access", "same router as Wi-Fi: no extra speed", "metered (mobile data)", "a virtual network of this PC", "no internet
access (it may need a sign-in)". The line above the list names the network Windows sends downloads over; that stays as
it is. Nothing is ticked until you tick it; turning the feature on ticks what can be used as it is.

- **Which downloads**: those that can be resumed, have 16 MB or more to go and would still take ten seconds or more.
  Each ticked network gets the download's own **Connections per download**, 64 connections in all at most.
- **The check first**: the download's address is asked over the network, and its size, version and two samples of
  what is already on disk (eight without a version) must match. Otherwise the network is not used for that download.
- **Trouble on a network is its own**: it rests for 30 seconds, doubling to 5 minutes, and is looked at again when
  Windows reports a change of network. It never pauses or fails the download. When the network Windows chose dies
  under a running download, the other networks finish it.
- **Metered networks** (phones, mobile modems, every network Windows calls metered) need **Use metered networks too**
  and are never used while a speed limit is set. The status bar shows the mobile data used.
- **No VPN is bypassed**: while Windows sends a download's server through a VPN, a virtual adapter or a proxy, no
  other network is used for it. Extra networks connect over IPv4.
- **What you see**: the list says "Downloading, 2 networks"; the progress window has a **Networks** row with each
  network's speed or why it isn't used, and a **Network** column in its connection list; the status bar shows each
  network's speed. A screen reader is told once when a download starts or stops using a network.
- **Downloads → Use one network only** (also in the row's menu) keeps one download to the network Windows chooses,
  for a site that ties a sign-in to one address. Properties says so.

## Checksums

A checksum proves as much as its source, so the app keeps the source with the value and names it in every sentence.

| Where the checksum comes from | A match is called |
|---|---|
| You: *New download → Checksum*, **Downloads → Checksum…**, or `--checksum` | **Complete, verified** |
| The link's own site, in a digest header while it sends the download on to a mirror | **Complete, verified** |
| The server that sends the file: `Repr-Digest`, `Digest`, `x-goog-hash`; `Content-Digest` and `Content-MD5` on a reply with the whole file | **Complete, intact** |
| A checksum file next to the address: `name.sha256`, `SHA256SUMS`, `checksums.txt`, `SHA256SUMS.txt`, `name.sha512` | **Complete, intact** |

- **What is read**: SHA-256, SHA-384 and SHA-512 as they are usually copied (plain, `sha256:…`, a line of
  `SHA256SUMS`, `certutil`'s or `Get-FileHash`'s output, base64). MD5 and SHA-1 are checked too, with a note: a
  match shows the file arrived undamaged, not that nobody replaced it on purpose, so it is never called verified.
  **Paste** reads the clipboard only when it is pressed.
- **When**: once the transfer is done, the file is read once while it still has its `.part` name, before the mark
  from the internet, its name and Windows' own check. About a second per gigabyte on a fast drive, minutes for a large
  file on a hard disk. The list shows *Verifying… 42%*; one file is read at a time, and a download being checked
  doesn't count against **Downloads at the same time**. A download with one connection is hashed while it is written.
- **Stopping**: **Pause** (in the progress window **Skip check**), **Pause all**, a scheduled pause and **Exit** end the
  check and keep the finished file: *Complete, not verified*, in yellow. **Check now** does it later. A file another
  program holds for more than two seconds is not verified either; the download is never failed for it.
- **A file that doesn't match** is red, *Checksum doesn't match*, and stays under its name. Nothing is deleted or
  downloaded again by itself: the completion dialog and the Checksum window offer **Download again…** and **Delete
  file…**, each after a question, and opening the file from the app asks first. If the value you gave was wrong,
  correct it in the Checksum window: the file isn't read again.
- **The Checksum window** (**Downloads → Checksum…**, the row's menu, Properties' **Checksum…**): the expected value,
  the SHA-256 of the file with **Copy**, and **Check now**, which with an empty field works out the SHA-256 of any
  finished file. A file changed on disk since it was checked is noticed by its size and time when the window opens.
- **The search for checksum files** runs only for programs, archives and disc images that have no checksum yet, after
  the transfer: five small requests to the download's own server, within four seconds, with the browser's name and
  without the sign-in, the page or the link's query. **Options → Save to** turns it off.

## Updates

Installed copies keep themselves up to date from this repository's GitHub Releases.

| Where | What it does |
|---|---|
| Automatically | 20 seconds after start, then every hour, 6 hours or day (**Options → Updates**) |
| Update bar | Appears at the top of the window when a newer version is out: **Install update**, **What's new**, **Later** |
| **Help → Check for updates**, the notification-area menu, **Options → Updates → Check now** | Check right away; the tray menu also gets **Install update** when one is waiting |
| Browser extension | The toolbar icon shows **↑**; the popup's **Update** button installs it. **Check for updates** in the popup checks the extension too |
| `DownloadSpeedManager.exe --update` | Check and install from a script |

Every update is checked against the release's signature and the installer's SHA-256, installed
silently, and followed by a restart that continues the downloads that were running. The extension's
files are part of the app, so they update in the same step, and the extension reloads itself within
about a minute of seeing the new files, also when the browser was closed during the update. **Options →
Browser** names a browser whose extension is still behind, and says why. **Options → Updates** can turn automatic checks off, or let updates install
without asking whenever nothing is downloading. Nothing besides these requests is sent anywhere.

## Command line

The app accepts the switches IDM documents, so existing scripts keep working:

```
DownloadSpeedManager.exe /d <url> [/p <folder>] [/f <file name>] [/n] [/a] [--checksum <value>]
DownloadSpeedManager.exe /s        start everything waiting in the queue, except downloads with a start time still ahead
DownloadSpeedManager.exe --tray    start hidden in the notification area
```

`/n` adds without asking, and `/a` adds without starting. `--checksum` takes the value as a website shows it, SHA-256
or another kind; it has no slash form. If the app is already running, the command is handed to it.

## Project layout

```
windows/
  DSM/                    the app
    Engine/               downloads: HTTP, segments and takeover, throttle, queue, schedule and scheduler
    Ui/                   main window, dialogs, progress window, tray (Shell)
    Integration/          single instance, native-messaging host, browser registration,
                          clipboard watcher, start with Windows, command line
    Updates/              update check, signature and checksum verification, the trusted public key
    Platform/             paths, JSON, Win32 calls (sparse files, Downloads folder), sleep and shut down, wake timer
  DSM.Tests/              engine, updater and clipboard tests (dotnet run --project windows/DSM.Tests)
  DSM.Setup/              the installer: wizard, per-user install, Settings > Apps entry, uninstaller
  tools/make-icon.ps1     renders Assets/app.ico
  tools/ReleaseTool/      makes and signs latest.json for releases (keygen, manifest, sign, verify)
  tools/UiaDump/          prints what a screen reader is given by a running copy (development only)
  tools/test-update.ps1   acts out a whole update on this computer, end to end
  build.ps1               icon → tests → publish app → embed it in Setup.exe → zips and checksums in dist\
```

## Release audit

The published build was checked with a binary analysis tool:

- Hardening: ASLR (with high-entropy VA), DEP/NX and Control Flow Guard are all enabled. The executable has no Authenticode signature yet, so SmartScreen may warn on first install. (Updates are protected separately, by the release signature.)
- Release exposure: no credential markers, debug companions or source maps were found. The only embedded PDB path is Microsoft's own `apphost.pdb` build path from the .NET launcher stub. As with every .NET single-file app, the bundled assembly can be extracted, so treat it as public.

## Settings without a box

`settings.json` in the data folder has two settings that Options doesn't show:

| Setting | Values | Does |
|---|---|---|
| `dpiMode` | `SystemAware` (default), `PerMonitorV2` | `PerMonitorV2` draws text sharply on a second screen with another scale. It is still being tried: the windows are built for one scale, so a window moved to the other screen may have rows, columns or icons of the wrong size. Takes effect at the next start. |
| `schedule.lateStartMinutes` | minutes, `60` by default | On a schedule without a pause time, a start found later than this (the PC was asleep or the app wasn't running) is skipped. |

## Data locations

- Settings and download list: `%APPDATA%\DownloadSpeedManager` (the list includes browser cookies for unfinished downloads, so they can resume, and a refreshed download's first address, without its query)
- Downloads added while the list couldn't be read: `downloads-unsaved-<time>.json` in the same folder. They join the list as soon as it can be read, and the file is deleted
- The whole list, when it couldn't be written as the app closed: `downloads-whole-<time>.json` in the same folder. The next start uses it instead of the older list, and the file is deleted
- A list or settings file that was damaged: kept in the same folder as `downloads-damaged-<time>.json` or `settings-damaged-<time>.json`. The app doesn't read it again; delete it when you don't need it
- Browser integration manifests: `%LOCALAPPDATA%\DownloadSpeedManager\native-messaging`
- Crash details, if any: `%APPDATA%\DownloadSpeedManager\errors.log`
- A downloaded update, until the next one replaces it: `%TEMP%\DownloadSpeedManager-Update` (or a folder beside it with a longer name, when that one was in use)
