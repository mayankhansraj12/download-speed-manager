using System.Diagnostics;
using Microsoft.Win32;
using Dsm.Engine;
using Dsm.Integration;
using Dsm.Platform;
using Dsm.Updates;

namespace Dsm.Ui;

/// <summary>Runs the app: main window, notification-area icon, dialogs, clipboard and incoming commands.</summary>
internal sealed class Shell : ApplicationContext
{
    private MainForm _main; // built again when Windows switches a contrast theme or the text size while the app runs
    private readonly NotifyIcon _tray = new();
    private readonly ClipboardWatcher? _clipboard = Headless ? null : new();
    private readonly Dictionary<string, ProgressForm> _progress = [];
    private readonly HashSet<string> _quiet = [];
    private readonly HashSet<string> _failedTold = [];
    private readonly Dictionary<(string Id, string Name), LaneState> _lanesSaid = []; // what a screen reader was told of each network
    private readonly Digest _finished;
    private readonly Digest _failed;
    private readonly Digest _mismatched;
    private readonly System.Windows.Forms.Timer _trayTimer = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 20_000 }; // first check 20 s after start
    private readonly ToolStripMenuItem _trayInstall = new() { Visible = false };
    private bool _hiddenNoticeShown;
    private bool _firstCheckDone;
    private UpdateCheck? _update;
    private bool _installingUpdate;
    private string? _notifiedVersion;
    private bool _rebuildPending;
    private float _textSize = Control.DefaultFont.SizeInPoints;
    private readonly Scheduler _scheduler;
    private CountdownForm? _countdown;
    private int _ticks;

    /// <summary>How long the last word before sleep, shut down or exit stays up. Tests shorten it.</summary>
    internal static int CountdownSeconds = 60;

    /// <summary>Tests: no notification-area icon and no clipboard listener.</summary>
    internal static bool Headless;

    /// <summary>Tests: every notice the shell gives outside a window of its own (title, text).</summary>
    internal static Action<string, string>? Noticed;

    public Shell(AppSettings settings, DownloadQueue queue, bool startHidden)
    {
        Settings = settings;
        Queue = queue;
        AppIcon = LoadIcon();
        // Before the main window, which shows what the schedule will do next.
        _scheduler = new Scheduler(queue, () =>
        {
            try { Settings.Save(); }
            catch (Exception ex) { ErrorLog.Write(ex, "Saving the schedule"); } // kept in memory; saved with the next change
        });
        _scheduler.Said += OnScheduleSaid;
        _scheduler.ActionDue += OnActionDue;
        _main = new MainForm(this);
        _ = _main.Handle; // lets background events reach the UI thread while the window is hidden
        // Downloads that end within a moment of each other make one notice ("3 downloads complete: …"), not one each.
        _finished = new Digest(items => Notice(Digest.Summary("Download complete", "downloads complete", items), ToolTipIcon.Info));
        _failed = new Digest(items => Notice(Digest.Summary("Download failed", "downloads failed", items), ToolTipIcon.Error));
        _mismatched = new Digest(items => Notice(Digest.Summary("Checksum doesn't match", "downloads don't match their checksums", items), ToolTipIcon.Warning));
        BuildTray();
        if (_clipboard is not null)
        {
            _clipboard.Enabled = settings.MonitorClipboard && !settings.Unread; // it may have been turned off
            _clipboard.Filter.AlreadyInList = url =>
                Queue.Items.Any(d => d.Url == url && d.Status != DownloadStatus.Cancelled);
            _clipboard.LinkCopied += url => ShowAddDialog(new AddRequest(url));
        }
        queue.ItemChanged += item => Post(() => OnItemChanged(item));
        queue.ItemCompleted += item => Post(() => OnItemCompleted(item));
        _trayTimer.Tick += (_, _) =>
        {
            UpdateTray();
            foreach (var item in Queue.Items.Where(i => i.Status == DownloadStatus.Downloading)) SayNetworkChanges(item);
            // Windows' time zone may have been changed, and .NET keeps the old one until it is told. Once a minute costs half a millisecond.
            if (++_ticks % 60 == 0) TimeZoneInfo.ClearCachedData();
            _ = ReadSettingsLateAsync(); // both return at once when their file was read at start-up
            _ = ReadListLateAsync();
            // Once a second, on this thread, which also owns the settings: the schedule needs no lock and no timer of its own.
            try { _scheduler.Tick(); }
            catch (Exception ex) { ErrorLog.Write(ex, "Scheduler"); } // a timer must never take the app down
        };
        _trayTimer.Start();
        _updateTimer.Tick += async (_, _) => await AutoCheckForUpdatesAsync();
        if (settings.CheckForUpdates && !settings.Unread) _updateTimer.Start();
        Attach(_main);
        if (!Headless) SystemEvents.UserPreferenceChanged += OnPreferenceChanged; // a static event: removed again in Dispose
        if (!startHidden) ShowMain();
    }

    // ---- Files that couldn't be read at start-up ---------------------------------------------------

    internal const string ListUnread = "Your download list can't be read right now";

    internal static string ListUnreadHint(DownloadQueue queue) =>
        $"{queue.UnreadWhy} The list appears as soon as it can be read, and what you add meanwhile is kept.";

    private readonly HashSet<string> _fileTold = [];   // the notices about a file that were given: each is given once
    private bool _optionsOpen;
    private bool _resumePending;   // resume-after-update.json hasn't been dealt with yet

    private void TellOnce(string title, string text)
    {
        if (_fileTold.Add(title)) Notice((title, text), ToolTipIcon.Warning);
    }

    private async Task ReadListLateAsync()
    {
        try
        {
            if (Queue.Unread)
            {
                if (!await Queue.ReadAgainAsync() || IsExiting) return;
                if (Queue.Unread) TellOnce(ListUnread, ListUnreadHint(Queue)); // a moment's lock is over by now and needs no notice
            }
            if (Queue.DamagedCopy is { } copy) TellOnce("Your download list was damaged", $"It was kept as {copy} in the app's data folder. The list starts empty.");
            if (_resumePending) ResumeAfterUpdate();
        }
        catch (Exception ex) { ErrorLog.Write(ex, "Reading the download list"); }
    }

    private async Task ReadSettingsLateAsync()
    {
        try
        {
            if (Settings.Unread)
            {
                // Not under an open Options window: its OK would write what it showed over what was just read.
                var settled = await Settings.ReadAgainAsync(hold: () => _optionsOpen || IsExiting);
                if (IsExiting) return;
                if (settled) UseSettings();
                else if (Settings.Unread)
                    TellOnce("Your settings can't be read right now",
                        $"{Settings.UnreadWhy} The app uses its default settings until it can be read. Changes to Options aren't saved until then.");
            }
            if (Settings.DamagedCopy is { } copy)
                TellOnce("Your settings were damaged", $"They were kept as {copy} in the app's data folder. The app uses its default settings.");
        }
        catch (Exception ex) { ErrorLog.Write(ex, "Reading the settings"); }
    }

    // ---- Contrast themes and text size ------------------------------------------------------------

    private void Attach(MainForm main)
    {
        Announcer.Home(main);
        main.Activated += (_, _) =>
        {
            if (_rebuildPending) Post(RebuildWhenFree); // a dialog that held the rebuild back has closed
        };
    }

    /// <summary>
    /// Windows switched a contrast theme on or off, or changed the text size, while the app runs. Colours and sizes are
    /// given to controls when they are built, so repainting isn't enough: the windows are built again.
    /// </summary>
    private void OnPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) => Post(() =>
    {
        var contrast = Theme.HighContrastOverride ?? SystemInformation.HighContrast;
        var textSize = Control.DefaultFont.SizeInPoints;
        if (contrast == Theme.HighContrast && Math.Abs(textSize - _textSize) < 0.01f) return; // this event comes for many other settings too
        _textSize = textSize;
        Program.ApplyTheme(Settings.Theme);
        RebuildWhenFree();
    });

    private void RebuildWhenFree()
    {
        if (IsExiting || _installingUpdate) return;
        // A dialog open on the main window (Options, a question) would go with it: wait until it closes.
        if (_main.Visible && !Native.IsWindowEnabled(_main.Handle))
        {
            _rebuildPending = true;
            return;
        }
        _rebuildPending = false;
        RebuildWindows();
    }

    /// <summary>
    /// Build the main window and the open progress windows again, in the colours and sizes that apply now. The list loses
    /// its selection, search text and scroll position; open dialogs keep their old colours until they are closed.
    /// </summary>
    internal void RebuildWindows()
    {
        var (visible, bounds, state) = (_main.Visible, _main.Bounds, _main.WindowState);
        var open = _progress.Values.Where(f => !f.IsDisposed).Select(f => (f.Item, f.Bounds, f.Visible)).ToList();
        foreach (var form in _progress.Values.ToList()) form.Close();
        var old = _main;
        _main = new MainForm(this);
        _ = _main.Handle;
        Attach(_main);
        if (_update is { } check) _main.ShowUpdate(check, UpdateService.InstalledFolder() is null);
        if (visible)
        {
            _main.StartPosition = FormStartPosition.Manual;
            _main.Bounds = bounds;
            _main.WindowState = state;
            _main.Show();
        }
        old.Dispose(); // takes its queue handlers and timers with it
        foreach (var (item, place, shown) in open)
        {
            if (!shown) continue;
            ShowProgress(item, activate: false).Location = place.Location;
        }
    }

    // ---- Updates ------------------------------------------------------------------------------

    private static string ResumeFile => Path.Join(AppPaths.DataDir, "resume-after-update.json");

    /// <summary>The result of the most recent check, if there was one since the app started.</summary>
    public UpdateCheck? LastCheck { get; private set; }

    private int CheckIntervalMs => (int)TimeSpan.FromHours(Math.Clamp(Settings.UpdateCheckHours, 1, 24)).TotalMilliseconds;

    /// <summary>Every check goes through here: remember when it ran, and surface an available update.</summary>
    private async Task<UpdateCheck> RunCheckAsync()
    {
        var check = await UpdateService.CheckAsync();
        LastCheck = check;
        if (check.State is UpdateState.UpToDate or UpdateState.Available)
        {
            Settings.LastUpdateCheck = DateTime.Now;
            try { Settings.Save(); } catch { /* only the timestamp is lost */ }
        }
        if (check.State == UpdateState.Available)
        {
            _update = check;
            _trayInstall.Text = $"Install update {check.Manifest!.Version}";
            _trayInstall.Visible = true;
        }
        else if (check.State == UpdateState.UpToDate)
        {
            _trayInstall.Visible = false;
        }
        return check;
    }

    private async Task AutoCheckForUpdatesAsync()
    {
        _updateTimer.Interval = CheckIntervalMs; // after the first check, 20 s after start
        _firstCheckDone = true;
        if (!Settings.CheckForUpdates || Settings.Unread || _installingUpdate) return;
        var check = await RunCheckAsync();
        if (check.State != UpdateState.Available) return;
        var portable = UpdateService.InstalledFolder() is null;
        if (Settings.AutoInstallUpdates && !portable && !Queue.Items.Any(d => d.IsActive) && _countdown is null)
        {
            await InstallUpdateAsync();
            return;
        }
        _main.ShowUpdate(check, portable);
        if (_notifiedVersion == check.Manifest!.Version) return;
        _notifiedVersion = check.Manifest.Version;
        // With a window of the app active, the bar's own sentence is the notice; a balloon would say it twice.
        if (Form.ActiveForm is null && !Headless)
            _tray.ShowBalloonTip(5000, "Update available", $"Download Speed Manager {check.Manifest.Version} is ready to install.", ToolTipIcon.Info);
    }

    /// <summary>"Update" from the browser extension or --update: check now and install if there is something newer.</summary>
    public async Task UpdateNowAsync()
    {
        if (_installingUpdate) return;
        ShowMain();
        var check = await RunCheckAsync();
        switch (check.State)
        {
            case UpdateState.Available:
                _main.ShowUpdate(check, UpdateService.InstalledFolder() is null);
                await InstallUpdateAsync();
                break;
            case UpdateState.UpToDate:
                Inform("You're up to date", $"Download Speed Manager {UpdateService.CurrentVersion.ToString(3)} is the latest version.");
                break;
            case UpdateState.NotConfigured:
                Inform("No update source", "This copy was built on this computer, so it has no update source.");
                break;
            default:
                ShowError("Couldn't check for updates", check.Error ?? "Unknown error.");
                break;
        }
    }

    /// <summary>Help → Check for updates: always answers, even when there is nothing new.</summary>
    public async Task CheckForUpdatesNowAsync()
    {
        var check = await RunCheckAsync();
        var current = UpdateService.CurrentVersion.ToString(3);
        switch (check.State)
        {
            case UpdateState.NotConfigured:
                Inform("No update source", "This copy was built on this computer, so it has no update source. Copies installed from the GitHub releases check for updates automatically.");
                break;
            case UpdateState.UpToDate:
                Inform("You're up to date", $"Download Speed Manager {current} is the latest version.");
                break;
            case UpdateState.Failed:
                ShowError("Couldn't check for updates", check.Error ?? "Unknown error.");
                break;
            case UpdateState.Available:
                var portable = UpdateService.InstalledFolder() is null;
                _main.ShowUpdate(check, portable);
                var install = new TaskDialogButton(portable ? "Download" : "Install now");
                var page = new TaskDialogPage
                {
                    Caption = AppPaths.AppName,
                    Heading = $"Version {check.Manifest!.Version} is available",
                    Text = portable
                        ? $"You have {current}. This copy isn't installed, so download the new version from the releases page."
                        : $"You have {current}. Download Speed Manager will close, update and start again. Running downloads continue afterwards.",
                    Icon = TaskDialogIcon.Information,
                    Buttons = { install, new TaskDialogButton("Later") },
                };
                if (TaskDialog.ShowDialog(page) == install) await InstallUpdateAsync();
                break;
        }
    }

    /// <summary>Download, verify and run the new installer, then exit so it can replace the app.</summary>
    public async Task InstallUpdateAsync()
    {
        if (_update?.Manifest is not { } manifest || _installingUpdate) return;
        if (UpdateService.InstalledFolder() is not { } folder)
        {
            Open(manifest.NotesUrl ?? UpdateService.ReleasesPage ?? manifest.Setup.Url); // portable copy: download by hand
            return;
        }
        _installingUpdate = true;
        try
        {
            _main.ShowUpdateProgress("Downloading the update…");
            var progress = new Progress<double>(p => _main.ShowUpdateProgress($"Downloading the update… {p * 100:0}%"));
            var setup = await UpdateService.DownloadSetupAsync(manifest, progress);
            _main.ShowUpdateProgress("Installing the update. Download Speed Manager will restart in a moment…");
            SaveResumeList();
            UpdateService.RunSetup(setup, folder);
            Exit();
        }
        catch (Exception ex)
        {
            _installingUpdate = false;
            _main.ShowUpdateError($"The update couldn't be installed: {ex.Message}");
        }
    }

    public void OpenReleaseNotes()
    {
        if ((_update?.Manifest?.NotesUrl ?? UpdateService.ReleasesPage) is { } url) Open(url);
    }

    /// <summary>Remember what was downloading so the updated app continues it.</summary>
    private void SaveResumeList()
    {
        var ids = Queue.Items.Where(d => d.IsRunning || d.Status is DownloadStatus.Queued).Select(d => d.Id).ToList();
        if (_resumePending && Json.TryRead<List<string>>(ResumeFile).Value is { } waiting) ids.AddRange(waiting); // from the update before this one
        try { Json.WriteAtomic(ResumeFile, ids); }
        catch { /* the downloads can still be resumed by hand */ }
    }

    /// <summary>Called at startup: continue downloads that were running when an update restarted the app. While this file or
    /// the list can't be read it is kept, and looked at again once a second.</summary>
    public void ResumeAfterUpdate()
    {
        _resumePending = true;
        if (Queue.Unread) return;
        var read = Json.TryRead<List<string>>(ResumeFile);
        if (read.State == ReadState.Unreadable) return;
        _resumePending = false;
        if (read.State == ReadState.Missing) return;
        var recent = DateTime.Now - File.GetLastWriteTime(ResumeFile) < TimeSpan.FromHours(1);
        var ids = read.Value ?? [];
        try { File.Delete(ResumeFile); } catch { /* ignored */ }
        if (!recent) return;
        foreach (var id in ids)
        {
            if (Queue.Find(id) is { } item) Queue.Resume(item);
        }
    }

    private static void Inform(string heading, string text) =>
        TaskDialog.ShowDialog(new TaskDialogPage
        {
            Caption = AppPaths.AppName,
            Heading = heading,
            Text = text,
            Icon = TaskDialogIcon.Information,
        });

    public AppSettings Settings { get; }

    public Scheduler Scheduler => _scheduler;

    /// <summary>Tests: the countdown that is showing, if one is.</summary>
    internal CountdownForm? Countdown => _countdown;

    // ---- Schedule ------------------------------------------------------------------------------

    /// <summary>What the schedule did. A start, a stop and a download's own start time are worth a notification when no
    /// window of the app is in front; a changed limit and a missed start are only said to someone who is in the app.</summary>
    private void OnScheduleSaid(string text, bool notice)
    {
        if (_main.InvokeRequired)
        {
            Post(() => OnScheduleSaid(text, notice));
            return;
        }
        if (notice) Notice(("Schedule", text), ToolTipIcon.Info);
        else if (Form.ActiveForm is not null) Announcer.Say(text);
    }

    /// <summary>The downloads have ended and something is to follow: ask whether it may, then count down.</summary>
    private void OnActionDue(WhenDone action, string why)
    {
        if (_main.InvokeRequired)
        {
            Post(() => OnActionDue(action, why));
            return;
        }
        if (IsExiting || _countdown is not null) return;
        if (_installingUpdate)
        {
            Notice(("Schedule", $"{why} An update is being installed, so nothing else was done."), ToolTipIcon.Info);
            return;
        }
        var verdict = PowerActions.Check(action);
        if (verdict.Refused is { } refused)
        {
            Notice(("Schedule", $"{why} {refused}"), ToolTipIcon.Warning);
            return;
        }
        var form = _countdown = new CountdownForm(this, verdict.Action, why, verdict.Note, CountdownSeconds, Queue.Clock);
        form.Ended += confirmed =>
        {
            _countdown = null;
            if (confirmed) Perform(verdict.Action);
            else if (!IsExiting) Announcer.Say(verdict.Action == WhenDone.ExitApp ? "Cancelled. Download Speed Manager stays open." : "Cancelled. The PC stays on.", important: true);
        };
        if (!Headless) form.Show(); // tests show it off screen themselves
    }

    private async void Perform(WhenDone action)
    {
        try
        {
            if (action == WhenDone.ExitApp)
            {
                Exit();
                return;
            }
            Queue.Flush(); // the list as it is now, whatever Windows does next
            if (PowerActions.Simulated)
            {
                Inform("A test copy leaves the PC alone", $"This is where the PC would {Scheduler.Name(action)}. This copy uses a test data folder, so it only says so.");
                return;
            }
            // Sleep and hibernate come back from the call when the PC is awake again: not on this thread.
            if (!await Task.Run(() => PowerActions.Do(action)))
                Notice(("Schedule", $"Windows didn't let the PC {Scheduler.Name(action)}."), ToolTipIcon.Warning);
            else if (action == WhenDone.ShutDown)
                Exit(); // Windows is closing everything: leave in good order
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "After the downloads");
        }
    }

    /// <summary>"Start at…" for the selected downloads.</summary>
    public async void ShowStartAt(IReadOnlyList<DownloadItem> items)
    {
        if (items.Count == 0) return;
        try
        {
            using var form = new StartAtForm(this, items);
            if (form.ShowDialog(_main.Visible ? _main : null) != DialogResult.OK) return;
            var at = form.Result;
            foreach (var item in items) await Queue.SetStartAtAsync(item, at);
            Announcer.Say(at is { } time
                ? $"{(items.Count == 1 ? items[0].DisplayName : $"{items.Count} downloads")}: starts {Schedule.Describe(time, Queue.Now)}"
                : "Start time removed");
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "Start at");
        }
    }

    /// <summary>Tests: the main window, which is otherwise only reached through commands.</summary>
    internal MainForm MainWindow => _main;

    public DownloadQueue Queue { get; }
    public Icon AppIcon { get; }
    public bool IsExiting { get; private set; }

    /// <summary>Run on the UI thread.</summary>
    public void Post(Action action)
    {
        if (_main.IsDisposed || !_main.IsHandleCreated) return;
        try { _main.BeginInvoke(action); }
        catch (InvalidOperationException) { /* the window closed in between (during exit) */ }
    }

    public void ShowMain()
    {
        _main.Show();
        if (_main.WindowState == FormWindowState.Minimized) _main.WindowState = FormWindowState.Normal;
        _main.Activate();
        Native.SetForegroundWindow(_main.Handle);
    }

    public void HandleCommand(AppCommand command)
    {
        if (command.Type == "exit")
        {
            Exit(); // pauses downloads (they resume later) and saves the list
            return;
        }
        if (command.Type == "update")
        {
            _ = UpdateNowAsync(); // from the browser extension's Update button, or --update
            return;
        }
        if (command.StartQueue) Queue.ResumeAll();
        if (command.Url is { Length: > 0 } url)
        {
            var request = new AddRequest(url, command.FileName, command.Folder, null, command.Headers(), command.StartNow, command.Size,
                Checksum: command.Checksum);
            if (command.Silent) Add(request, quiet: true);             // added without asking: never matched
            else if (!OfferToRefresh(request)) ShowAddDialog(request);
        }
        else if (!command.Tray && !command.StartQueue)
        {
            ShowMain();
        }
    }

    public void ShowAddDialog(string? url = null) => ShowAddDialog(new AddRequest(url ?? ""));

    public void ShowAddDialog(AddRequest prefill)
    {
        var form = new AddDownloadForm(Settings, prefill, AppIcon, this);
        form.FormClosed += (_, _) =>
        {
            if (form.DialogResult == DialogResult.OK && form.Result is { } request) Add(request, quiet: false);
        };
        form.Show();
    }

    public DownloadItem? Add(AddRequest request, bool quiet)
    {
        try
        {
            var item = Queue.Add(request);
            if (quiet) _quiet.Add(item.Id);
            return item;
        }
        catch (Exception ex)
        {
            ShowError("Couldn't add the download", ex.Message);
            return null;
        }
    }

    public ProgressForm ShowProgress(DownloadItem item, bool activate = true)
    {
        if (!_progress.TryGetValue(item.Id, out var form) || form.IsDisposed)
        {
            var created = new ProgressForm(this, item);
            created.FormClosed += (_, _) =>
            {
                if (_progress.TryGetValue(item.Id, out var current) && current == created) _progress.Remove(item.Id);
            };
            _progress[item.Id] = form = created;
        }
        form.Show();
        if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
        if (activate) form.Activate();
        return form;
    }

    private readonly Dictionary<string, RefreshAddressForm> _refresh = [];   // the downloads that wait for a new address right now

    /// <summary>A download's Refresh address window, made when there is none. From here on the download waits for a new address.
    /// Not shown: <see cref="ShowRefresh"/> does that, and tests show it off screen.</summary>
    internal RefreshAddressForm RefreshWindow(DownloadItem item)
    {
        if (!_refresh.TryGetValue(item.Id, out var form) || form.IsDisposed)
        {
            var created = new RefreshAddressForm(this, item);
            created.FormClosed += (_, _) =>
            {
                if (_refresh.TryGetValue(item.Id, out var current) && current == created) _refresh.Remove(item.Id);
            };
            _refresh[item.Id] = form = created;
        }
        return form;
    }

    /// <summary>Open, or bring forward, a download's Refresh address window.</summary>
    public RefreshAddressForm? ShowRefresh(DownloadItem item)
    {
        if (item.Status == DownloadStatus.Completed) return null;
        var form = RefreshWindow(item);
        form.Show();
        if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
        form.Activate();
        return form;
    }

    /// <summary>Every way to a new address ends here: check, replace, continue, and say what was found.</summary>
    public async Task<RebindResult> RefreshAsync(DownloadItem item, NewAddress address, CancellationToken ct = default)
    {
        var result = await Queue.RebindAsync(item, address, resume: true, ct);
        if (result.Ok) Announcer.Say($"{(result.NeedsRestart ? "" : $"Continuing {item.DisplayName} with the new address. ")}{result.Message}", important: true);
        return result;
    }

    private readonly Dictionary<string, PropertiesForm> _properties = [];

    /// <summary>Open, or bring forward, a download's Properties window.</summary>
    public PropertiesForm ShowProperties(DownloadItem item)
    {
        if (!_properties.TryGetValue(item.Id, out var form) || form.IsDisposed)
        {
            var created = new PropertiesForm(this, item);
            created.FormClosed += (_, _) =>
            {
                if (_properties.TryGetValue(item.Id, out var current) && current == created) _properties.Remove(item.Id);
            };
            _properties[item.Id] = form = created;
        }
        if (Headless) return form; // tests: no window appears on the desktop
        form.Show();
        if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
        form.Activate();
        return form;
    }

    private readonly Dictionary<string, ChecksumForm> _checksums = [];

    /// <summary>Open, or bring forward, a download's Checksum window.</summary>
    public ChecksumForm ShowChecksum(DownloadItem item)
    {
        if (!_checksums.TryGetValue(item.Id, out var form) || form.IsDisposed)
        {
            var created = new ChecksumForm(this, item);
            created.FormClosed += (_, _) =>
            {
                if (_checksums.TryGetValue(item.Id, out var current) && current == created) _checksums.Remove(item.Id);
            };
            _checksums[item.Id] = form = created;
        }
        if (Headless) return form; // tests: no window appears on the desktop
        form.Show();
        if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
        form.Activate();
        return form;
    }

    /// <summary>Tests: answers a question instead of the dialog (heading, the button that says yes).</summary>
    internal static Func<string, string, bool>? ConfirmOverride;

    private static bool Confirm(IWin32Window? owner, string heading, string text, string yes)
    {
        if (ConfirmOverride is { } answer) return answer(heading, yes);
        var go = new TaskDialogButton(yes);
        var page = new TaskDialogPage
        {
            Caption = AppPaths.AppName, Heading = heading, Text = text, Icon = TaskDialogIcon.Warning,
            Buttons = { go, TaskDialogButton.Cancel }, DefaultButton = TaskDialogButton.Cancel,
        };
        return (owner is null ? TaskDialog.ShowDialog(page) : TaskDialog.ShowDialog(owner, page)) == go;
    }

    /// <summary>Open a finished file. One that doesn't match its checksum is opened only after a question whose default is no.</summary>
    public bool OpenFile(DownloadItem item, IWin32Window? owner)
    {
        if (item.TargetPath is not { } path) return false;
        if (item.Verify == VerifyState.Mismatch && !Confirm(owner, $"Open \"{item.DisplayName}\" although it doesn't match its checksum?",
                Format.Checksum(item), "Open anyway")) return false;
        Open(path);
        return true;
    }

    /// <summary>Download a finished file once more, after asking: the file that is there now is deleted first.</summary>
    public bool DownloadAgain(DownloadItem item, IWin32Window? owner)
    {
        if (!Confirm(owner, $"Download \"{item.DisplayName}\" again?", "The file that is there now will be deleted, and the download starts from the beginning.", "Delete and download again")) return false;
        CloseWindows(item);
        _ = RunAsync();
        return true;

        async Task RunAsync()
        {
            try
            {
                var again = await Queue.DownloadAgainAsync(item, replace: true);
                Announcer.Say($"Downloading {again.DisplayName} again");
            }
            catch (Exception ex) { ShowError("Couldn't download it again", ex.Message); }
        }
    }

    /// <summary>Delete a finished file and its entry in the list, after asking.</summary>
    public bool DeleteFile(DownloadItem item, IWin32Window? owner)
    {
        if (!Confirm(owner, $"Delete \"{item.DisplayName}\"?", "The file is deleted from the disk and the download is removed from the list.", "Delete")) return false;
        CloseWindows(item);
        _ = Queue.RemoveAsync(item, deleteFile: true);
        Announcer.Say($"Deleted {item.DisplayName}");
        return true;
    }

    /// <summary>A download handed over while a Refresh address window waits: when it fits that download it goes to the
    /// window instead of becoming a new download. The window's user still has to press Continue.</summary>
    internal bool OfferToRefresh(AddRequest request)
    {
        if (_refresh.Count == 0 || !Uri.TryCreate(request.Url, UriKind.Absolute, out var found)) return false;
        var best = _refresh.Values.Where(form => !form.IsDisposed && !form.Checking) // a check under way keeps its address
            .Select(form => (Form: form, Score: RefreshMatch.Score(form.Item, found, request.FileName, request.Size, windowOpen: true)))
            .Where(m => m.Score > 0).OrderByDescending(m => m.Score).FirstOrDefault();
        if (best.Form is null) return false;
        best.Form.Offer(request);
        return true;
    }

    /// <summary>For New download: the download this address can hardly be anything but the rest of, or null.</summary>
    internal DownloadItem? FindRefreshTarget(string url, string? name, long? size) =>
        !Uri.TryCreate(url, UriKind.Absolute, out var found) ? null
        : Queue.Items.Select(d => (Item: d, Score: RefreshMatch.Score(d, found, name, size, windowOpen: _refresh.ContainsKey(d.Id))))
            .Where(m => m.Score > 0).OrderByDescending(m => m.Score).Select(m => m.Item).FirstOrDefault();

    public void CloseProgress(DownloadItem item)
    {
        if (_progress.Remove(item.Id, out var form)) form.Close();
    }

    /// <summary>Close every window of a download that is being deleted: its progress, Properties, Refresh address and Checksum.</summary>
    public void CloseWindows(DownloadItem item)
    {
        CloseProgress(item);
        if (_properties.Remove(item.Id, out var properties)) properties.Close();
        if (_refresh.Remove(item.Id, out var refresh)) refresh.Close();
        if (_checksums.Remove(item.Id, out var checksum)) checksum.Close();
    }

    public void ShowOptions(OptionsTab tab = OptionsTab.General)
    {
        using var form = new OptionsForm(this, tab);
        _optionsOpen = true;
        try
        {
            if (form.ShowDialog(_main.Visible ? _main : null) == DialogResult.OK) ApplySettings();
        }
        finally { _optionsOpen = false; }
    }

    public void ApplySettings()
    {
        try { Settings.Save(); }
        catch (Exception ex) { ShowError("Couldn't save settings", ex.Message); }
        UseSettings();
    }

    /// <summary>Everything that follows the settings, after they were changed or read late.</summary>
    private void UseSettings()
    {
        Queue.ApplySettings();
        if (Settings.Unread) return; // the user may have turned the rest off
        if (_clipboard is not null) _clipboard.Enabled = Settings.MonitorClipboard;
        if (_firstCheckDone && _updateTimer.Interval != CheckIntervalMs) _updateTimer.Interval = CheckIntervalMs;
        if (Settings.CheckForUpdates) _updateTimer.Start();
        else _updateTimer.Stop();
        try
        {
            Startup.Apply(Settings.LaunchOnStartup);
            if (Settings.BrowserIntegration) BrowserIntegration.Register();
            else BrowserIntegration.Unregister();
        }
        catch (Exception ex)
        {
            ShowError("Couldn't update the Windows integration", ex.Message);
        }
    }

    public void SetGlobalSpeedLimit(long bytesPerSecond)
    {
        Queue.ChooseSpeedLimit(bytesPerSecond); // chosen by hand: it applies now, also during a scheduled limit's hours
        ApplySettings();
    }

    /// <summary>Tests: what the clipboard holds, without touching the real one.</summary>
    internal static Func<string?>? ClipboardOverride;

    /// <summary>The clipboard's text, or null when it holds none or another program has it.</summary>
    internal static string? ClipboardText()
    {
        if (ClipboardOverride is { } fake) return fake();
        try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
        catch (System.Runtime.InteropServices.ExternalException) { return null; }
    }

    /// <summary>Tests: receives what would be copied, so the real clipboard is left alone.</summary>
    internal static Action<string>? CopyOverride;

    public void CopyToClipboard(string text)
    {
        if (CopyOverride is { } capture)
        {
            capture(text);
            return;
        }
        _clipboard?.Ignore(text);
        Clipboard.SetText(text);
    }

    public void NotifyHidden()
    {
        if (_hiddenNoticeShown) return;
        _hiddenNoticeShown = true;
        _tray.ShowBalloonTip(3000, "Download Speed Manager is still running",
            "Downloads continue in the background. Right-click the icon to exit.", ToolTipIcon.Info);
    }

    public async void Exit()
    {
        if (IsExiting) return;
        IsExiting = true;
        _trayTimer.Stop();
        _updateTimer.Stop();
        _countdown?.Close();
        if (!_installingUpdate) _scheduler.EndRun(); // an update brings the app straight back, and the run goes on; any other exit ends it
        _scheduler.Dispose(); // takes the wake timer back: a PC must not wake for an app that isn't running
        foreach (var form in _progress.Values.ToList()) form.Close();
        foreach (var form in _properties.Values.ToList()) form.Close();
        foreach (var form in _refresh.Values.ToList()) form.Close();
        foreach (var form in _checksums.Values.ToList()) form.Close();
        _main.Hide();
        try
        {
            await Queue.ShutdownAsync(); // pause running downloads so they resume next time
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "Exit"); // still finish exiting: otherwise the app could never be closed
        }
        NetworkWatch.Stop();
        _tray.Visible = false;
        _main.Close();
        ExitThread();
    }

    /// <summary>The multi-size icon embedded from Assets\app.ico (drawn at runtime if missing).</summary>
    private static Icon LoadIcon()
    {
        using var stream = typeof(Shell).Assembly.GetManifestResourceStream("app.ico");
        return stream is null ? Glyphs.LogoIcon(32) : new Icon(stream);
    }

    public static void ShowError(string heading, string text) =>
        TaskDialog.ShowDialog(new TaskDialogPage
        {
            Caption = "Download Speed Manager",
            Heading = heading,
            Text = text,
            Icon = TaskDialogIcon.Error,
        });

    public static string? AsHttpUrl(string? text)
    {
        text = text?.Trim();
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.AbsoluteUri : null;
    }

    public static string FileNameFromUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? Http.FileNameFromUrl(uri) : "";

    public static void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { ShowError("Couldn't open", ex.Message); }
    }

    public static void Reveal(DownloadItem item)
    {
        if (item.TargetPath is { } path && File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
        else if (Directory.Exists(item.Folder)) Open(item.Folder);
    }

    private void OnItemChanged(DownloadItem item)
    {
        if (item.Status == DownloadStatus.Connecting && Settings.ShowProgressWindow
            && !_quiet.Contains(item.Id) && !_progress.ContainsKey(item.Id))
        {
            ShowProgress(item);
        }
        // A failure changes one word in the list and opens no window. Say it, once, unless the download was added to be quiet.
        // These calls arrive late: two changes in a row can both find the download already failed. Tell each failure once.
        if (!item.IsRunning) // the run ended: its networks are found again by the next one
            foreach (var key in _lanesSaid.Keys.Where(k => k.Id == item.Id).ToList()) _lanesSaid.Remove(key);
        if (item.Status != DownloadStatus.Error) _failedTold.Remove(item.Id);
        else if (_failedTold.Add(item.Id) && !_quiet.Contains(item.Id)) _failed.Add(item.DisplayName, item.Error ?? "");
    }

    /// <summary>One sentence when a download starts or stops using a network; nothing while a network is checked, or rests
    /// again after a check that failed. Not important: it interrupts nothing.</summary>
    private void SayNetworkChanges(DownloadItem item)
    {
        foreach (var lane in item.SnapshotLanes().Skip(1))
        {
            var key = (item.Id, lane.Name);
            var known = _lanesSaid.TryGetValue(key, out var before);
            if (known && before == lane.State) continue;
            _lanesSaid[key] = lane.State;
            var text = lane.State switch
            {
                LaneState.Active => $"{item.DisplayName} now also uses {lane.Name}.",
                LaneState.Refused => $"{lane.Name} is not used for {item.DisplayName}. {Format.Sentence(lane.Reason)}",
                LaneState.Resting or LaneState.Gone when known && before == LaneState.Active
                    => $"{item.DisplayName} no longer uses {lane.Name}. {Format.Sentence(lane.Reason)}",
                _ => null,
            };
            if (text is not null) Announcer.Say(text.TrimEnd());
        }
    }

    private void OnItemCompleted(DownloadItem item)
    {
        if (_progress.TryGetValue(item.Id, out var form) && form.CloseWhenDone) CloseProgress(item);
        if (_refresh.Remove(item.Id, out var refresh)) refresh.Close(); // a complete download needs no new address
        if (_quiet.Remove(item.Id)) return;
        if (Settings.ShowCompletionDialog) new CompletedForm(this, item).Show(); // the dialog says it
        else if (item.Verify == VerifyState.Mismatch) _mismatched.Add(item.DisplayName, Format.Checksum(item));
        else _finished.Add(item.DisplayName, item.Verify == VerifyState.Verified ? Format.Checksum(item) : "");
    }

    /// <summary>
    /// One notice, by one route. While a window of the app is active the screen reader is told directly and nothing pops up:
    /// the list already shows it. Otherwise Windows shows a notification, which screen readers read by themselves.
    /// </summary>
    private void Notice((string Title, string Text) notice, ToolTipIcon icon)
    {
        Noticed?.Invoke(notice.Title, notice.Text);
        if (Form.ActiveForm is not null) Announcer.Say($"{notice.Title}: {notice.Text}", important: true);
        else if (!Headless) _tray.ShowBalloonTip(4000, notice.Title, notice.Text, icon);
    }

    private void BuildTray()
    {
        var menu = new ContextMenuStrip { Renderer = Theme.Renderer };
        var open = new ToolStripMenuItem("Open Download Speed Manager", null, (_, _) => ShowMain());
        open.Font = new Font(open.Font, FontStyle.Bold);
        // Shown once a check finds a newer version: one click downloads, verifies and installs it.
        _trayInstall.Image = Glyphs.Render(Glyphs.Download, 16, Theme.Success);
        _trayInstall.Click += async (_, _) => await InstallUpdateAsync();
        var speed = new ToolStripMenuItem("Speed limit", Glyphs.Render(Glyphs.Speed, 16));
        speed.DropDownOpening += (_, _) => Dsm.Ui.MainForm.FillSpeedMenu(speed.DropDownItems, this);
        Dsm.Ui.MainForm.FillSpeedMenu(speed.DropDownItems, this);
        var whenDone = new ToolStripMenuItem("When downloads finish", Glyphs.Render(Glyphs.Clock, 16));
        whenDone.DropDownOpening += (_, _) => Dsm.Ui.MainForm.FillWhenDoneMenu(whenDone.DropDownItems, this);
        Dsm.Ui.MainForm.FillWhenDoneMenu(whenDone.DropDownItems, this);
        menu.Items.AddRange(
        [
            open,
            new ToolStripMenuItem("Add URL…", Glyphs.Render(Glyphs.Add, 16), (_, _) => ShowAddDialog()),
            new ToolStripSeparator(),
            new ToolStripMenuItem("Resume all", Glyphs.Render(Glyphs.Play, 16, Theme.Success), (_, _) => Queue.ResumeAll()),
            new ToolStripMenuItem("Pause all", Glyphs.Render(Glyphs.Pause, 16, Theme.Warning), async (_, _) => await Queue.PauseAllAsync()),
            speed,
            whenDone,
            new ToolStripSeparator(),
            _trayInstall,
            new ToolStripMenuItem("Check for updates…", null, async (_, _) => await CheckForUpdatesNowAsync()),
            new ToolStripMenuItem("Exit", null, (_, _) => Exit()),
        ]);
        _tray.Icon = new Icon(AppIcon, SystemInformation.SmallIconSize);
        _tray.Text = AppPaths.AppName;
        _tray.ContextMenuStrip = menu;
        _tray.Visible = !Headless;
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowMain();
        };
        _tray.BalloonTipClicked += (_, _) => ShowMain();
    }

    private void UpdateTray()
    {
        var items = Queue.Items;
        var active = items.Count(d => d.IsActive);
        var waiting = items.Count(d => d.IsActive && d.Waiting != WaitReason.None);
        var speed = items.Where(d => d.Status == DownloadStatus.Downloading).Sum(d => d.Speed);
        var schedule = _scheduler.Status(); // "Next start tomorrow 01:00", when nothing is running
        var text = active > 0 && waiting == active ? $"{AppPaths.AppName}\n{Format.Waiting(items)}"
            : active > 0 ? $"{AppPaths.AppName}\n{active} active, {Format.Speed(speed, "0 B/s")}"
            : schedule.Length > 0 ? $"{AppPaths.AppName}\n{schedule}"
            : AppPaths.AppName;
        if (_tray.Text != text) _tray.Text = text.Length > 127 ? text[..127] : text;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (!Headless) SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
            _tray.Dispose();
            _trayTimer.Dispose();
            _scheduler.Dispose();
            _updateTimer.Dispose();
            _clipboard?.Dispose();
            _finished.Dispose();
            _failed.Dispose();
            _mismatched.Dispose();
        }
        base.Dispose(disposing);
    }
}
