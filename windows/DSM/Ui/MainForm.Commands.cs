using Dsm.Engine;

namespace Dsm.Ui;

internal sealed partial class MainForm
{
    private static readonly (string Label, long Bytes)[] SpeedPresets =
    [
        ("Unlimited", 0), ("256 KB/s", 256 * 1024), ("512 KB/s", 512 * 1024),
        ("1 MB/s", 1024 * 1024), ("2 MB/s", 2 * 1024 * 1024), ("5 MB/s", 5 * 1024 * 1024),
    ];

    private void BuildMenu()
    {
        _menu.Renderer = Theme.Renderer;
        _menu.Padding = new Padding(6, 2, 0, 2);

        var file = new ToolStripMenuItem("&File");
        file.DropDownItems.AddRange(
        [
            Item("&Add URL…", Glyphs.Add, (_, _) => _shell.ShowAddDialog(), Keys.Control | Keys.N),
            Item("Add from &clipboard", Glyphs.Link, (_, _) => AddFromClipboard(), Keys.Control | Keys.Shift | Keys.V),
            new ToolStripSeparator(),
            Item("E&xit", null, (_, _) => _shell.Exit()),
        ]);

        var downloads = new ToolStripMenuItem("&Downloads");
        downloads.DropDownItems.AddRange(
        [
            // The keys of the list are shown here, which is how they are found. They stay display strings, handled in the
            // list's KeyDown: a real shortcut for Space or Ctrl+C would also fire while typing in the search box.
            NeedsSelection(Item("&Resume", Glyphs.Play, (_, _) => ResumeSelected(), keyText: "Space", tint: Theme.Success)),
            NeedsSelection(Item("&Pause", Glyphs.Pause, (_, _) => PauseSelected(), keyText: "Space", tint: Theme.Warning)),
            Item("Resume a&ll", Glyphs.Play, (_, _) => _shell.Queue.ResumeAll(), tint: Theme.Success),
            Item("Pause al&l", Glyphs.Stop, async (_, _) => await _shell.Queue.PauseAllAsync(), tint: Theme.Warning),
            new ToolStripSeparator(),
            NeedsSelection(Item("&Delete…", Glyphs.Delete, (_, _) => DeleteSelected(), keyText: "Del", tint: Theme.Danger)),
            Item("Clear &finished", Glyphs.Clean, (_, _) => RemoveCompleted()),
            new ToolStripSeparator(),
            NeedsSelection(Item("&Open", Glyphs.OpenFile, (_, _) => OpenSelected(), keyText: "Enter")),
            NeedsSelection(Item("Open f&older", Glyphs.Folder, (_, _) => OpenFolder())),
            NeedsSelection(Item("&Copy link", Glyphs.Copy, (_, _) => CopyLink(), keyText: "Ctrl+C")),
            NeedsUnfinished(Item("&Start at…", Glyphs.Clock, (_, _) => StartSelectedAt())),
            NeedsUnfinished(Item("Refresh &address…", Glyphs.Link, (_, _) => RefreshSelected())),
            NeedsUnfinished(Item("Restart from the &beginning…", Glyphs.Download, (_, _) => RestartSelected())),
            NeedsUnfinished(OneNetworkItem("Use one &network only")),
            NeedsSelection(Item("Chec&ksum…", Glyphs.Check, (_, _) => ShowSelectedChecksum())),
            new ToolStripSeparator(),
            NeedsSelection(Item("Sho&w progress", Glyphs.Speed, (_, _) => ShowSelectedProgress())),
            NeedsSelection(Item("Proper&ties", Glyphs.Info, (_, _) => ShowSelectedProperties(), keyText: "Alt+Enter")),
        ]);

        var speed = new ToolStripMenuItem("&Speed limit", Glyphs.Render(Glyphs.Speed, 16));
        speed.DropDownOpening += (_, _) => FillSpeedMenu(speed.DropDownItems, _shell);
        FillSpeedMenu(speed.DropDownItems, _shell);
        var whenDone = new ToolStripMenuItem("&When downloads finish", Glyphs.Render(Glyphs.Clock, 16));
        whenDone.DropDownOpening += (_, _) => FillWhenDoneMenu(whenDone.DropDownItems, _shell);
        FillWhenDoneMenu(whenDone.DropDownItems, _shell);
        var tools = new ToolStripMenuItem("&Tools");
        tools.DropDownItems.AddRange(
        [
            Item("&Options…", Glyphs.Settings, (_, _) => _shell.ShowOptions()),
            speed,
            Item("S&cheduler…", Glyphs.Clock, (_, _) => _shell.ShowOptions(OptionsTab.Scheduler)),
            whenDone,
            Item("&Browser integration…", Glyphs.Link, (_, _) => _shell.ShowOptions(OptionsTab.Browser)),
        ]);

        var help = new ToolStripMenuItem("&Help");
        help.DropDownItems.Add(Item("Check for &updates…", Glyphs.Download, async (_, _) => await _shell.CheckForUpdatesNowAsync()));
        help.DropDownItems.Add(Item("&About Download Speed Manager", Glyphs.Info, (_, _) => ShowAbout()));

        _menu.Items.AddRange([file, downloads, tools, help]);
    }

    private void BuildToolbar()
    {
        var size = LogicalToDeviceUnits(24);
        _toolbar.Renderer = Theme.Renderer;
        _toolbar.GripStyle = ToolStripGripStyle.Hidden;
        _toolbar.ImageScalingSize = new Size(size, size);
        _toolbar.Padding = new Padding(8, 4, 8, 4);

        ToolStripButton Button(string text, char glyph, EventHandler onClick, Color? tint = null) =>
            new(text, Glyphs.Render(glyph, size, tint), onClick)
            {
                TextImageRelation = TextImageRelation.ImageAboveText,
                Padding = new Padding(6, 2, 6, 2),
            };

        var speed = new ToolStripDropDownButton("Speed limit", Glyphs.Render(Glyphs.Speed, size))
        {
            TextImageRelation = TextImageRelation.ImageAboveText,
            Padding = new Padding(6, 2, 6, 2),
        };
        speed.DropDownOpening += (_, _) => FillSpeedMenu(speed.DropDownItems, _shell);
        FillSpeedMenu(speed.DropDownItems, _shell);

        _toolbar.Items.AddRange(
        [
            Button("Add URL", Glyphs.Add, (_, _) => _shell.ShowAddDialog(), Theme.Accent),
            NeedsSelection(Button("Resume", Glyphs.Play, (_, _) => ResumeSelected(), Theme.Success)),
            NeedsSelection(Button("Pause", Glyphs.Pause, (_, _) => PauseSelected(), Theme.Warning)),
            Button("Pause all", Glyphs.Stop, async (_, _) => await _shell.Queue.PauseAllAsync(), Theme.Warning),
            NeedsSelection(Button("Delete", Glyphs.Delete, (_, _) => DeleteSelected(), Theme.Danger)),
            Button("Clear finished", Glyphs.Clean, (_, _) => RemoveCompleted()),
            new ToolStripSeparator(),
            speed,
            Button("Options", Glyphs.Settings, (_, _) => _shell.ShowOptions()),
        ]);

        _search.TextChanged += (_, _) =>
        {
            MarkDirty();
            _searchSettled.Stop();
            _searchSettled.Start();
        };
        // Once the typing stops, say how many downloads match: the list changes without the focus moving.
        _searchSettled.Tick += (_, _) =>
        {
            _searchSettled.Stop();
            if (_search.Text.Trim().Length == 0) return;
            var count = _list.Items.Count;
            Announcer.Say(count == 0 ? "No downloads match" : count == 1 ? "1 download matches" : $"{count} downloads match");
        };
        _search.ResultsRequested += (_, _) =>
        {
            _list.Focus();
            if (_list.SelectedItems.Count > 0 || _list.Items.Count == 0) return;
            _list.Items[0].Selected = true;
            _list.Items[0].Focused = true;
        };
        var host = new ToolStripControlHost(_search)
        {
            Alignment = ToolStripItemAlignment.Right,
            AutoSize = false,
            Size = new Size(this.Em(250), this.Em(30)),
            Margin = new Padding(0, 0, LogicalToDeviceUnits(2), 0),
        };
        _toolbar.Items.Add(host);
        // The search box narrows before the toolbar runs out of room, so nothing moves into an overflow menu.
        _toolbar.Resize += (_, _) =>
        {
            var buttons = _toolbar.Items.Cast<ToolStripItem>().Where(i => i != host).Sum(i => i.Width + i.Margin.Horizontal);
            var free = _toolbar.DisplayRectangle.Width - buttons - host.Margin.Horizontal - LogicalToDeviceUnits(16);
            var width = Math.Clamp(free, this.Em(120), this.Em(250));
            if (host.Width == width) return;
            host.Width = width;
            _toolbar.PerformLayout(); // an item already in the overflow menu would only re-lay out that menu
        };
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.F))
        {
            _search.FocusText();
            return true;
        }
        if (keyData is Keys.F6 or (Keys.F6 | Keys.Shift))
        {
            NextPane(forward: keyData == Keys.F6);
            return true;
        }
        if (keyData == (Keys.Alt | Keys.Enter) && _list.Focused)
        {
            ShowSelectedProperties(); // as in Explorer
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>F6 and Shift+F6 move between the parts of the window: search, update bar (when shown), categories, downloads.</summary>
    internal void NextPane(bool forward)
    {
        var panes = new List<(Func<bool> Has, Action Go)>
        {
            (() => _search.ContainsFocus, _search.FocusText),
            (() => _updateBar.ContainsFocus, _updateBar.FocusFirst),
            (() => _tree.Focused, () => _tree.Focus()),
            (() => _list.Focused, () => _list.Focus()),
        };
        if (!_updateBar.Visible) panes.RemoveAt(1);
        var at = panes.FindIndex(p => p.Has());
        var next = at < 0 ? (forward ? 0 : panes.Count - 1) : (at + (forward ? 1 : panes.Count - 1)) % panes.Count;
        panes[next].Go();
    }

    private void BuildRowMenu()
    {
        _rowMenu.Renderer = Theme.Renderer;
        _rowMenu.Items.AddRange(
        [
            Item("Open", Glyphs.OpenFile, (_, _) => OpenSelected()),
            Item("Open folder", Glyphs.Folder, (_, _) => OpenFolder()),
            new ToolStripSeparator(),
            Item("Resume", Glyphs.Play, (_, _) => ResumeSelected(), tint: Theme.Success),
            Item("Pause", Glyphs.Pause, (_, _) => PauseSelected(), tint: Theme.Warning),
            new ToolStripSeparator(),
            Item("Copy link", Glyphs.Copy, (_, _) => CopyLink()),
            Item("Delete…", Glyphs.Delete, (_, _) => DeleteSelected(), tint: Theme.Danger),
            new ToolStripSeparator(),
            NeedsUnfinished(Item("Start at…", Glyphs.Clock, (_, _) => StartSelectedAt())),
            NeedsUnfinished(Item("Refresh address…", Glyphs.Link, (_, _) => RefreshSelected())),
            NeedsUnfinished(Item("Restart from the beginning…", Glyphs.Download, (_, _) => RestartSelected())),
            NeedsUnfinished(OneNetworkItem("Use one network only")),
            Item("Checksum…", Glyphs.Check, (_, _) => ShowSelectedChecksum()),
            Item("Show progress", Glyphs.Speed, (_, _) => ShowSelectedProgress()),
            Item("Properties", Glyphs.Info, (_, _) => ShowSelectedProperties()),
        ]);
        _rowMenu.Opening += (_, e) => e.Cancel = _list.SelectedItems.Count == 0;
        _list.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Delete) DeleteSelected();
            else if (e.KeyCode == Keys.Enter && e.Alt) ShowSelectedProperties();
            else if (e.KeyCode == Keys.Enter) OpenSelected();
            // Space on a selected row pauses or resumes. Windows keeps its own meaning elsewhere: Ctrl+Space toggles the
            // selection, and Space on a row that isn't selected selects it.
            else if (e.KeyCode == Keys.Space && e.Modifiers == Keys.None && _list.FocusedItem is { Selected: true }) ToggleSelected();
            else if (e.Control && e.KeyCode == Keys.C) CopyLink();
            else if (e.Control && e.KeyCode == Keys.A)
            {
                foreach (ListViewItem row in _list.Items) row.Selected = true;
            }
            else return;
            e.Handled = e.SuppressKeyPress = true; // no beep, and no type-ahead search for the space
        };
        _list.AllowDrop = true;
        _list.DragEnter += (_, e) => OnDragEnter(e);
        _list.DragDrop += (_, e) => OnDragDrop(e);
    }

    private static ToolStripMenuItem Item(string text, char? glyph, EventHandler onClick, Keys keys = Keys.None,
        string? keyText = null, Color? tint = null)
    {
        var item = new ToolStripMenuItem(text, glyph is char g ? Glyphs.Render(g, 16, tint) : null, onClick) { ShortcutKeys = keys };
        if (keyText is not null) item.ShortcutKeyDisplayString = keyText;
        return item;
    }

    /// <summary>Use one network only: a ticked item for the selected downloads that aren't complete.</summary>
    private ToolStripMenuItem OneNetworkItem(string text)
    {
        var item = new ToolStripMenuItem(text, null, (_, _) => ToggleOneNetwork());
        _oneNetwork.Add(item);
        return item;
    }

    private void ToggleOneNetwork()
    {
        var items = Selected().Where(d => d.Status != DownloadStatus.Completed).ToList();
        if (items.Count == 0) return;
        var only = !items.All(d => d.OneNetwork);
        foreach (var d in items) _shell.Queue.SetOneNetwork(d, only);
        UpdateCommands();
        var who = items.Count == 1 ? items[0].DisplayName : $"{items.Count} downloads";
        Announcer.Say(only ? $"{who}: one network only" : $"{who}: other networks may be used again");
    }

    private ToolStripItem NeedsSelection(ToolStripItem item)
    {
        _needsSelection.Add(item);
        return item;
    }

    private ToolStripItem NeedsUnfinished(ToolStripItem item)
    {
        _needsUnfinished.Add(item);
        return item;
    }

    internal static void FillSpeedMenu(ToolStripItemCollection items, Shell shell)
    {
        items.Clear();
        // During a scheduled limit's hours that limit is the one in force: it is shown, ticked, above the choices. Choosing
        // one of them replaces it until the schedule changes next.
        var scheduled = shell.Queue.LimitIsScheduled;
        if (scheduled)
        {
            items.Add(new ToolStripMenuItem(Format.ScheduledLimit(shell.Queue)) { Checked = true, Enabled = false });
            items.Add(new ToolStripSeparator());
        }
        foreach (var (label, bytes) in SpeedPresets)
        {
            items.Add(new ToolStripMenuItem(label, null, (_, _) => shell.SetGlobalSpeedLimit(bytes))
            {
                Checked = !scheduled && shell.Settings.GlobalSpeedLimit == bytes,
            });
        }
        items.Add(new ToolStripSeparator());
        items.Add(new ToolStripMenuItem("Custom…", null, (_, _) => shell.ShowOptions(OptionsTab.Connection)));
    }

    /// <summary>"When downloads finish": for this once. The schedule's own choice is in Options.</summary>
    internal static void FillWhenDoneMenu(ToolStripItemCollection items, Shell shell)
    {
        items.Clear();
        var (sleep, hibernate) = Dsm.Platform.PowerActions.Can();
        foreach (var action in Enum.GetValues<WhenDone>())
        {
            if ((action == WhenDone.Sleep && !sleep) || (action == WhenDone.Hibernate && !hibernate)) continue;
            items.Add(new ToolStripMenuItem(OptionsForm.WhenDoneText(action), null, (_, _) =>
            {
                shell.Scheduler.Armed = action;
                Announcer.Say(action == WhenDone.Nothing ? "Nothing happens when downloads finish" : $"When downloads finish: {OptionsForm.WhenDoneText(action)}");
            })
            {
                Checked = shell.Scheduler.Armed == action,
            });
        }
    }

    private void StartSelectedAt() => _shell.ShowStartAt([.. Selected().Where(d => d.Status != DownloadStatus.Completed)]);

    private List<DownloadItem> Selected() =>
        [.. _list.SelectedItems.Cast<ListViewItem>().Select(row => (DownloadItem)row.Tag!)];

    private void UpdateCommands()
    {
        var any = _list.SelectedItems.Count > 0;
        foreach (var item in _needsSelection)
        {
            if (item.Enabled != any) item.Enabled = any;
        }
        var unfinished = Selected().Any(d => d.Status != DownloadStatus.Completed);
        foreach (var item in _needsUnfinished)
        {
            if (item.Enabled != unfinished) item.Enabled = unfinished;
        }
        var one = unfinished && Selected().Where(d => d.Status != DownloadStatus.Completed).All(d => d.OneNetwork);
        foreach (var item in _oneNetwork)
        {
            if (item.Checked != one) item.Checked = one;
        }
    }

    private void ResumeSelected()
    {
        var items = Selected().Where(d => d.Status != DownloadStatus.Completed && !d.IsRunning).ToList();
        foreach (var d in items) _shell.Queue.Resume(d);
        if (items.Count > 0) Announcer.Say(items.Count == 1 ? $"Resumed {items[0].DisplayName}" : $"Resumed {items.Count} downloads");
    }

    /// <summary>"Paused holiday.mp4", "Deleted 3 downloads": what a command did, for the screen reader.</summary>
    private static string Did(string verb, IReadOnlyList<DownloadItem> items) =>
        items.Count == 1 ? $"{verb} {items[0].DisplayName}" : $"{verb} {items.Count} downloads";

    private async void PauseSelected()
    {
        // Pausing a download that isn't running does nothing, so only the running ones are asked.
        var items = Selected().Where(d => d.IsRunning || d.Status == DownloadStatus.Queued).ToList();
        await Task.WhenAll(items.Select(d => d.PauseAsync()));
        if (items.Count > 0) Announcer.Say(Did("Paused", items));
    }

    /// <summary>Space: pause what is running in the selection; if nothing is, resume what can be resumed.</summary>
    private void ToggleSelected()
    {
        if (Selected().Any(d => d.IsRunning || d.Status == DownloadStatus.Queued)) PauseSelected();
        else ResumeSelected();
    }

    private async void DeleteSelected()
    {
        var items = Selected();
        if (items.Count == 0) return;
        var delete = new TaskDialogButton("Delete");
        var alsoFiles = new TaskDialogVerificationCheckBox("Also delete downloaded files from disk");
        var page = new TaskDialogPage
        {
            Caption = "Download Speed Manager",
            Heading = items.Count == 1 ? $"Delete \"{items[0].DisplayName}\"?" : $"Delete {items.Count} downloads?",
            Text = "Unfinished downloads are stopped and their partial files removed.",
            Icon = TaskDialogIcon.Warning,
            Buttons = { delete, TaskDialogButton.Cancel },
            Verification = alsoFiles,
        };
        if (TaskDialog.ShowDialog(this, page) != delete) return;
        var at = _list.FocusedItem?.Index ?? 0;
        foreach (var d in items)
        {
            _shell.CloseWindows(d);
            await _shell.Queue.RemoveAsync(d, alsoFiles.Checked);
        }
        KeepFocusAt(at);
        Announcer.Say(Did("Deleted", items));
    }

    /// <summary>After rows went away: the row that took the place of the focused one gets the focus, so the list doesn't lose it.</summary>
    private void KeepFocusAt(int index)
    {
        _listDirty = true;
        RefreshView();
        if (_list.Items.Count == 0) return;
        var row = _list.Items[Math.Min(index, _list.Items.Count - 1)];
        row.Focused = row.Selected = true;
        row.EnsureVisible();
    }

    private void RemoveCompleted()
    {
        var finished = _shell.Queue.Items.Where(d => d.Status == DownloadStatus.Completed).ToList();
        foreach (var d in finished) _ = _shell.Queue.RemoveAsync(d, deleteFile: false);
        if (finished.Count > 0) Announcer.Say(finished.Count == 1 ? "Cleared 1 finished download" : $"Cleared {finished.Count} finished downloads");
    }

    private void OpenSelected()
    {
        var d = Selected().FirstOrDefault();
        if (d is null) return;
        if (d.Status == DownloadStatus.Completed && File.Exists(d.TargetPath)) _shell.OpenFile(d, this);
        else _shell.ShowProgress(d);
    }

    private void OpenOrShowSelected() => OpenSelected();

    private void OpenFolder()
    {
        if (Selected().FirstOrDefault() is { } d) Shell.Reveal(d);
    }

    private void CopyLink()
    {
        if (Selected().FirstOrDefault() is not { } d) return;
        _shell.CopyToClipboard(d.Url);
        Announcer.Say("Link copied");
    }

    private void ShowSelectedProgress()
    {
        foreach (var d in Selected().Take(5)) _shell.ShowProgress(d);
    }

    private void RefreshSelected()
    {
        if (Selected().FirstOrDefault(d => d.Status != DownloadStatus.Completed) is { } d) _shell.ShowRefresh(d);
    }

    /// <summary>Download the selection again from the beginning, after asking: what is on disk is discarded.</summary>
    private async void RestartSelected()
    {
        var items = Selected().Where(d => d.Status != DownloadStatus.Completed).ToList();
        if (items.Count == 0) return;
        var onDisk = items.Sum(d => d.Received);
        var restart = new TaskDialogButton("Restart");
        var page = new TaskDialogPage
        {
            Caption = "Download Speed Manager",
            Heading = items.Count == 1 ? $"Download \"{items[0].DisplayName}\" again from the beginning?" : $"Download {items.Count} files again from the beginning?",
            Text = onDisk > 0 ? $"The {Format.Bytes(onDisk)} already downloaded will be discarded." : "Nothing has been downloaded yet.",
            Icon = TaskDialogIcon.Warning,
            Buttons = { restart, TaskDialogButton.Cancel },
            DefaultButton = TaskDialogButton.Cancel,
        };
        if (TaskDialog.ShowDialog(this, page) != restart) return;
        foreach (var d in items) await _shell.Queue.RestartAsync(d);
        Announcer.Say(Did("Restarted", items));
    }

    private void ShowSelectedChecksum()
    {
        if (Selected().FirstOrDefault() is { } d) _shell.ShowChecksum(d);
    }

    private void ShowSelectedProperties()
    {
        foreach (var d in Selected().Take(5)) _shell.ShowProperties(d);
    }

    private void AddFromClipboard()
    {
        var text = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : "";
        _shell.ShowAddDialog(Shell.AsHttpUrl(text));
    }

    private void ShowAbout()
    {
        TaskDialog.ShowDialog(this, new TaskDialogPage
        {
            Caption = "About",
            Heading = $"Download Speed Manager {Updates.UpdateService.CurrentVersion.ToString(3)}",
            Text = "Multi-connection downloads with speed-aware segmentation, resume and browser capture.\n\n" +
                   (Updates.UpdateService.Repository is { } repo ? $"Updates from github.com/{repo}\n" : "Built locally (no update source)\n") +
                   "MIT License.",
            Icon = TaskDialogIcon.Information,
        });
    }

    protected override void OnDragEnter(DragEventArgs e)
    {
        e.Effect = DroppedUrl(e.Data) is null ? DragDropEffects.None : DragDropEffects.Copy;
        base.OnDragEnter(e);
    }

    protected override void OnDragDrop(DragEventArgs e)
    {
        if (DroppedUrl(e.Data) is { } url) _shell.ShowAddDialog(url);
        base.OnDragDrop(e);
    }

    private static string? DroppedUrl(IDataObject? data) =>
        Shell.AsHttpUrl((data?.GetData(DataFormats.UnicodeText) ?? data?.GetData(DataFormats.Text)) as string);

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && !_shell.IsExiting)
        {
            e.Cancel = true;
            if (_shell.Settings.CloseToTray)
            {
                Hide();
                _shell.NotifyHidden();
            }
            else
            {
                _shell.Exit();
            }
            return;
        }
        base.OnFormClosing(e);
    }
}
