<div align="center">

<img src=".github/assets/logo.png" width="96" alt="Download Speed Manager logo">

# Download Speed Manager

**Fast, multi-connection downloads for Windows, with browser capture and signed automatic updates.**

[![CI](https://github.com/mayankhansraj12/download-speed-manager/actions/workflows/ci.yml/badge.svg)](https://github.com/mayankhansraj12/download-speed-manager/actions/workflows/ci.yml)
[![CodeQL](https://github.com/mayankhansraj12/download-speed-manager/actions/workflows/codeql.yml/badge.svg)](https://github.com/mayankhansraj12/download-speed-manager/actions/workflows/codeql.yml)
[![Latest release](https://img.shields.io/github/v/release/mayankhansraj12/download-speed-manager?sort=semver&display_name=tag&color=2563eb)](https://github.com/mayankhansraj12/download-speed-manager/releases/latest)
[![Windows 10 and 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?logo=windows&logoColor=white)](#install)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![MIT License](https://img.shields.io/badge/license-MIT-16a34a)](LICENSE)

[**Download**](https://github.com/mayankhansraj12/download-speed-manager/releases/latest) ·
[Features](#features) ·
[Screenshots](#screenshots) ·
[Browser extension](#browser-extension) ·
[How it works](#how-it-works) ·
[Privacy](#privacy-and-security) ·
[Build from source](#build-from-source) ·
[Help](SUPPORT.md)

<br>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset=".github/assets/hero-dark.png">
  <img src=".github/assets/hero-light.png" alt="The main window with a download in progress, next to its progress window showing eight connections">
</picture>

</div>

## Features

<table>
<tr>
<td width="50%" valign="top">

### Fast
- Up to **32 connections per file**, each writing straight into a pre-allocated file
- **Speed-aware takeover**: a connection that finishes early takes over the slowest remaining part, so downloads don't stall at 99%
- Reconnects silent connections and adapts when a server limits connections (HTTP 429/503)
- **Several networks at once**: with Ethernet and Wi-Fi on two lines, or a phone plugged in beside the broadband, a large download uses them together and their speeds add up (Windows app; off until you turn it on)

</td>
<td width="50%" valign="top">

### Reliable
- **Pause and resume**, even after a restart or a crash; files that changed on the server are detected
- **Refresh an expired link.** Give a download a new address, pasted or from the browser, and it continues where it stopped. Only an address that gives the same file is accepted
- **Waits for the network.** When the connection or the server goes away, a download waits and continues by itself, also after sleep or a change of network
- **Keeps the PC awake** while downloads run (the screen can still turn off)
- **Checks free disk space** before a download starts
- **Queue** with a limit on simultaneous downloads
- **Speed limits** for everything at once, for each download, and by time of day
- **Scheduler**: start the downloads at a time and pause them at another, every day or on chosen days; give one download a start time; and have the PC hibernate, sleep or shut down when they have finished, after a countdown you can cancel

</td>
</tr>
<tr>
<td width="50%" valign="top">

### Integrated
- **Browser extension** for Chrome, Edge, Brave and Firefox, with cookies and referrer carried over
- **Clipboard catching** that ignores links restored by dictation tools
- Notification-area icon, taskbar progress, and familiar command-line switches
- **Works with a screen reader and without a mouse.** Narrator and NVDA read the list, the progress windows and the dialogs; every command has a key; Windows contrast themes and the Text size setting are followed

</td>
<td width="50%" valign="top">

### Safe and up to date
- **One-click, signed updates** for the app and the browser extension, checked automatically and verified with ECDSA P-256 and SHA-256
- **Per-user installer**: no administrator rights, clean uninstall
- **Checksums**: give a download the SHA-256 its website shows and the finished file is compared with it; checksums that servers publish next to a file are found and checked by themselves
- **No telemetry**: it only contacts the servers you download from, and GitHub for updates

</td>
</tr>
</table>

## See it in action

<p align="center">
  <img src=".github/assets/demo.gif" width="480" alt="A 48 MB download over eight connections, from start to finish">
</p>

<p align="center"><sub>A 48 MB download over eight connections. Each block in the map is one connection's part of the file.</sub></p>

## Install

1. Download **`DownloadSpeedManager-Setup-<version>.exe`** from the [latest release](https://github.com/mayankhansraj12/download-speed-manager/releases/latest).
2. Run it. It installs for your Windows account only, without administrator rights.
3. Add the [browser extension](#browser-extension) to catch downloads from your browser.

**Requirements:** Windows 10 or 11 (64-bit) and the free [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). If the runtime is missing, Windows offers to download it when setup starts.

> [!NOTE]
> Releases aren't code-signed yet, so Windows SmartScreen may show *Windows protected your PC* the first time. Choose **More info → Run anyway**. Updates after that install without the warning, and each release's checksums are in `SHA256SUMS.txt`.

<details>
<summary><b>Portable version and silent install</b></summary>

<br>

- **Portable:** `DownloadSpeedManager-<version>-portable.zip` runs from any folder. It tells you about new versions but can't install them itself.
- **Silent install:** `DownloadSpeedManager-Setup-<version>.exe /S [/D=folder] [/desktop | /nodesktop] [/run]`
- **Silent uninstall:** `"%LOCALAPPDATA%\Programs\Download Speed Manager\Uninstall.exe" /uninstall /S [/removedata]`

Settings and the download list are kept in `%APPDATA%\DownloadSpeedManager`, so updates and reinstalls never touch them.

</details>

## Screenshots

<table>
<tr>
<td colspan="2" align="center">
<img src=".github/assets/screenshots/update-bar.png" alt="Update bar offering version 1.1.0 with Install update, What's new and Later">
<br><sub><b>Updates</b>: offered as soon as a release is published, or installed by themselves if you allow it</sub>
</td>
</tr>
<tr>
<td width="50%" align="center">
<img src=".github/assets/screenshots/new-download.png" alt="New download dialog">
<br><sub><b>New download</b>: size and resume support are checked before it starts</sub>
</td>
<td width="50%" align="center">
<img src=".github/assets/screenshots/download-complete.png" alt="Download complete dialog">
<br><sub><b>Done</b>: open the file or its folder</sub>
</td>
</tr>
<tr>
<td width="50%" align="center">
<img src=".github/assets/screenshots/options.png" alt="Options window">
<br><sub><b>Options</b>: dark, light, or follow Windows</sub>
</td>
<td width="50%" align="center">
<img src=".github/assets/screenshots/setup.png" alt="Setup wizard">
<br><sub><b>Setup</b>: per-user install with a clean uninstaller</sub>
</td>
</tr>
</table>

## Browser extension

The extension hands downloads from Chrome, Edge, Brave and Firefox to the app through native messaging, the mechanism password managers use to talk to their desktop apps. No local web server is involved, so websites can't reach the app.

<table>
<tr>
<td width="36%" align="center" valign="top">
<img src=".github/assets/screenshots/extension-popup.png" alt="Extension popup">
<br><sub><b>Popup</b>: status, updates, on/off switches and media found on the page</sub>
</td>
<td width="64%" align="center" valign="top">
<img src=".github/assets/screenshots/extension-video.png" alt="Download video button over a video">
<br><sub><b>Download video</b>: a button over videos that come from a single file</sub>
</td>
</tr>
<tr>
<td colspan="2" align="center">
<img src=".github/assets/screenshots/extension-links.png" alt="Link picker listing every file on a page">
<br><sub><b>Link picker</b>: download every file on a page in one go, filtered by type</sub>
</td>
</tr>
</table>

- **Catch downloads** you start in the browser, with file types and a minimum size you choose. Hold <kbd>Alt</kbd> while clicking to let the browser download instead.
- **Right-click menu**: *Download with Download Speed Manager*, *Download this video or audio*, and *Download all links*.
- **Updates**: the toolbar icon shows **↑** when a new version is out. **Update** in the popup installs it, and the extension reloads itself within about a minute of an app update, or at once when you open its menu. **Check for updates** checks the extension too.
- If the app isn't running, the browser starts it; if it isn't installed, the browser simply downloads as usual.

**Install it:** open `chrome://extensions` (or `edge://extensions`), turn on **Developer mode**, choose **Load unpacked** and select the `extension` folder in the app's install folder (**Options → Browser → Open extension folder**). Loading it from there lets it update together with the app. An extension added from another folder says so in its menu and shows **!** on its icon. In Firefox, open `about:debugging#/runtime/this-firefox` and choose **Load Temporary Add-on**.

## How it works

```mermaid
flowchart LR
    subgraph sources [" "]
        direction TB
        EXT["Browser extension"]
        CLIP["Clipboard"]
        CLI["Command line"]
    end
    EXT -- "native messaging" --> HOST["Native host<br/>(the same exe)"]
    HOST -- "named pipe" --> APP
    CLIP --> APP
    CLI --> APP
    APP["Download Speed Manager"] --> QUEUE["Queue"]
    QUEUE --> ENGINE["Download engine"]
    ENGINE -- "byte ranges over<br/>up to 32 connections" --> SERVER[("Web server")]
    ENGINE --> FILE["Pre-allocated file<br/>+ resume data"]
    APP -. "every 6 hours" .-> RELEASES[("GitHub Releases")]
```

**Segmented downloads.** The engine asks the server for the file's size and checks that it supports byte ranges. It then splits the file across connections, and each one writes its part directly at the right offset. Progress is saved in a small `.part.dsm` file next to the download, so it can resume after a restart. If the file changed on the server in the meantime, `If-Range` validators detect it, and Resume stops with an error instead of starting over: you choose between a new address and **Restart from the beginning**. When a download's address redirects to a signed link that expires, the download asks its own address for a fresh one by itself and carries on.

**A new address for a download.** Links from many storage services stop working after minutes or hours. A download can be given a new address, and it continues from what is on disk only when the new address gives the same file: the same size, no version tag or date that differs, and the same bytes wherever the downloaded part is compared (8 to 24 samples of 16 KB). Otherwise nothing changes, and the reason is shown.

**Waiting for the network.** When every connection fails because the network is gone, or the server can't be reached for about two minutes, the download closes its connections and waits instead of failing. It asks its own server again after 2, 4, 8 and 16 seconds, then every 30 seconds, and at once when Windows reports a change of network or the PC wakes from sleep. It continues only when the reply is the same file, so a Wi-Fi sign-in page never replaces what was downloaded. It gives up after 24 hours without a network (time asleep doesn't count) or 10 minutes without the server, and keeps the partial file for Resume.

**Scheduler.** **Options → Scheduler** starts the downloads at a time and pauses them at another, every day, on chosen days, or once. A start does what **Resume all** does: everything paused or failed is queued, so downloads added with **Download later** wait for it. A pause does what **Pause all** does. If the PC was asleep or the app wasn't running at the start time, the start runs when they are back, as long as the pause time hasn't passed (or within an hour when there is none); otherwise it is skipped and said so. A night's run that a restart of Windows interrupts continues when the app is back. One download can also have a start time of its own (**Downloads → Start at…**, or **Start at** in **New download**): it waits, shows "Starts 01:00", and starts by itself. Speed limits by time of day (**Options → Connection**) replace the overall limit during their hours; a limit you choose in the speed menu holds until the schedule's limit changes. **Tools → When downloads finish** exits the app, or sleeps, hibernates or shuts down the PC, once the last download has finished or failed; **Options → Scheduler** does the same after runs the schedule started. A 60-second countdown comes first, and Cancel, Esc or Enter stops it. Nothing happens after a pause by hand, while someone else is signed in to the PC, or by force: a program with unsaved work makes Windows ask. **Wake the PC from sleep for a start** asks Windows to wake it half a minute early; Windows decides, and the line under the box says what your power plan allows. The app must be running: turn on **Start Download Speed Manager when Windows starts**.

**Speed-aware takeover.** Every connection's speed is measured. When a connection finishes its part, it takes over the end of whichever part will finish last, split so that both finish at the same time. That removes the long tail where one slow connection holds up the whole download.

**Signed updates.** Each release publishes a small `latest.json` with the new version and its installer's SHA-256, signed with the project's private key. The app checks it automatically (every hour, 6 hours or day; you choose in **Options → Updates**), or right away from **Help → Check for updates**, the notification-area menu or the extension's popup. It verifies the signature with the public key built into it, downloads the installer, checks its checksum, then installs silently and restarts. Downloads that were running carry on. The extension's files ship inside the app, so they update in the same step, and the extension reloads itself within about a minute, also when the browser was closed during the update.

```mermaid
sequenceDiagram
    participant App as Installed app
    participant GH as GitHub Releases
    App->>GH: latest.json + signature
    App->>App: verify the signature, compare versions
    App->>GH: Setup.exe
    App->>App: check size and SHA-256
    App->>App: install silently, restart, resume downloads
```

## Several networks at once

A PC with two separate ways to the internet, such as broadband and a phone on USB, or Ethernet and Wi-Fi on two different lines, can use both for one download. Two connections to the same router share one line and give no extra speed; **Options → Networks** says so next to such a network.

The network Windows chooses carries every download as before, and nothing about it changes. Turn on **Use other networks as well for large downloads** and tick the networks to add: a download with 16 MB or more to go, that can be resumed and would still take ten seconds or more, then also uses each ticked network with its own **Connections per download** (64 connections in all at most). A server's limit on connections is kept per network, and the takeover of slow parts gives a fast network most of the work and a slow one little.

Before a network carries any of the file, the app asks for the same address over it and checks that it gets the same file: the same size, no version tag or date that differs, and the same bytes as two samples of what is already on disk (eight when there is no version to compare). If not, that network is **not used** for that download, and the progress window says why. A network that fails later rests and is tried again after a while or when Windows reports a change; it never pauses or fails the download.

**Metered networks** (phones, mobile modems and every network Windows calls metered) are used only with **Use metered networks too**, and never while a speed limit is set. **A VPN is never bypassed**: while Windows sends a download's server through a VPN, a virtual adapter or a proxy, no other network is used for it. With a split tunnel, a server reached through the tunnel gets one network and a server reached directly can get more. Extra networks connect over IPv4; names are looked up once, the usual way.

The server sees the download from a second address. A site that ties a sign-in to one address may refuse the second network (it is then not used) or object later: **Downloads → Use one network only** keeps one download to the network Windows chooses.

## Checksums

A download can be told what its file should hash to: in **New download → Checksum**, in **Downloads → Checksum…** at any time, or with `--checksum`. SHA-256, SHA-384 and SHA-512 are read in every form they are usually copied in (plain, `sha256:…`, a line of `SHA256SUMS`, the output of `certutil` or `Get-FileHash`, base64); MD5 and SHA-1 are accepted with a note that a match only shows the file arrived undamaged. When nobody gives one, the app uses what the server says: the `Repr-Digest`, `Digest` and `x-goog-hash` headers, `Content-Digest` and `Content-MD5` on a reply with the whole file, and, for programs, archives and disc images, a checksum file next to the address (`name.sha256`, `SHA256SUMS`, `checksums.txt`, `SHA256SUMS.txt`, `name.sha512`). The finished file is read once, while it still has its `.part` name, before it gets the mark from the internet and its name; about a second per gigabyte on a fast drive, longer on a hard disk. A download with one connection is hashed while it is written.

The list then says **Complete, verified** (a checksum you gave, or the link's own site named), **Complete, intact** (what the server that sent it says, or any MD5 and SHA-1), **Checksum doesn't match** in red, or **Complete, not verified** when the check was stopped or the file couldn't be read.

A file that doesn't match is kept under its name: nothing is deleted or downloaded again unless you choose **Download again…** or **Delete file…**, and opening it asks first. **Downloads → Checksum…** shows the SHA-256 of any finished file (**Check now**, then **Copy**), takes a value given later, and notices a file changed since it was checked. The search for checksum files sends neither the sign-in, nor the page, nor the link's query, and **Options → Save to** turns it off.

## Performance

The same 100 MB file on the same machine and connection, downloaded back to back with 16 connections. Measured with the cross-platform engine, which shares its segmentation algorithm with the Windows app:

| Downloader | Time | Average speed |
|---|---|---|
| Internet Download Manager | 27.1 s, 26.1 s | 3.8 MB/s |
| Download Speed Manager, simple halving splits | 33.0 s | 3.0 MB/s (11 s stuck at 99%) |
| **Download Speed Manager, speed-aware takeover** | **21.6 s, 21.4 s** | **4.7 MB/s** |

Every run produced a file with the same SHA-256. Results depend on the server and your connection.

## Command line

```text
DownloadSpeedManager.exe /d <url> [/p <folder>] [/f <file name>] [/n] [/a] [--checksum <value>]
DownloadSpeedManager.exe /s        start everything waiting in the queue, except downloads with a start time still ahead
DownloadSpeedManager.exe --tray    start hidden in the notification area
DownloadSpeedManager.exe --update  check for a new version now and install it
```

`/n` adds without asking and `/a` adds without starting. `--checksum` takes the value as a website shows it, SHA-256 or another kind. If the app is already running, the command is passed to it.

<details>
<summary><b>Cross-platform engine (Node.js) with web UI and CLI</b></summary>

<br>

The same download engine also runs on Windows, macOS and Linux with Node.js 20 or newer, with no dependencies to install.

```bash
npm start                                                   # web UI at http://127.0.0.1:9614
node src/cli.js <url> [-c 16] [-o ~/Downloads] [-n name.zip] [-l 2m] [--continue | --restart] [--checksum <value>]
```

`--checksum` compares the finished file with the value before it gets its name; the command ends with exit code 3 when it doesn't match, and keeps the file. The API takes `checksum` when a download is added or changed, and `POST /api/downloads/<id>/verify` checks a finished file. The Node.js engine reads digest headers; it does not look for checksum files.

The Node.js engine downloads over the network the system chooses. Using several at once needs to know which adapters have a way out, which are metered and whether a VPN is on; Windows tells the app, and Node.js has no way to ask.

`--continue` gives an unfinished download of the same name a new link, if it gives the same file; `--restart` downloads from the beginning, discarding what is on disk. The API takes a new address with `POST /api/downloads/<id>/address` (`{ "url": "…" }`) and restarts a download with `POST /api/downloads/<id>/restart`.

The Node.js engine has a daily start and stop and speed limits by time of day, set in the web page or with `schedule` in `PUT /api/settings`: `{ "schedule": { "start": "01:00", "stop": "07:00", "limits": [{ "from": "09:00", "to": "18:00", "bytesPerSecond": 1048576 }] } }`. A schedule that can't be read is refused whole. Days of the week, a start time for one download, and sleeping or shutting down afterwards are in the Windows app only; on a server, cron or Task Scheduler with `dsm <url>` does the same.

| Environment variable | Default | Purpose |
|---|---|---|
| `DSM_PORT` | `9614` | Port of the local UI and API |
| `DSM_DOWNLOAD_DIR` | `~/Downloads` | Initial download folder |
| `DSM_DATA_DIR` | `./data` | Download list and settings |
| `DSM_IP_FAMILY` | `ipv4` | `auto` uses the operating system's IPv6/IPv4 order |

The server listens on `127.0.0.1` only. It rejects requests with an unexpected `Host` header (DNS rebinding) and any request from a web page, so websites can't add downloads or read your list. Cookies from the browser are kept only until a download finishes, are never returned by the API, and are dropped when a download redirects to another site. While a download is unfinished they are stored in the data folder without encryption, in a file only your account can read on Linux and macOS. The Windows app encrypts them.

The Node.js engine waits when a server can't be reached and continues by itself, checks the free space before a download starts, and stops at once when the disk is full. Only the Windows app follows what Windows reports about the network, keeps the PC awake, and watches the free space while a download runs.

The Node.js engine does not mark files as downloaded from the internet. On Windows, use the app. Any program on the computer can reach the local API. Don't run the Node.js server on a computer you share with people you don't trust.

</details>

## Build from source

You need Windows 10 or 11, the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), and [Node.js](https://nodejs.org/) 20 or newer for the cross-platform engine.

```powershell
git clone https://github.com/mayankhansraj12/download-speed-manager.git
cd download-speed-manager

dotnet run --project windows/DSM.Tests -c Release            # engine, updater and clipboard tests
npm test                                                     # Node.js engine tests
dotnet run --project windows/DSM                             # run the app
powershell -ExecutionPolicy Bypass -File windows\build.ps1   # installer, portable zip and extension in dist\
```

Copies you build yourself have no update source, so they never replace themselves with a release. Releases are built automatically: when a pull request that adds a new CHANGELOG version is merged, GitHub Actions tags, builds, signs and publishes it (see [CONTRIBUTING.md](CONTRIBUTING.md#releases)).

<details>
<summary><b>Project structure</b></summary>

<br>

```text
windows/
  DSM/                  the Windows app
    Engine/             HTTP, segments and takeover, lanes for extra networks, speed limits, queue, scheduler, checksums
    Platform/           folders, keep awake, sleep and shut down, wake timer, network, the networks of this PC, disk space, Mark of the Web
    Ui/                 main window, dialogs, progress window, notification-area icon
    Integration/        native-messaging host, browser registration, clipboard, command line
    Updates/            update check, signature and checksum verification
  DSM.Setup/            installer and uninstaller
  DSM.Tests/            tests against local test servers
  tools/                release tool (sign and verify updates), icon renderer, update test
  build.ps1             builds a release into dist\
extension/              browser extension (Manifest V3)
src/, public/, test/    cross-platform Node.js engine, web UI and tests
.github/workflows/      CI and release pipelines
```

</details>

## Privacy and security

- **No telemetry, no accounts.** The app talks only to the servers you download from and, for update checks, to GitHub. The search for published checksums asks the server a download came from, nobody else.
- **Checksums you can trust as far as their source.** A file is called verified only against a checksum you gave or the download's own site named. The search for published checksums sends no sign-in.
- **No connection goes around a VPN.** Extra networks are used only while Windows' own route is a plain adapter. No new server is contacted to find or test networks.
- **Signed updates.** An update is installed only if its release information carries the project's signature and the installer matches the published SHA-256.
- **Marked like browser downloads.** Finished files carry the mark Windows uses for files from the internet, so SmartScreen and Office's Protected View apply.
- **Sign-ins stay private.** Cookies saved for unfinished downloads are encrypted with your Windows account and removed when the download finishes.
- **Honest file names.** Hidden characters are removed from names sent by servers, and the app tells you when a file is a program, or a program named to look like a document.
- **Local-only integration.** The browser extension reaches the app through native messaging, not a network port; the cross-platform version listens on `127.0.0.1` only and rejects requests from web pages.
- **Verified builds.** Releases are built by GitHub Actions from tagged commits, with build-provenance attestations and checksums, and the code is scanned with CodeQL.

Found a problem? Please report it privately as described in [SECURITY.md](SECURITY.md).

## Roadmap

- [ ] Code-signed releases
- [ ] WinGet package
- [ ] Extension listings on the Chrome Web Store, Edge Add-ons and Firefox Add-ons
- [x] Download scheduler
- [ ] Streaming video (HLS/DASH) and FTP

Have an idea? [Suggest a feature](https://github.com/mayankhansraj12/download-speed-manager/issues/new?template=feature_request.yml).

## Contributing

Bug reports, ideas and pull requests are welcome. [CONTRIBUTING.md](CONTRIBUTING.md) explains how to set up, test and send a change, and [CHANGELOG.md](CHANGELOG.md) lists what changed in each version. For questions and common problems, see [SUPPORT.md](SUPPORT.md). Everyone taking part is expected to follow the [code of conduct](CODE_OF_CONDUCT.md).

## License

[MIT](LICENSE). Download Speed Manager is an independent project and is not affiliated with Internet Download Manager or its publisher.
