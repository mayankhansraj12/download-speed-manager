using Dsm.Engine;
using Dsm.Platform;

namespace Dsm.Ui;

/// <summary>Per-download window: live numbers, segment map and connection details.</summary>
internal sealed class ProgressForm : Form
{
    private readonly Shell _shell;
    private readonly DownloadItem _item;
    private readonly Label _status = Value();
    private readonly Label _size = Value();
    private readonly Label _downloaded = Value();
    private readonly Label _speed = Value();
    private readonly Label _eta = Value();
    private readonly Label _resume = Value();
    private readonly Label _networks = Value();
    private readonly Label _networksCaption = UiKit.Caption("Networks", muted: true);
    private bool _networksShown = true; // the window's own flag: Visible reads false for every control before it is shown
    private readonly bool _networkColumn;  // the connection list has a Network column
    private readonly Meter _bar = new() { Dock = DockStyle.Fill };
    private readonly SegmentBar _map = new() { Dock = DockStyle.Fill };
    private readonly SmoothListView _connections = new();
    private readonly Panel _connectionsFrame = new() { Dock = DockStyle.Fill, Visible = false, Padding = new Padding(1) };
    private readonly CheckBox _limitOn = new() { Text = "&Limit this download to", AutoSize = true, Margin = new Padding(0, 3, 3, 3) };
    private readonly NumericUpDown _limit = new() { Minimum = 16, Maximum = 1_000_000, Increment = 64, Width = UiKit.Em(90) };
    private readonly CheckBox _closeWhenDone = new() { Text = "Close this &window when the download finishes", AutoSize = true, Checked = true, Margin = new Padding(0, 3, 3, 3) };
    private readonly Button _pause;
    private readonly Button _stop;
    private readonly Button _openFolder;
    private readonly Button _close;
    private readonly Button _details;
    private readonly Button _refresh; // shown when the link stopped working
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };

    public ProgressForm(Shell shell, DownloadItem item)
    {
        _shell = shell;
        _item = item;
        UiKit.Dialog(this, item.DisplayName);
        Icon = shell.AppIcon;
        MinimizeBox = true;

        var header = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Top, Padding = new Padding(16, 14, 16, 4) };
        var icon = new PictureBox
        {
            Image = Glyphs.Render(Glyphs.ForCategory(item.Category), LogicalToDeviceUnits(32), Glyphs.Accent),
            SizeMode = PictureBoxSizeMode.CenterImage,
            Size = new Size(LogicalToDeviceUnits(40), LogicalToDeviceUnits(40)),
            Margin = new Padding(0, 0, 10, 0),
        }.Picture(item.Category);
        header.Called("");
        // The name and the address are data: an "&" in them is shown, not taken as an Alt shortcut.
        var title = new Label { Text = item.DisplayName, UseMnemonic = false, AutoSize = true, Font = new Font(Font.FontFamily, 11f * UiKit.TextScale, FontStyle.Bold), MaximumSize = new Size(this.Em(470), 0) };
        var url = new Label { Text = item.Url, UseMnemonic = false, AutoSize = false, AutoEllipsis = true, ForeColor = Theme.Muted, Size = new Size(this.Em(470), this.Em(18)) };
        header.Controls.Add(icon, 0, 0);
        header.SetRowSpan(icon, 2);
        header.Controls.Add(title, 1, 0);
        header.Controls.Add(url, 1, 1);

        var grid = UiKit.Grid(0, 100);
        void Row(string caption, Label value, Label? label = null)
        {
            // Long errors wrap instead of widening the window, with the caption beside their first line.
            value.MaximumSize = new Size(this.Em(420), 0);
            value.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            value.Margin = new Padding(0, 7, 0, 7);
            label ??= UiKit.Caption(caption, muted: true);
            label.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            grid.Controls.Add(label);
            grid.Controls.Add(value);
        }
        Row("Status", _status);
        Row("File size", _size);
        Row("Downloaded", _downloaded);
        Row("Transfer rate", _speed);
        Row("Time left", _eta);
        Row("Resume support", _resume);
        Row("Networks", _networks, _networksCaption); // shown while the download uses, or wanted, more than one network
        grid.Controls.Add(_bar);
        grid.SetColumnSpan(_bar, 2);
        grid.Controls.Add(_map);
        grid.SetColumnSpan(_map, 2);
        _bar.Margin = new Padding(0, 12, 0, 6);
        _bar.Height = LogicalToDeviceUnits(8);
        _map.Margin = new Padding(0, 0, 0, 8);
        _map.Height = LogicalToDeviceUnits(16);

        _connections.View = View.Details;
        _connections.AccessibleName = "Connections";
        _connectionsFrame.Called("");
        _limit.AccessibleName = "Speed limit for this download in KB/s";
        _connections.FullRowSelect = true;
        _connections.Dock = DockStyle.Fill;
        _connections.Columns.Add("#", this.Em(36));
        _networkColumn = NetLinks.Enabled || item.SnapshotLanes().Length > 1;
        if (_networkColumn) _connections.Columns.Add("Network", this.Em(110));
        _connections.Columns.Add("Downloaded", this.Em(130), HorizontalAlignment.Right);
        _connections.Columns.Add("Speed", this.Em(110), HorizontalAlignment.Right);
        _connections.Columns.Add("State", this.Em(170));
        // State column, the last: green while receiving, yellow while connecting or waiting to retry.
        var state = _connections.Columns.Count - 1;
        Theme.StyleList(_connections, (row, column) =>
            column != state ? null : row.SubItems[state].Text == "Receiving data" ? Theme.SuccessText : Theme.WarningText);
        _connectionsFrame.BackColor = Theme.Border; // a 1px frame in theme colours around the list
        // With a large Text size the list gives way first, so the window still fits the screen with the connections shown.
        var screen = (Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen)?.WorkingArea.Height ?? int.MaxValue;
        _connectionsFrame.Height = Math.Min(this.Em(150), Math.Max(LogicalToDeviceUnits(80), screen / 4));
        _connectionsFrame.Margin = new Padding(0, 0, 0, 6);
        _connectionsFrame.Controls.Add(_connections);
        grid.Controls.Add(_connectionsFrame);
        grid.SetColumnSpan(_connectionsFrame, 2);

        var limitRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 6, 0, 0), AccessibleName = "" };
        limitRow.Controls.AddRange([_limitOn, _limit, UiKit.Caption("KB/s", muted: true)]);
        grid.Controls.Add(limitRow);
        grid.SetColumnSpan(limitRow, 2);
        grid.Controls.Add(_closeWhenDone);
        grid.SetColumnSpan(_closeWhenDone, 2);

        _limitOn.Checked = item.SpeedLimit > 0;
        _limit.Value = Math.Clamp(item.SpeedLimit > 0 ? item.SpeedLimit / 1024 : 512, _limit.Minimum, _limit.Maximum);
        _limit.Enabled = _limitOn.Checked;
        _limitOn.CheckedChanged += (_, _) => ApplyLimit();
        _limit.ValueChanged += (_, _) => ApplyLimit();

        _pause = UiKit.Button("&Pause", (_, _) => TogglePause());
        _details = UiKit.Button("Show &connections", (_, _) => ToggleConnections());
        _refresh = UiKit.Button("Refresh &address…", (_, _) => _shell.ShowRefresh(_item));
        _stop = UiKit.Button("&Stop", async (_, _) =>
        {
            await _item.PauseAsync();
            Close();
        });
        Theme.Tint(_stop, ButtonRole.Stop);
        // Shown instead of Pause and Stop once the download has finished.
        _openFolder = UiKit.Button("Open &folder", (_, _) => Shell.Reveal(_item));
        _close = UiKit.Button("Close", (_, _) => Close());
        Theme.Tint(_close, ButtonRole.Primary);
        Controls.Add(grid);
        Controls.Add(header);
        Controls.Add(UiKit.ButtonRow(_close, _openFolder, _stop, _pause, _refresh, _details));
        MinimumSize = new Size(this.Em(580), 0);

        _timer.Tick += (_, _) => ShowState(_item);
        _timer.Start();
        ShowState(item);
        ActiveControl = item.Status == DownloadStatus.Completed ? _close : _pause; // the main action, not the first check box
        FormClosed += (_, _) => _timer.Dispose();
    }

    public bool CloseWhenDone => _closeWhenDone.Checked;

    public void KeepOpenWhenDone() => _closeWhenDone.Checked = false;
    public DownloadItem Item => _item;

    private static Label Value() => new() { AutoSize = true, UseMnemonic = false, Anchor = AnchorStyles.Left, Margin = new Padding(0, 4, 0, 4) };

    private void ShowState(DownloadItem d)
    {
        var running = d.IsRunning;
        var pct = Format.Percent(d);
        // The title is what a screen reader reads on request (and Alt+Tab shows): the state first when it isn't simply downloading.
        var plain = d.Waiting == WaitReason.None && !d.Verifying && d.Status is DownloadStatus.Downloading or DownloadStatus.Completed;
        var title = (plain ? "" : Format.Status(d).TrimEnd('…') + " – ") + (pct.Length > 0 ? $"{pct} {d.DisplayName}" : d.DisplayName);
        if (Text != title)
        {
            Text = title;
            AccessibleName = title; // as it is: a window's default name drops the "&" of a file name
        }

        _status.Text = d.Waiting switch
        {
            WaitReason.Network => "Waiting for the network… The download continues by itself when the connection is back.",
            WaitReason.Server => "The server can't be reached. Trying again…",
            _ => d.Status switch
            {
                DownloadStatus.Downloading => d.Verifying ? Format.Verifying(d) : d.Checking ? "Checking the file…"
                    : d.Networks is var networks and > 1 ? $"Downloading with {d.ActiveConnections} connections over {networks} networks"
                    : $"Downloading with {d.ActiveConnections} of {d.Connections} connections",
                DownloadStatus.Completed => Format.Checksum(d) is { Length: > 0 } checksum && !d.Verifying ? checksum : Format.Status(d),
                DownloadStatus.Error => $"Error: {d.Error} {Format.Advice(d)}".TrimEnd(),
                _ => Format.Status(d),
            },
        };
        _status.ForeColor = Theme.TextForStatus(d);
        _size.Text = Format.Bytes(d.Size);
        _downloaded.Text = pct.Length > 0 ? $"{Format.Bytes(d.Received)}  ({pct})" : Format.Bytes(d.Received);
        var flowing = d.Status == DownloadStatus.Downloading && d.Waiting == WaitReason.None;
        _speed.Text = flowing ? Format.Speed(d.Speed) : "–";
        _eta.Text = flowing ? Format.Eta(d.EtaSeconds) : "–";
        var checking = d.Status is DownloadStatus.Queued or DownloadStatus.Connecting && d.Size is null;
        _resume.Text = checking ? "Checking…" : d.Resumable ? "Yes" : "No (one connection, restarts if interrupted)";
        _resume.ForeColor = checking ? Theme.Muted : d.Resumable ? Theme.SuccessText : Theme.WarningText;
        ShowNetworks(d);
        _bar.SetValue(d.Fraction ?? 0, Theme.ForStatus(d), pct);
        _map.Show(d);
        var canPause = running || d.Status == DownloadStatus.Queued;
        var pauseText = running && d.Verifying ? "S&kip check" : canPause ? "&Pause" : "&Resume"; // the transfer is done: pausing can only end the check
        if (_pause.Text != pauseText) _pause.Text = pauseText;
        _pause.ForeColor = Theme.HighContrast ? Theme.ButtonText : canPause ? Theme.WarningText : Theme.SuccessText; // yellow pauses, green resumes
        var done = d.Status == DownloadStatus.Completed;
        _pause.Visible = _stop.Visible = !done;
        _openFolder.Visible = _close.Visible = done;
        _refresh.Visible = d is { Status: DownloadStatus.Error, LinkExpired: true };
        if (_connections.Visible) RefreshConnections(d);
        if (IsHandleCreated) Taskbar.Set(this, TaskbarFor(d), d.Fraction ?? 0);
    }

    /// <summary>The Networks row: one line per network, with its speed or why it isn't used. Hidden with one network.</summary>
    private void ShowNetworks(DownloadItem d)
    {
        var lanes = d.SnapshotLanes();
        var note = d.NetworksNote;
        var show = lanes.Length > 1 || note is not null;
        if (show != _networksShown)
        {
            _networksShown = show;
            _networks.Visible = _networksCaption.Visible = show;
        }
        if (!show) return;
        var text = lanes.Length == 1 ? $"Only {lanes[0].Name}: {note}." : string.Join("\n", lanes.Select(Line));
        if (_networks.Text != text) _networks.Text = text;

        static string Line(LaneInfo l) => l.Own || l.State == LaneState.Active
            ? l.Metered ? $"{l.Name}: metered, {Format.Speed(l.Speed, "0 B/s")}, {Format.Bytes(l.Bytes)} so far" : $"{l.Name}: {Format.Speed(l.Speed, "0 B/s")}"
            : l.State switch
            {
                LaneState.Joining => $"{l.Name}: being checked…",
                LaneState.Resting => $"{l.Name}: not used for now. {Format.Sentence(l.Reason)}".TrimEnd(),
                LaneState.Refused => $"{l.Name}: not used. {Format.Sentence(l.Reason)}".TrimEnd(),
                _ => $"{l.Name}: not used any more. {Format.Sentence(l.Reason)}".TrimEnd(),
            };
    }

    /// <summary>This download on its own taskbar button: green running, yellow paused or waiting, red failed.</summary>
    private static TaskbarState TaskbarFor(DownloadItem d) => d.Waiting != WaitReason.None ? TaskbarState.Paused : d.Status switch
    {
        DownloadStatus.Downloading or DownloadStatus.Connecting => d.Size is null ? TaskbarState.Indeterminate : TaskbarState.Normal,
        DownloadStatus.Paused or DownloadStatus.Queued => TaskbarState.Paused,
        DownloadStatus.Error => TaskbarState.Error,
        _ => TaskbarState.None,
    };

    private void RefreshConnections(DownloadItem d)
    {
        var rows = d.SnapshotConnections();
        _connections.BeginUpdate();
        while (_connections.Items.Count > rows.Length) _connections.Items.RemoveAt(_connections.Items.Count - 1);
        for (var i = 0; i < rows.Length; i++)
        {
            var c = rows[i];
            string[] cells = _networkColumn
                ? [c.Number.ToString(), c.Network ?? DownloadItem.OwnRouteName, Format.Bytes(c.Received), Format.Speed(c.Speed), c.State]
                : [c.Number.ToString(), Format.Bytes(c.Received), Format.Speed(c.Speed), c.State];
            if (i >= _connections.Items.Count) _connections.Items.Add(new ListViewItem(cells));
            else for (var j = 0; j < cells.Length; j++)
            {
                if (_connections.Items[i].SubItems[j].Text != cells[j]) _connections.Items[i].SubItems[j].Text = cells[j];
            }
        }
        // The last column takes the width that is left (after any scrollbar), so there's no horizontal scrolling.
        var others = _connections.Columns.Cast<ColumnHeader>().Take(_connections.Columns.Count - 1).Sum(c => c.Width);
        var last = Math.Max(this.Em(80), _connections.ClientSize.Width - others);
        if (_connections.Columns[^1].Width != last) _connections.Columns[^1].Width = last;
        _connections.EndUpdate();
    }

    private void TogglePause()
    {
        if (_item.IsRunning || _item.Status == DownloadStatus.Queued) _ = _item.PauseAsync();
        else _shell.Queue.Resume(_item);
    }

    public void ToggleConnections()
    {
        _connectionsFrame.Visible = !_connectionsFrame.Visible;
        _details.Text = _connectionsFrame.Visible ? "Hide &connections" : "Show &connections";
        ShowState(_item);
    }

    /// <summary>Esc closes the window, as its close button does. The download carries on.</summary>
    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData != Keys.Escape) return base.ProcessDialogKey(keyData);
        Close();
        return true;
    }

    private void ApplyLimit()
    {
        _limit.Enabled = _limitOn.Checked;
        _item.SetSpeedLimit(_limitOn.Checked ? (long)_limit.Value * 1024 : 0);
    }
}
