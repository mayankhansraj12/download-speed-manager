using Dsm.Engine;
using Dsm.Integration;
using Dsm.Platform;
using Dsm.Updates;

namespace Dsm.Ui;

internal enum OptionsTab { General, Connection, Networks, Scheduler, Folders, Browser, Updates }

/// <summary>Options: a navigation pane on the left and one page per section.</summary>
internal sealed class OptionsForm : Form
{
    private static readonly string[] Themes = ["Dark", "Light", "System"];
    private readonly AppSettings _settings;
    private readonly CheckBox _startup = Check("&Start Download Speed Manager when Windows starts");
    private readonly CheckBox _clipboard = Check("Offer to download links copied to the &clipboard");
    private readonly CheckBox _progress = Check("Show a &progress window for each download");
    private readonly CheckBox _completed = Check("Show a &dialog when a download finishes");
    private readonly CheckBox _tray = Check("Keep &running in the notification area when the window is closed");
    private readonly CheckBox _keepAwake = Check("Keep the PC &awake while downloads are running");
    private readonly ComboBox _theme = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = UiKit.Em(140) };
    private readonly NumericUpDown _connections = Number(1, 32);
    private readonly NumericUpDown _concurrent = Number(1, 16);
    private readonly NumericUpDown _limit = Number(0, 1_000_000);
    private readonly CheckBox _ipv4 = Check("Prefer &IPv4 connections (falls back to IPv6 automatically)");
    private readonly CheckBox _schedStart = Check("&Start downloads at");
    private readonly TimeBox _schedStartTime = new() { AccessibleName = "Start time", Margin = new Padding(6, 3, 0, 0) };
    private readonly CheckBox _schedStop = Check("&Pause all downloads at");
    private readonly TimeBox _schedStopTime = new() { AccessibleName = "Pause time", Margin = new Padding(6, 3, 0, 0) };
    private readonly DaysPicker _schedDays = new(once: true);
    private readonly Label _schedNote = Note("");
    private readonly ComboBox _whenDone = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = UiKit.Em(190) };
    private readonly List<WhenDone> _whenDoneChoices = [];
    private readonly CheckBox _wake = Check("Wa&ke the PC from sleep for a start");
    private readonly Label _wakeNote = Note("");
    private readonly string _wakeLine = ""; // what the power plan says about wake timers
    private readonly SmoothListView _limits = new() { AccessibleName = "Limits by time of day" };
    private readonly List<LimitRule> _rules = []; // a copy: nothing changes until OK
    private Action _limitsChanged = () => { };
    private readonly Func<DateTime> _now;
    private readonly int _schedulerSection;
    private readonly CheckBox _networks = Check("&Use other networks as well for large downloads");
    private readonly Label _ownRoute = Note("Looking for networks…");
    private readonly CheckedListBox _networkList = new()
    {
        CheckOnClick = true, IntegralHeight = false, Width = UiKit.Em(470), Height = UiKit.Em(84), Margin = new Padding(0, 2, 0, 4),
        AccessibleName = "Other networks to use",
    };
    private readonly CheckBox _metered = Check("Use &metered networks too (mobile data, hotspots)");
    private readonly HashSet<string> _chosenNetworks = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<LinkView> _networkViews = [];
    private bool _fillingNetworks;

    /// <summary>Done when the list of networks has been read and shown. Tests wait for it.</summary>
    internal Task NetworksShown { get; private set; } = Task.CompletedTask;
    private readonly TextBox _folder = new();
    private readonly CheckBox _byCategory = Check("Save files into &category folders (Video, Audio, Documents, …)");
    private readonly CheckBox _mark = Check("&Mark downloaded files as coming from the internet (recommended)");
    private readonly Label _markDrive = Note("");
    private readonly CheckBox _findChecksums = Check("Look for a published chec&ksum of programs, archives and disc images");
    private readonly CheckBox _browser = Check("&Catch downloads from Chrome, Edge, Brave and Firefox");
    private readonly CheckBox _checkUpdates = Check("Check for &updates automatically");
    private readonly CheckBox _autoInstall = Check("&Install updates without asking when no downloads are running");
    private static readonly (string Text, int Hours)[] Intervals = [("Every hour", 1), ("Every 6 hours", 6), ("Every day", 24)];
    private readonly ComboBox _interval = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = UiKit.Em(140) };
    private readonly Label _updateStatus = Note("");
    private readonly FlowLayoutPanel _browserStatus = new()
    {
        AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0, 4, 0, 4),
    };
    private readonly System.Windows.Forms.Timer _browserTimer = new() { Interval = 2000 }; // turns "ready" into "connected" while the extension is added
    private readonly Panel _pages = new() { Dock = DockStyle.Fill, Padding = new Padding(20, 14, 20, 6) };
    private readonly List<(RadioButton Nav, Control Page)> _sections = [];

    public OptionsForm(Shell shell, OptionsTab tab)
    {
        _settings = shell.Settings;
        _now = () => shell.Queue.Now;
        UiKit.Dialog(this, "Options");
        Icon = shell.AppIcon;
        AutoSize = false; // the page area fills the window, so it can't size itself
        // Grows with Windows' Text size, but never past the screen: the page then scrolls.
        var room = (Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen)?.WorkingArea.Size ?? new Size(int.MaxValue, int.MaxValue);
        // Tall enough for the Connection page with its list of limits.
        ClientSize = new Size(Math.Min(this.Em(700), room.Width - LogicalToDeviceUnits(40)), Math.Min(this.Em(480), room.Height - LogicalToDeviceUnits(80)));

        var nav = new FlowLayoutPanel
        {
            Dock = DockStyle.Left,
            Width = this.Em(172),
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            BackColor = Theme.Sidebar,
            Padding = new Padding(8, 12, 8, 8),
            AccessibleName = "Sections",
            AccessibleRole = AccessibleRole.PageTabList,
        };
        _theme.Items.AddRange(Themes);
        _folder.Width = this.Em(330);
        _folder.Margin = new Padding(0, 4, 0, 0); // centred on the taller button
        var folderRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 4), AccessibleName = "" };
        _folder.AccessibleName = "Download folder";
        _browserStatus.AccessibleName = "Browsers";
        folderRow.Controls.AddRange([_folder, UiKit.Button("&Browse…", (_, _) => Browse())]);

        AddSection(nav, "General", Glyphs.Settings, Page([_startup, _clipboard, _progress, _completed, _tray, _keepAwake,
            Note("The screen can still turn off. Closing the lid or pressing the power button still puts the PC to sleep, " +
                 "and a laptop on battery may sleep after a few minutes anyway. Downloads continue when the PC wakes up."),
            Row("&Theme", _theme), Note("A new theme is used the next time the app starts. A Windows contrast theme always uses its own colours."), .. IsolatedNote()]));
        AddSection(nav, "Connection", Glyphs.Speed, Page([
            Row("&Connections per download", _connections),
            Row("&Downloads at the same time", _concurrent),
            Row("Overall speed &limit (KB/s, 0 = no limit)", _limit),
            _ipv4,
            Note("More connections help on slow or distant servers. Some servers refuse extra connections; the app then uses fewer automatically."),
            .. LimitControls(shell)]));
        var networksCaption = UiKit.Caption("&Other networks to use");
        var refreshNetworks = UiKit.Button("&Refresh", (_, _) => NetworksShown = LoadNetworksAsync());
        AddSection(nav, "Networks", Glyphs.Globe, Page(_networks,
            Note("A download normally uses one network: the one Windows chooses. With this on, a download of 16 MB or more also uses " +
                 "the networks ticked here, each with its own connections, so their speeds add up. It helps with two separate internet " +
                 "lines, such as broadband and a phone. Two connections to the same router share one line."),
            _ownRoute, networksCaption, _networkList, refreshNetworks, _metered,
            Note("A metered network is left alone while a speed limit is set. A VPN is never bypassed: while Windows sends downloads " +
                 "through one, no other network is used. Some servers give a download to one network only; the app notices and carries on with that one.")));
        void NetworksEnabled()
        {
            _networkList.Enabled = _metered.Enabled = refreshNetworks.Enabled = _networks.Checked;
            networksCaption.ForeColor = _networks.Checked ? Theme.Text : Theme.Muted; // the caption dims with its list
            // Turned on with nothing chosen yet: tick what can be used as it is. The user sees it before OK.
            if (_networks.Checked && _chosenNetworks.Count == 0)
            {
                foreach (var view in _networkViews.Where(v => v.Use == LinkUse.Usable)) _chosenNetworks.Add(view.Adapter.Id);
                ShowNetworks();
            }
        }
        _networks.CheckedChanged += (_, _) => NetworksEnabled();
        _networkList.ItemCheck += (_, e) =>
        {
            if (_fillingNetworks || e.Index >= _networkViews.Count) return;
            var id = _networkViews[e.Index].Adapter.Id;
            if (e.NewValue == CheckState.Checked) _chosenNetworks.Add(id);
            else _chosenNetworks.Remove(id);
        };
        _schedulerSection = _sections.Count;
        AddSection(nav, "Scheduler", Glyphs.Clock, SchedulerPage());
        AddSection(nav, "Save to", Glyphs.Folder, Page(UiKit.Caption("Download &folder"), folderRow, _byCategory, _mark,
            Note("Windows then checks downloaded programs with SmartScreen and opens downloaded Office documents in Protected View, " +
                 "as it does for files saved by a browser. Drives formatted as FAT32 or exFAT can't keep this mark."),
            _markDrive, _findChecksums,
            Note("When such a download has finished, the app asks its server for a checksum file next to it (such as SHA256SUMS) and compares. " +
                 "The sign-in of the download is not sent with these requests.")));
        AddSection(nav, "Browser", Glyphs.Link, Page([_browser, _browserStatus, .. IsolatedNote(),
            Note("1. Open chrome://extensions (or edge://extensions) and turn on Developer mode.\n" +
                 "2. Choose \"Load unpacked\" and select the extension folder.\n" +
                 "3. Downloads you start in the browser now open here."),
            UiKit.Button("Open &extension folder", (_, _) => OpenExtensionFolder())]));
        _interval.Items.AddRange([.. Intervals.Select(i => i.Text)]);
        var checkNow = UiKit.Button("Check &now", async (_, _) =>
        {
            await shell.CheckForUpdatesNowAsync();
            _updateStatus.Text = UpdateStatus(shell);
        });
        var intervalRow = Row("&How often to check", _interval);
        AddSection(nav, "Updates", Glyphs.Download, Page(_checkUpdates, intervalRow, _autoInstall,
            _updateStatus, checkNow, Note(UpdateSource())));
        void UpdateEnabled()
        {
            _autoInstall.Enabled = _interval.Enabled = _checkUpdates.Checked;
            intervalRow.Controls[0].ForeColor = _checkUpdates.Checked ? Theme.Text : Theme.Muted; // the caption dims with its field
        }
        _checkUpdates.CheckedChanged += (_, _) => UpdateEnabled();
        Select((int)tab);

        _startup.Checked = _settings.LaunchOnStartup;
        _clipboard.Checked = _settings.MonitorClipboard;
        _progress.Checked = _settings.ShowProgressWindow;
        _completed.Checked = _settings.ShowCompletionDialog;
        _tray.Checked = _settings.CloseToTray;
        _keepAwake.Checked = _settings.KeepAwake;
        _theme.SelectedItem = Themes.Contains(_settings.Theme) ? _settings.Theme : "Dark";
        _connections.Value = Math.Clamp(_settings.DefaultConnections, 1, 32);
        _concurrent.Value = Math.Clamp(_settings.MaxConcurrent, 1, 16);
        _limit.Value = Math.Clamp(_settings.GlobalSpeedLimit / 1024, 0, 1_000_000);
        _ipv4.Checked = _settings.PreferIPv4;
        foreach (var id in _settings.OtherNetworks ?? []) _chosenNetworks.Add(id);
        _metered.Checked = _settings.UseMeteredNetworks;
        _networks.Checked = _settings.UseOtherNetworks;
        NetworksEnabled();
        NetworksShown = LoadNetworksAsync();
        var schedule = _settings.Schedule;
        _schedStart.Checked = schedule.StartEnabled;
        _schedStartTime.Value = schedule.StartTime;
        _schedStop.Checked = schedule.StopEnabled;
        _schedStopTime.Value = schedule.StopTime;
        _schedDays.Value = schedule.Days;
        if (schedule.OnceOn is not null) _schedDays.Once = true;
        var (canSleep, canHibernate) = PowerActions.Can();
        bool Able(WhenDone action) => action switch
        {
            WhenDone.Sleep => canSleep,
            WhenDone.Hibernate => canHibernate,
            _ => true,
        };
        // Only what this PC can do, and whatever is set already (settings can come from another PC).
        bool Offered(WhenDone action) => schedule.WhenDone == action || Able(action);
        foreach (var action in Enum.GetValues<WhenDone>().Where(Offered))
        {
            _whenDoneChoices.Add(action);
            _whenDone.Items.Add(WhenDoneText(action));
        }
        _whenDone.SelectedIndex = Math.Max(0, _whenDoneChoices.IndexOf(schedule.WhenDone));
        _wake.Checked = schedule.Wake;
        _wakeLine = WakeTimer.Describe(WakeTimer.Policy().Mains, canSleep || canHibernate);
        _rules.AddRange(schedule.Limits.Select(r => new LimitRule { Days = r.Days, From = r.From, To = r.To, BytesPerSecond = r.BytesPerSecond }));
        RenderLimits();
        ShowSchedule();
        _schedStart.CheckedChanged += (_, _) => ShowSchedule();
        _schedStop.CheckedChanged += (_, _) => ShowSchedule();
        _schedStartTime.TextChanged += (_, _) => ShowSchedule();
        _schedStopTime.TextChanged += (_, _) => ShowSchedule();
        _schedDays.Changed += (_, _) => ShowSchedule();
        _startup.CheckedChanged += (_, _) => ShowSchedule();
        _wake.CheckedChanged += (_, _) => ShowSchedule();
        _keepAwake.CheckedChanged += (_, _) => ShowSchedule();
        _folder.Text = _settings.DownloadFolder;
        _byCategory.Checked = _settings.SortByCategory;
        _mark.Checked = _settings.MarkDownloads;
        _findChecksums.Checked = _settings.FindChecksums;
        ShowMarkDrive();
        _mark.CheckedChanged += (_, _) => ShowMarkDrive();
        _folder.TextChanged += (_, _) => ShowMarkDrive();
        _browser.Checked = _settings.BrowserIntegration;
        _checkUpdates.Checked = _settings.CheckForUpdates;
        _autoInstall.Checked = _settings.AutoInstallUpdates;
        UpdateEnabled();
        _interval.SelectedIndex = Math.Max(0, Array.FindIndex(Intervals, i => i.Hours >= _settings.UpdateCheckHours));
        _updateStatus.Text = UpdateStatus(shell);
        RenderBrowserStatus();
        _browser.CheckedChanged += (_, _) => RenderBrowserStatus();
        _browserTimer.Tick += (_, _) => RenderBrowserStatus();
        _browserTimer.Start();
        FormClosed += (_, _) => _browserTimer.Dispose();

        var ok = UiKit.Button("OK", (_, _) => Save());
        var cancel = UiKit.Button("Cancel", (_, _) => Close());
        // Docking runs from the last control added: the navigation pane takes the full height,
        // and the buttons sit under the page.
        Controls.Add(_pages);
        var buttons = UiKit.ButtonRow(cancel, ok);
        Controls.Add(buttons);
        Controls.Add(nav);
        // Tab goes sections, page, buttons: the order they are read in, not the order docking needs.
        nav.TabIndex = 0;
        _pages.TabIndex = 1;
        buttons.TabIndex = 2;
        _pages.AccessibleName = "";
        AcceptButton = ok;
        CancelButton = cancel;
    }

    /// <summary>"Shut down the PC", "Do nothing": the choices for after the downloads.</summary>
    internal static string WhenDoneText(WhenDone action) => action switch
    {
        WhenDone.ExitApp => "Exit Download Speed Manager",
        WhenDone.Sleep => "Put the PC to sleep",
        WhenDone.Hibernate => "Hibernate the PC",
        WhenDone.ShutDown => "Shut down the PC",
        _ => "Do nothing",
    };

    private FlowLayoutPanel SchedulerPage()
    {
        static FlowLayoutPanel Line(params Control[] controls)
        {
            var line = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty }.Called("");
            line.Controls.AddRange(controls);
            return line;
        }
        return Page(
            Line(_schedStart, _schedStartTime),
            Line(_schedStop, _schedStopTime),
            Row("&Days", _schedDays.Choice),
            _schedDays.List,
            _schedNote,
            Row("&When those downloads have finished", _whenDone),
            _wake,
            _wakeNote);
    }

    /// <summary>The list of limits by time of day, for the Connection page: caption, list, three buttons and a note.</summary>
    private Control[] LimitControls(Shell shell)
    {
        _limits.View = View.Details;
        _limits.FullRowSelect = true;
        _limits.MultiSelect = false;
        _limits.HideSelection = false;
        _limits.Dock = DockStyle.Fill;
        _limits.Columns.Add("Days", UiKit.Em(170));
        _limits.Columns.Add("From", UiKit.Em(80));
        _limits.Columns.Add("To", UiKit.Em(80));
        _limits.Columns.Add("Limit", UiKit.Em(104));
        Theme.StyleList(_limits);
        var frame = new Panel { Size = new Size(UiKit.Em(440), UiKit.Em(84)), Padding = new Padding(1), BackColor = Theme.Border, Margin = new Padding(0, 0, 0, 4) }.Called("");
        frame.Controls.Add(_limits);
        var add = UiKit.Button("&Add…", (_, _) => EditLimit(shell, null));
        var edit = UiKit.Button("&Edit…", (_, _) => EditLimit(shell, SelectedRule()));
        var remove = UiKit.Button("&Remove", (_, _) => RemoveLimit());
        add.Margin = Padding.Empty;
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty }.Called("");
        buttons.Controls.AddRange([add, edit, remove]);
        void Enable()
        {
            add.Enabled = _rules.Count < 8;
            edit.Enabled = remove.Enabled = SelectedRule() is not null;
        }
        _limits.SelectedIndexChanged += (_, _) => Enable();
        _limits.DoubleClick += (_, _) => { if (SelectedRule() is { } rule) EditLimit(shell, rule); };
        _limits.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Delete) RemoveLimit();
            else if (e.KeyCode == Keys.Enter && SelectedRule() is { } rule) EditLimit(shell, rule);
            else return;
            e.Handled = e.SuppressKeyPress = true;
        };
        _limitsChanged = Enable;
        Enable();
        var caption = UiKit.Caption("Limits by &time of day");
        caption.Margin = new Padding(0, 10, 0, 4);
        return
        [
            caption, frame, buttons,
            Note("During its hours a limit from this list replaces the overall speed limit; 0 means no limit. When two cover the same time, the one higher in the list applies."),
        ];
    }

    private LimitRule? SelectedRule() => _limits.SelectedIndices.Count > 0 ? _rules[_limits.SelectedIndices[0]] : null;

    private void RenderLimits()
    {
        var first = System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        var selected = _limits.SelectedIndices.Count > 0 ? _limits.SelectedIndices[0] : -1;
        _limits.BeginUpdate();
        _limits.Items.Clear();
        foreach (var rule in _rules)
        {
            var days = Schedule.Describe(rule.Days, first);
            _limits.Items.Add(new ListViewItem([char.ToUpperInvariant(days[0]) + days[1..], TimeBox.Show(rule.From), TimeBox.Show(rule.To),
                rule.BytesPerSecond > 0 ? Format.Limit(rule.BytesPerSecond) : "No limit"]));
        }
        _limits.EndUpdate();
        if (_limits.Items.Count > 0) _limits.Items[Math.Clamp(selected, 0, _limits.Items.Count - 1)].Selected = true;
        _limitsChanged();
    }

    private void EditLimit(Shell shell, LimitRule? rule)
    {
        if (rule is null && _rules.Count >= 8) return;
        using var form = new LimitRuleForm(shell, rule);
        if (form.ShowDialog(this) != DialogResult.OK || form.Result is not { } result) return;
        var at = rule is null ? _rules.Count : _rules.IndexOf(rule);
        if (rule is null) _rules.Add(result);
        else _rules[at] = result;
        RenderLimits();
        _limits.Items[at].Selected = _limits.Items[at].Focused = true;
        Announcer.Say(rule is null ? "Speed limit added" : "Speed limit changed");
    }

    private void RemoveLimit()
    {
        if (SelectedRule() is not { } rule) return;
        _rules.Remove(rule);
        RenderLimits();
        Announcer.Say("Speed limit removed");
    }

    /// <summary>The schedule as the page has it, or the field that is wrong and what to say about it.</summary>
    private (ScheduleSettings? Schedule, Control? Field, string? Problem) ReadSchedule()
    {
        var (start, stop) = (_schedStart.Checked, _schedStop.Checked);
        if (start && _schedStartTime.Value is null) return (null, _schedStartTime, "Type the time to start at, for example 01:00.");
        if (stop && _schedStopTime.Value is null) return (null, _schedStopTime, "Type the time to pause at, for example 07:00.");
        if (start && stop && _schedStartTime.Value == _schedStopTime.Value) return (null, _schedStopTime, "The start and the pause can't be at the same time.");
        if ((start || stop) && _schedDays.Value == Days.None) return (null, _schedDays.Choice, "Choose at least one day.");
        var read = new ScheduleSettings
        {
            StartEnabled = start, StartTime = _schedStartTime.Value ?? _settings.Schedule.StartTime,
            StopEnabled = stop, StopTime = _schedStopTime.Value ?? _settings.Schedule.StopTime,
            Days = _schedDays.Once ? _settings.Schedule.Days : _schedDays.Value,
            WhenDone = _whenDoneChoices[Math.Max(0, _whenDone.SelectedIndex)],
            Wake = _wake.Checked,
        };
        // "Only once" means the next time that time comes: today if it is still ahead, otherwise tomorrow.
        if (_schedDays.Once && (start || stop)) read.OnceOn = DateOnly.FromDateTime(Schedule.NextTime(start ? read.StartTime : read.StopTime, _now()));
        return (read, null, null);
    }

    /// <summary>The line under the times: what will happen next, or what is wrong. Fields that don't apply are greyed.</summary>
    private void ShowSchedule()
    {
        _schedStartTime.Enabled = _schedStart.Checked;
        _schedStopTime.Enabled = _schedStop.Checked;
        _schedDays.Enabled = _schedStart.Checked || _schedStop.Checked;
        _whenDone.Enabled = _wake.Enabled = _schedStart.Checked;
        var (read, _, problem) = ReadSchedule();
        var now = _now();
        var text = problem
            ?? (read is null ? "" : Schedule.NextStart(read, now) is { } next
                ? $"Next start: {Schedule.Describe(next, now)}. It starts everything that is paused or failed, as Resume all does."
                  + (read.StopEnabled ? $" Everything still running is paused at {TimeBox.Show(read.StopTime)}." : "")
                  + (_startup.Checked ? " The app must be running at that time." : " The app must be running at that time, and it isn't set to start with Windows (General).")
                : Schedule.NextStop(read, now) is { } stop ? $"Next pause: {Schedule.Describe(stop, now)}. Everything running or queued is paused."
                : "Nothing is scheduled. Downloads added with Download later wait for a start.");
        if (_schedNote.Text != text) _schedNote.Text = text;
        _schedNote.ForeColor = problem is null ? Theme.Muted : Theme.DangerText;
        // A PC that is woken with nobody there sleeps again after two minutes unless something keeps it awake.
        var wake = _wakeLine + (_wake.Checked && !_keepAwake.Checked
            ? " With \"Keep the PC awake while downloads are running\" off (General), it goes back to sleep after two minutes." : "");
        if (_wakeNote.Text != wake) _wakeNote.Text = wake;
    }

    /// <summary>Ask Windows for its networks on a pool thread (an adapter may take seconds to answer), then show them.</summary>
    private async Task LoadNetworksAsync()
    {
        var keep = _chosenNetworks.ToArray();
        var views = await Task.Run(() => NetLinks.Describe(NetLinks.Read(keep), NetLinks.RouteTo(NetLinks.Anywhere)));
        if (IsDisposed) return;
        _networkViews = [.. views.Where(v => v.Use != LinkUse.OwnRoute)];
        var own = views.FirstOrDefault(v => v.Use == LinkUse.OwnRoute);
        _ownRoute.Text = own is null ? "Windows has no route to the internet right now, or sends downloads through a network it doesn't list."
            : own.Kind is LinkKind.Vpn or LinkKind.Virtual
                ? $"Windows sends downloads over {own.Adapter.Name}, a VPN. No other network is used while it is on: that would go around it."
            : $"Windows sends downloads over {own.Adapter.Name}. That stays as it is.";
        ShowNetworks();
    }

    private void ShowNetworks()
    {
        _fillingNetworks = true;
        _networkList.BeginUpdate();
        _networkList.Items.Clear();
        foreach (var view in _networkViews)
            _networkList.Items.Add($"{view.Adapter.Name}: {view.Reason}", _chosenNetworks.Contains(view.Adapter.Id));
        _networkList.EndUpdate();
        _fillingNetworks = false;
    }

    /// <summary>Warn when the download folder is on a drive that can't keep the Mark of the Web (FAT32, exFAT).</summary>
    private void ShowMarkDrive()
    {
        var folder = _folder.Text.Trim();
        // Asked as the folder is typed, so only for a complete local path: a half-typed share name could stall the window.
        var local = Path.IsPathFullyQualified(folder) && !folder.StartsWith(@"\\", StringComparison.Ordinal);
        var cannot = _mark.Checked && local && !MarkOfTheWeb.SupportedOn(folder);
        _markDrive.Text = cannot ? "The download folder is on a drive that can't keep this mark." : "";
        _markDrive.ForeColor = Theme.WarningText;
        _markDrive.Visible = cannot;
    }

    /// <summary>One line per browser saying what is known, and no more. The text carries the state; colour only repeats it.</summary>
    private void RenderBrowserStatus()
    {
        var lines = new List<(string Text, Color Color)>();
        var now = DateTime.UtcNow;
        var bundled = BrowserIntegration.BundledExtension()?.Version;
        foreach (var browser in BrowserIntegration.BrowserNames)
        {
            BrowserFacts facts;
            try { facts = BrowserIntegration.Facts(browser); }
            catch { facts = new BrowserFacts(false, null, null); }
            var state = BrowserIntegration.Describe(_browser.Checked, _settings.BrowserIntegration, facts, AppPaths.ExecutablePath, now);
            lines.Add(($"● {browser}: {BrowserIntegration.Text(state, facts.Seen)}", state switch
            {
                BrowserState.Off or BrowserState.PendingOn or BrowserState.NotFound => Theme.Muted,
                BrowserState.NotRegistered => Theme.DangerText,
                BrowserState.OtherCopy or BrowserState.Ready or BrowserState.ExtensionPaused => Theme.WarningText,
                BrowserState.Connected => Theme.SuccessText,
                _ => Theme.Text,
            }));
            // A second line when this browser's extension is older than the one the app ships, and why.
            if (BrowserIntegration.ExtensionNote(state, facts.Seen, bundled) is { } note) lines.Add(($"    {note}", Theme.WarningText));
        }
        // A browser that didn't say which it is (an older extension, or a Chromium browser without a brand).
        if (_browser.Checked && BrowserSeen.Read("Other") is { } other)
            lines.Add(($"● Another browser: {BrowserIntegration.Text(BrowserState.SeenEarlier, other)}", Theme.Text));
        if (_browser.Checked != _settings.BrowserIntegration) lines.Add(("Changes take effect when you press OK.", Theme.Muted));

        _browserStatus.SuspendLayout();
        while (_browserStatus.Controls.Count > lines.Count) _browserStatus.Controls[^1].Dispose();
        for (var i = 0; i < lines.Count; i++)
        {
            if (i == _browserStatus.Controls.Count)
                _browserStatus.Controls.Add(new Label
                {
                    AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 3, 18, 3),
                    MaximumSize = new Size(UiKit.Em(470), 0), // the notes under a browser are long: they wrap like the page's other notes
                });
            var label = _browserStatus.Controls[i];
            if (label.Text != lines[i].Text) label.Text = lines[i].Text;
            label.AccessibleName = lines[i].Text.TrimStart('●', ' '); // the dot is decoration
            label.ForeColor = lines[i].Color;
        }
        _browserStatus.ResumeLayout();
    }

    private void AddSection(FlowLayoutPanel nav, string title, char glyph, Control page)
    {
        var button = new NavButton
        {
            Text = title,
            Appearance = Appearance.Button,
            FlatStyle = FlatStyle.Flat,
            TextAlign = ContentAlignment.MiddleLeft,
            ImageAlign = ContentAlignment.MiddleLeft,
            TextImageRelation = TextImageRelation.ImageBeforeText,
            Image = Glyphs.Render(glyph, LogicalToDeviceUnits(16)),
            Size = new Size(this.Em(154), this.Em(34)),
            Margin = new Padding(0, 0, 0, 2),
            Padding = new Padding(8, 0, 0, 0),
            ForeColor = Theme.Text,
            BackColor = Theme.Sidebar,
            AccessibleRole = AccessibleRole.PageTab, // read as "General, tab, selected, 1 of 5"
        };
        page.AccessibleName = title;
        page.AccessibleRole = AccessibleRole.PropertyPage;
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.CheckedBackColor = Theme.Selected;
        button.FlatAppearance.MouseOverBackColor = Theme.NavHover;
        button.FlatAppearance.MouseDownBackColor = Theme.Selected;
        // The selected section looks like the main window's sidebar: accent marker and accent icon.
        button.Paint += (_, e) =>
        {
            if (button.Checked)
            {
                using var marker = new SolidBrush(Theme.OnSelection(Theme.Accent));
                var height = button.Height / 2;
                e.Graphics.FillRectangle(marker, 0, (button.Height - height) / 2, LogicalToDeviceUnits(3), height);
            }
            // Keyboard focus: an accent frame, as on the main window's sidebar (the flat button's own dotted one is faint there).
            if (button.Focused && button.FocusCuesVisible)
            {
                using var outline = new Pen(button.Checked ? Theme.OnSelection(Theme.Accent) : Theme.Accent);
                e.Graphics.DrawRectangle(outline, 0, 0, button.Width - 1, button.Height - 1);
            }
        };
        button.GotFocus += (_, _) => button.Invalidate();
        button.LostFocus += (_, _) => button.Invalidate();
        var index = _sections.Count;
        button.CheckedChanged += (_, _) =>
        {
            // The selected section's text and icon follow the selection (its own colours in a contrast theme).
            button.Image = Glyphs.Render(glyph, LogicalToDeviceUnits(16), button.Checked ? Theme.OnSelection(Theme.Accent) : null);
            button.ForeColor = button.Checked ? Theme.OnSelection(Theme.Text) : Theme.Text;
            if (button.Checked) Select(index);
        };
        page.Visible = false;
        _pages.Controls.Add(page);
        nav.Controls.Add(button);
        _sections.Add((button, page));
    }

    private void Select(int index)
    {
        for (var i = 0; i < _sections.Count; i++)
        {
            var (navButton, page) = _sections[i];
            page.Visible = i == index;
            if (i == index && !navButton.Checked) navButton.Checked = true;
        }
    }

    private static CheckBox Check(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(0, 4, 0, 4) };

    private static NumericUpDown Number(int min, int max) => new() { Minimum = min, Maximum = max, Width = UiKit.Em(90) };

    private static Label Note(string text) => new()
    {
        Text = text,
        UseMnemonic = false, // notes can carry an error or a path
        AutoSize = true,
        MaximumSize = new Size(UiKit.Em(470), 0),
        ForeColor = Theme.Muted,
        Margin = new Padding(0, 10, 0, 6),
    };

    /// <summary>A copy started with DSM_DATA_DIR leaves the registry alone; say so where it matters.</summary>
    private static Control[] IsolatedNote() => AppPaths.Isolated
        ? [Note("This copy uses a test data folder, so it doesn't change the browser registration or start with Windows.")]
        : [];

    private static FlowLayoutPanel Row(string caption, Control field)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 2), AccessibleName = "" };
        var label = UiKit.Caption(caption);
        label.MinimumSize = new Size(UiKit.Em(260), 0);
        row.Controls.AddRange([label, field]);
        return row;
    }

    private static FlowLayoutPanel Page(params Control[] controls)
    {
        var page = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            BackColor = Theme.Window,
        };
        page.Controls.AddRange(controls);
        return page;
    }

    /// <summary>"Version 1.2.0 is available." or "Up to date. Last checked 19-11-2026 10:42."</summary>
    private static string UpdateStatus(Shell shell)
    {
        if (shell.LastCheck is { State: UpdateState.Available, Manifest: { } manifest })
            return $"Version {manifest.Version} is available. Use Install update in the bar at the top of the window.";
        if (shell.LastCheck is { State: UpdateState.Failed } failed)
            return $"The last check didn't work: {failed.Error}";
        return shell.Settings.LastUpdateCheck is { } when
            ? $"Up to date. Last checked {when:g}."
            : "Not checked yet.";
    }

    private static string UpdateSource()
    {
        var version = $"You have version {UpdateService.CurrentVersion.ToString(3)}.";
        if (UpdateService.Repository is not { } repository)
            return version + " This copy was built locally, so it has no update source.";
        var portable = UpdateService.InstalledFolder() is null
            ? " This copy isn't installed, so updates are offered as a download instead of installed."
            : "";
        return $"{version} Updates come from the GitHub releases of {repository} and are installed only if they carry the project's signature.{portable}";
    }

    /// <summary>Ctrl+Tab and Ctrl+Page Down go to the next section, with Shift or Page Up to the one before, as in a tabbed dialog.</summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        var step = keyData is (Keys.Control | Keys.Tab) or (Keys.Control | Keys.PageDown) ? 1
            : keyData is (Keys.Control | Keys.Shift | Keys.Tab) or (Keys.Control | Keys.PageUp) ? -1 : 0;
        if (step == 0 || _sections.Count == 0) return base.ProcessCmdKey(ref msg, keyData);
        var current = Math.Max(0, _sections.FindIndex(s => s.Nav.Checked));
        var next = (current + step + _sections.Count) % _sections.Count;
        var inNav = _sections[current].Nav.ContainsFocus;
        _sections[next].Nav.Checked = true;
        if (inNav) _sections[next].Nav.Focus();
        else _sections[next].Page.SelectNextControl(null, forward: true, tabStopOnly: true, nested: true, wrap: false);
        return true;
    }

    /// <summary>A section of the navigation pane, which tells its Paint handler when to draw keyboard focus.</summary>
    private sealed class NavButton : RadioButton
    {
        public bool FocusCuesVisible => ShowFocusCues;
    }

    private void Browse()
    {
        using var dialog = new FolderBrowserDialog { SelectedPath = _folder.Text, UseDescriptionForTitle = true, Description = "Download folder" };
        if (dialog.ShowDialog(this) == DialogResult.OK) _folder.Text = dialog.SelectedPath;
    }

    private static void OpenExtensionFolder()
    {
        if (BrowserIntegration.ExtensionFolder() is { } folder) Shell.Open(folder);
        else MessageBox.Show("The extension folder was not found next to the app.", "Download Speed Manager");
    }

    private void Save()
    {
        var (schedule, field, problem) = ReadSchedule();
        if (schedule is null)
        {
            // Not saved with a time that can't be read: go to the field and say what it needs.
            _sections[_schedulerSection].Nav.Checked = true;
            ShowSchedule();
            if (field is not null)
            {
                field.AccessibleDescription = problem;
                field.Focus();
            }
            if (problem is not null) Announcer.Say(problem, important: true);
            return;
        }
        // Field by field: what the scheduler noted (LastStart, LastStop, RunOpen) and LateStartMinutes are not Options' to write.
        var kept = _settings.Schedule;
        (kept.StartEnabled, kept.StartTime, kept.StopEnabled, kept.StopTime) = (schedule.StartEnabled, schedule.StartTime, schedule.StopEnabled, schedule.StopTime);
        (kept.Days, kept.OnceOn, kept.WhenDone, kept.Wake) = (schedule.Days, schedule.OnceOn, schedule.WhenDone, schedule.Wake);
        kept.Limits = [.. _rules];
        _settings.LaunchOnStartup = _startup.Checked;
        _settings.MonitorClipboard = _clipboard.Checked;
        _settings.ShowProgressWindow = _progress.Checked;
        _settings.ShowCompletionDialog = _completed.Checked;
        _settings.CloseToTray = _tray.Checked;
        _settings.KeepAwake = _keepAwake.Checked;
        _settings.Theme = (string?)_theme.SelectedItem ?? "Dark";
        _settings.DefaultConnections = (int)_connections.Value;
        _settings.MaxConcurrent = (int)_concurrent.Value;
        _settings.GlobalSpeedLimit = (long)_limit.Value * 1024;
        _settings.PreferIPv4 = _ipv4.Checked;
        _settings.UseOtherNetworks = _networks.Checked;
        _settings.OtherNetworks = [.. _chosenNetworks.Order(StringComparer.OrdinalIgnoreCase)];
        _settings.UseMeteredNetworks = _metered.Checked;
        if (_folder.Text.Trim().Length > 0) _settings.DownloadFolder = _folder.Text.Trim();
        _settings.SortByCategory = _byCategory.Checked;
        _settings.MarkDownloads = _mark.Checked;
        _settings.FindChecksums = _findChecksums.Checked;
        _settings.BrowserIntegration = _browser.Checked;
        _settings.CheckForUpdates = _checkUpdates.Checked;
        _settings.AutoInstallUpdates = _autoInstall.Checked;
        _settings.UpdateCheckHours = Intervals[Math.Max(0, _interval.SelectedIndex)].Hours;
        DialogResult = DialogResult.OK;
        Close();
    }
}
