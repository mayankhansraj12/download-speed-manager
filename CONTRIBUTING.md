# Contributing

Thanks for helping. Bug reports, fixes and features are welcome. For anything large, open an issue
first so the approach can be agreed before you spend time on it.

## Set up

| You need | For |
|---|---|
| Windows 10 or 11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) | the Windows app, installer and tests |
| [Node.js](https://nodejs.org/) 20 or newer | the cross-platform engine and web interface |
| Chrome, Edge or Firefox | trying the browser extension |

```powershell
git clone https://github.com/<owner>/<repo>.git
cd <repo>
dotnet run --project windows/DSM.Tests -c Release        # Windows engine, updater and clipboard tests
npm test                                                 # Node engine tests
dotnet run --project windows/DSM                         # run the app from source
powershell -ExecutionPolicy Bypass -File windows\build.ps1   # build the installer into dist\
```

`npm test` skips the accessibility check of the extension's pages and the web page unless its two packages are
installed: `npm ci --prefix test/a11y` (it also needs Edge or Chrome).

When you run the app from source, give it its own data folder so it can't touch an installed copy:

```powershell
$env:DSM_DATA_DIR = "$env:TEMP\dsm-dev"; dotnet run --project windows/DSM
```

A copy started this way keeps its settings, download list and browser-integration files in that
folder. It also leaves the registry alone: it doesn't change the browser registration or the
start-with-Windows entry, whatever its own options say. To try the browser extension against a
copy built from source, run it without `DSM_DATA_DIR`, ideally in a spare Windows account, because
it then registers itself for your browsers in place of an installed copy.

## Project layout

| Folder | What it is |
|---|---|
| `windows/DSM` | the WinForms app: download engine (`Engine/`), integration (`Integration/`), UI (`Ui/`), updates (`Updates/`) |
| `windows/DSM.Setup` | the installer and uninstaller |
| `windows/DSM.Tests` | tests for the engine, updater and clipboard filter (a console app; run it as above) |
| `windows/tools/ReleaseTool` | makes and signs `latest.json` during releases |
| `windows/tools/UiaDump` | prints what a screen reader is given by the app's windows (development only) |
| `extension/` | the browser extension (Manifest V3) |
| `src/`, `public/`, `test/` | the Node.js engine, web interface and its tests |
| `.github/workflows` | CI (`ci.yml`) and releases (`release.yml`) |

## Making a change

1. Fork the repository and create a branch from `main` (`fix/clipboard-repeat`, `feature/scheduler`).
2. Make the change and add or update a test for it when the behaviour can be tested.
3. Run the tests. CI runs them again on your pull request, and it must pass before merging.
4. Add a line under `## [Unreleased]` in [CHANGELOG.md](CHANGELOG.md) if users will notice the change.
5. Open a pull request and describe what changed and how you checked it.

Guidelines:

- Keep the UI design original. Familiar layouts are fine, but don't copy another product's artwork,
  icons, branding or exact look.
- Don't add telemetry. The app talks only to the servers you download from and, for update checks,
  to GitHub.
- New network or file-handling code needs tests. The test servers in `windows/DSM.Tests` simulate
  slow, stalled and connection-capped servers.
- Code that decides by the time asks the queue's clock (`DownloadQueue.Now`), never `DateTime.Now`, so tests
  can set the time with `ManualClock`; no test waits for a time to come.
- A copy started with `DSM_DATA_DIR` never sleeps, hibernates or shuts down the PC and arms no wake timer.
  The test runner replaces those calls with `PowerActions.Apply` and `WakeTimer.Apply` before the first test;
  never call `PowerActions.Do` in a test without a hook of its own.
- Tests never touch the clipboard or open a dialog that waits: use `Shell.ClipboardOverride`, `CopyOverride`
  and `ConfirmOverride`. No test download searches for checksum files unless it runs inside `WithLookup`.
- Tests never ask Windows for adapters or routes (`NetLinks.Adapters`, `NetLinks.Route` at the top of the runner).
  A network in a test is an address in 127.0.0.0/8 (`Fake`), and the test server tells them apart by
  `Request.Remote`. Count connections on the download (`SnapshotLanes`), not on the server: the server still counts
  a transfer the client has left.
- A new value in the saved list is saved as text and read leniently, never as an enum (see `LoadCheck`).
- Join paths with `Path.Join`, never `Path.Combine`. A file name from outside (a server, a browser, a manifest)
  goes through `Http.Sanitize` first.
- An empty `catch` says why in a comment inside it.
- What the command line prints from servers, files or arguments goes through `printable`.

## Accessibility

The Windows app is used with screen readers, the keyboard alone, contrast themes and large text. The tests
check most of this; keep to it when you change a window:

- A new control needs a name: a label just before it, or `AccessibleName`. A new layout panel gets
  `.Called("")`, or Windows Forms names it after the label before it.
- No colour outside `Theme.cs`. Every palette entry has a system colour for contrast themes.
- A new button, check box or field caption in a dialog gets an Alt letter that the window doesn't use yet
  (Cancel, Close and OK have none). Text that is data (names, addresses, errors) sets `UseMnemonic = false`.
- A value the user reads but doesn't change, as in Properties, is a `UiKit.Field` after its caption: read-only,
  without a frame, reached by Tab and named by the caption. Such captions carry no Alt letter.
- Sizes that hold text use `Em(n)`, so they follow Windows' Text size; icons and lines keep
  `LogicalToDeviceUnits(n)`.
- Nothing is spoken for progress. `Announcer.Say` is for outcomes the user would otherwise miss.
- A time is a `TimeBox`, not Windows' time picker, which ignores the dark theme.

To see what a screen reader is given, start a copy with `DSM_DATA_DIR` and run
`dotnet run --project windows/tools/UiaDump -c Release -- check --pid <id>` (or `tree`, or `watch --seconds 60`).

## Releases

Releases are automatic. Every change reaches `main` through a pull request, which merges by itself
once CI passes. To release, include a new `## [x.y.z] - date` section at the top of
[CHANGELOG.md](CHANGELOG.md) in your pull request, and set the same number in `package.json` and
`package-lock.json` (`npm version x.y.z --no-git-tag-version`), in `extension/manifest.json` and in
`VERSION` in `extension/shared.js`. CI fails when those files and the newest CHANGELOG section disagree.
The build stamps the release's number into both extension files. The extension compares the two with what
the browser runs and reloads itself when its folder holds another version, so a loaded source checkout
reloads when both numbers change, and never when only one does (it takes that for a half-copied folder). After it merges,
[auto-release](.github/workflows/auto-release.yml) tags the commit `vx.y.z`, and the
[release workflow](.github/workflows/release.yml) builds, signs and publishes it. Installed copies then
update themselves. Pull requests without a new version section (docs, CI, dependencies) release nothing.
