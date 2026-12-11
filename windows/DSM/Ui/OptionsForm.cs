using Dsm.Integration;
using Dsm.Platform;
using Dsm.Updates;

namespace Dsm.Ui;

internal enum OptionsTab { General, Connection, Folders, Browser, Updates }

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
    private readonly TextBox _folder = new();
    private readonly CheckBox _byCategory = Check("Save files into &category folders (Video, Audio, Documents, …)");
    private readonly CheckBox _mark = Check("&Mark downloaded files as coming from the internet (recommended)");
    private readonly Label _markDrive = Note("");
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
        UiKit.Dialog(this, "Options");
        Icon = shell.AppIcon;
        AutoSize = false; // the page area fills the window, so it can't size itself
        // Grows with Windows' Text size, but never past the screen: the page then scrolls.
        var room = (Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen)?.WorkingArea.Size ?? new Size(int.MaxValue, int.MaxValue);
        ClientSize = new Size(Math.Min(this.Em(700), room.Width - LogicalToDeviceUnits(40)), Math.Min(this.Em(400), room.Height - LogicalToDeviceUnits(80)));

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
        AddSection(nav, "Connection", Glyphs.Speed, Page(
            Row("&Connections per download", _connections),
            Row("&Downloads at the same time", _concurrent),
            Row("Overall speed &limit (KB/s, 0 = no limit)", _limit),
            _ipv4,
            Note("More connections help on slow or distant servers. Some servers refuse extra connections; the app then uses fewer automatically.")));
        AddSection(nav, "Save to", Glyphs.Folder, Page(UiKit.Caption("Download &folder"), folderRow, _byCategory, _mark,
            Note("Windows then checks downloaded programs with SmartScreen and opens downloaded Office documents in Protected View, " +
                 "as it does for files saved by a browser. Drives formatted as FAT32 or exFAT can't keep this mark."),
            _markDrive));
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
        _folder.Text = _settings.DownloadFolder;
        _byCategory.Checked = _settings.SortByCategory;
        _mark.Checked = _settings.MarkDownloads;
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
        if (_folder.Text.Trim().Length > 0) _settings.DownloadFolder = _folder.Text.Trim();
        _settings.SortByCategory = _byCategory.Checked;
        _settings.MarkDownloads = _mark.Checked;
        _settings.BrowserIntegration = _browser.Checked;
        _settings.CheckForUpdates = _checkUpdates.Checked;
        _settings.AutoInstallUpdates = _autoInstall.Checked;
        _settings.UpdateCheckHours = Intervals[Math.Max(0, _interval.SelectedIndex)].Hours;
        DialogResult = DialogResult.OK;
        Close();
    }
}
