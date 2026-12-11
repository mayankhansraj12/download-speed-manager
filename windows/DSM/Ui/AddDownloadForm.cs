using Dsm.Engine;
using Dsm.Platform;

namespace Dsm.Ui;

/// <summary>"New download" dialog: checks the link, then lets the user pick name, folder and connections.</summary>
internal sealed class AddDownloadForm : Form
{
    private readonly AppSettings _settings;
    private readonly Shell? _shell;          // finds a download this link could be the rest of; none in some tests
    private readonly long? _prefillSize;     // what the browser said the file's size is
    private readonly IReadOnlyDictionary<string, string> _headers;
    private readonly TextBox _url = new();
    private readonly TextBox _name = new();
    private readonly TextBox _folder = new();
    private readonly ComboBox _category = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly NumericUpDown _connections = new() { Minimum = 1, Maximum = 32, Width = UiKit.Em(60) };
    private readonly CheckBox _startAt = new() { Text = "Start &at", AutoSize = true, Margin = new Padding(0, 5, 6, 3) };
    private readonly TimeBox _startTime = new() { AccessibleName = "Start time", Enabled = false };
    private readonly Label _startDay = UiKit.Caption("", muted: true, data: true);
    private readonly Button _start;
    private readonly Label _info = UiKit.Caption("", muted: true, data: true);
    private readonly Label _space = UiKit.Caption("", muted: true, data: true);    // "Not enough free space" under the link's details
    private readonly Label _nameNote = UiKit.Caption("", muted: true, data: true); // "This file is a program" under the name
    private readonly Label _matchNote = UiKit.Caption("", data: true);              // "This looks like the rest of…" under the link's details
    private readonly Button _useMatch;
    private readonly PictureBox _icon = new() { SizeMode = PictureBoxSizeMode.CenterImage };
    private readonly TextBox _checksum = new();
    private readonly Label _checksumNote = UiKit.Caption("", muted: true, data: true); // what the checksum was read as, or why it wasn't
    private readonly System.Windows.Forms.Timer _debounce = new() { Interval = 600 };
    private readonly System.Windows.Forms.Timer _folderDebounce = new() { Interval = 600 };
    private readonly System.Windows.Forms.Timer _tell = new() { Interval = 700 }; // the result of a link check is said once it has settled
    private CancellationTokenSource? _probe;
    private (string Text, Color Color, long? Size)? _checked; // what the last successful link check found
    private int _spaceAsked;
    private bool _nameEdited;
    private bool _folderEdited;
    private bool _updating;
    private DownloadItem? _match;  // a download whose link stopped working, that this link looks like the rest of
    private bool _matchShown;      // the note under the link's details is there (Visible reads false until the window is shown)

    public AddDownloadForm(AppSettings settings, AddRequest prefill, Icon icon, Shell? shell = null)
    {
        _settings = settings;
        _shell = shell;
        _prefillSize = prefill.Size;
        _headers = prefill.Headers ?? new Dictionary<string, string>();
        UiKit.Dialog(this, "New download");
        Icon = icon;

        var width = this.Em(460);
        _url.Width = width;
        _name.Width = width;
        _info.MaximumSize = new Size(width, 0); // a long error wraps instead of widening the dialog
        _space.MaximumSize = new Size(width, 0);
        _space.ForeColor = Theme.DangerText;
        _space.Visible = false;
        _nameNote.MaximumSize = new Size(width, 0);
        _nameNote.Visible = false;
        _matchNote.MaximumSize = new Size(width, 0);
        _useMatch = UiKit.Button("Contin&ue that download", async (_, _) => await ContinueMatchAsync());
        _useMatch.Margin = new Padding(0, 2, 0, 6);
        _matchNote.Visible = _useMatch.Visible = false;
        _folder.Width = width - this.Em(100);
        _category.Items.AddRange(Categories.All);
        if (UiKit.TextScale > 1) _category.Width = this.Em(121); // its usual width, grown with the text so "Documents" still fits
        _connections.Value = Math.Clamp(prefill.Connections ?? settings.DefaultConnections, 1, 32);
        _icon.Size = new Size(LogicalToDeviceUnits(40), LogicalToDeviceUnits(40));
        _icon.Image = Glyphs.Render(Glyphs.Download, LogicalToDeviceUnits(32), Glyphs.Accent);
        _icon.Picture("New download");
        _url.AccessibleName = "Link to download"; // it has no caption of its own

        var grid = UiKit.Grid(0, 100, 0);
        grid.Controls.Add(_icon, 0, 0);
        grid.SetRowSpan(_icon, 2);
        grid.Controls.Add(_url, 1, 0);
        grid.SetColumnSpan(_url, 2);
        var details = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = Padding.Empty, AccessibleName = "" };
        details.Controls.AddRange([_info, _space, _matchNote, _useMatch]);
        grid.Controls.Add(details, 1, 1);
        grid.SetColumnSpan(details, 2);
        grid.Controls.Add(UiKit.Caption("File &name"), 0, 2);
        grid.Controls.Add(_name, 1, 2);
        grid.SetColumnSpan(_name, 2);
        grid.Controls.Add(_nameNote, 1, 3);
        grid.SetColumnSpan(_nameNote, 2);
        grid.Controls.Add(UiKit.Caption("Sa&ve to"), 0, 4);
        grid.Controls.Add(_folder, 1, 4);
        grid.Controls.Add(UiKit.Button("&Browse…", (_, _) => BrowseFolder()), 2, 4);
        grid.Controls.Add(UiKit.Caption("Ca&tegory"), 0, 5);
        var options = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty, WrapContents = false, AccessibleName = "" };
        var connectionsCaption = UiKit.Caption("C&onnections");
        connectionsCaption.Margin = new Padding(16, 7, 12, 7); // the gap that three spaces in the text used to make
        _category.AccessibleName = "Category"; // its caption is in the grid, outside this row, so Windows Forms doesn't find it
        options.Controls.AddRange([_category, connectionsCaption, _connections]);
        grid.Controls.Add(options, 1, 5);
        grid.SetColumnSpan(options, 2);
        // A time for this download to start by itself: it is added paused and waits for it.
        var timed = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty, WrapContents = false, AccessibleName = "" };
        timed.Controls.AddRange([_startAt, _startTime, _startDay]);
        grid.Controls.Add(timed, 1, 6);
        grid.SetColumnSpan(timed, 2);
        _startTime.Value = prefill.StartAt is { } at ? TimeOnly.FromDateTime(at) : new TimeOnly(1, 0);
        _startAt.Checked = prefill.StartAt is not null;
        grid.Controls.Add(UiKit.Caption("Chec&ksum"), 0, 7);
        _checksum.Width = width - this.Em(100);
        _checksum.PlaceholderText = "Optional: the SHA-256 the website shows for this file";
        grid.Controls.Add(_checksum, 1, 7);
        grid.Controls.Add(UiKit.Button("&Paste", (_, _) => PasteChecksum()), 2, 7);
        _checksumNote.MaximumSize = new Size(width, 0);
        _checksumNote.Visible = false;
        grid.Controls.Add(_checksumNote, 1, 8);
        grid.SetColumnSpan(_checksumNote, 2);
        _checksum.Text = prefill.Checksum ?? "";
        _checksum.TextChanged += (_, _) => ShowChecksumNote();
        ShowChecksumNote();

        var start = _start = UiKit.Button("&Start download", (_, _) => Finish(startNow: true));
        Theme.Tint(start, ButtonRole.Go);
        _startAt.CheckedChanged += (_, _) => ShowStartTime();
        _startTime.TextChanged += (_, _) => ShowStartTime();
        ShowStartTime();
        var later = UiKit.Button("Download &later", (_, _) => Finish(startNow: false));
        var cancel = UiKit.Button("Cancel", (_, _) => Close());
        Controls.Add(grid);
        Controls.Add(UiKit.ButtonRow(cancel, start, later));
        AcceptButton = start;
        CancelButton = cancel;

        _url.Text = prefill.Url;
        _name.Text = prefill.FileName ?? "";
        _nameEdited = !string.IsNullOrEmpty(prefill.FileName);
        _folderEdited = !string.IsNullOrEmpty(prefill.Folder);
        SelectCategory(Categories.For(prefill.FileName ?? Shell.FileNameFromUrl(prefill.Url)));
        if (_folderEdited) _folder.Text = prefill.Folder!;
        ShowNameNote();

        _url.TextChanged += (_, _) => { _debounce.Stop(); _debounce.Start(); };
        _name.TextChanged += (_, _) => { if (!_updating) _nameEdited = true; };
        _name.TextChanged += (_, _) => ShowNameNote(); // also for names the link check fills in
        _folder.TextChanged += (_, _) => { if (!_updating) _folderEdited = true; };
        _folder.TextChanged += (_, _) => { _folderDebounce.Stop(); _folderDebounce.Start(); }; // the free space follows the folder
        _folderDebounce.Tick += (_, _) => { _folderDebounce.Stop(); _ = ShowSpaceAsync(); };
        _category.SelectedIndexChanged += (_, _) => { if (!_folderEdited) SetFolder(_settings.FolderFor((string)_category.SelectedItem!)); };
        _debounce.Tick += (_, _) => { _debounce.Stop(); _ = CheckLinkAsync(); };
        _tell.Tick += (_, _) => Tell();
        Shown += (_, _) =>
        {
            TopMost = true; // links from the browser or clipboard should not open behind other windows
            Activate();
            TopMost = false;
            (_url.Text.Length == 0 ? _url : (Control)_name).Focus();
            _ = CheckLinkAsync();
        };
        FormClosed += (_, _) =>
        {
            _probe?.Cancel();
            _debounce.Dispose();
            _folderDebounce.Dispose();
            _tell.Dispose();
        };
    }

    /// <summary>Now on the wall clock: the queue's, so tests can set it.</summary>
    private DateTime Now => _shell?.Queue.Now ?? DateTime.Now;

    /// <summary>With "Start at" ticked the green button schedules instead of starting, and the day the time means is shown.</summary>
    private void ShowStartTime()
    {
        _startTime.Enabled = _startAt.Checked;
        var text = _startAt.Checked ? "S&chedule download" : "&Start download";
        if (_start.Text != text) _start.Text = text;
        var now = Now;
        _startDay.Text = !_startAt.Checked ? ""
            : _startTime.Value is { } time ? (Schedule.NextTime(time, now) is var at && at.Date == now.Date ? "today" : $"tomorrow, {at:M}")
            : "Type a time, for example 01:00.";
        _startTime.AccessibleDescription = _startDay.Text.Length > 0 ? _startDay.Text : null;
    }

    /// <summary>The request to add, set when the user presses Start download or Download later.</summary>
    public AddRequest? Result { get; private set; }

    internal async Task CheckLinkAsync()
    {
        _probe?.Cancel();
        _checked = null;
        _space.Visible = false;
        ShowMatch(null);
        if (Shell.AsHttpUrl(_url.Text) is not { } url)
        {
            if (_url.Text.Trim().Length == 0) ShowInfo("Paste a download link (http or https).", Theme.Muted);
            else ShowInfo("That doesn't look like an http or https link.", Theme.DangerText);
            return;
        }
        var probe = _probe = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        ShowInfo("Checking the link…", Theme.Muted);
        try
        {
            var result = await Http.ProbeAsync(new Uri(url), _headers, probe.Token);
            if (probe != _probe || IsDisposed) return;
            if (!_nameEdited) SetName(result.FileName);
            SelectCategory(Categories.For(_name.Text));
            var size = result.Size is long s ? Format.Bytes(s) : "Unknown size";
            _checked = result.Resumable
                ? ($"{size}  ·  resume supported", Theme.SuccessText, result.Size)
                : ($"{size}  ·  this server can't resume (one connection)", Theme.WarningText, result.Size);
            ShowMatch(_shell?.FindRefreshTarget(url, _name.Text, result.Size ?? _prefillSize));
            ShowInfo(_checked.Value.Text, _checked.Value.Color);
            await ShowSpaceAsync();
        }
        catch (Exception ex)
        {
            if (IsDisposed || probe != _probe) return; // a newer check replaced this one, or the dialog closed
            ShowInfo(ex is OperationCanceledException ? "The server didn't answer in time." : $"Couldn't check the link: {Http.Describe(ex)}",
                Theme.DangerText);
        }
    }

    /// <summary>Add the free space of the chosen folder's drive to the link's details, and say so when the file won't fit.
    /// Asked on a pool thread: a network drive that doesn't answer must not freeze the window. Nothing is blocked here;
    /// the download itself refuses to start if the space is still missing then.</summary>
    private async Task ShowSpaceAsync()
    {
        var asked = ++_spaceAsked;
        if (_checked is not { } found) return;
        var folder = _folder.Text.Trim();
        if (folder.Length == 0)
        {
            ShowInfo(found.Text, found.Color);
            _space.Visible = false;
            return;
        }
        (long? Free, string Volume) answer;
        try { answer = await Task.Run(() => (DiskSpace.Free(folder), DiskSpace.Volume(folder))); }
        catch (Exception) { return; } // nothing to add: the link's details stay as they are
        if (IsDisposed || asked != _spaceAsked || _checked != found) return; // a newer question, a new link, or the window closed
        if (answer.Free is not long free)
        {
            ShowInfo(found.Text, found.Color);
            _space.Visible = false;
            return;
        }
        ShowInfo($"{found.Text}  ·  {Format.Bytes(free)} free on {answer.Volume}", found.Color);
        var tooBig = found.Size is long size && size > free;
        _space.Text = tooBig ? $"Not enough free space on {answer.Volume} for this file." : "";
        _space.Visible = tooBig;
        Describe();
    }

    /// <summary>Status line under the address: green fine, yellow limitation, red problem, grey neutral.</summary>
    private void ShowInfo(string text, Color color)
    {
        var changed = _info.Text != text;
        _info.Text = text;
        _info.ForeColor = color;
        Describe();
        // The line changes without the focus moving, and twice in a row (the link's details, then the free space):
        // say where it ends up, once, and never "Checking…".
        if (!changed || color == Theme.Muted) return;
        _tell.Stop();
        _tell.Start();
    }

    private void Tell()
    {
        _tell.Stop();
        if (!Visible || _info.ForeColor == Theme.Muted) return;
        var text = _info.Text.Replace("  ·  ", ", ");
        if (_space.Visible) text = $"{text}. {_space.Text}";
        if (_matchShown) text = $"{text}. {_matchNote.Text}"; // the offer is heard without looking for it
        Announcer.Say(text, important: _space.Visible || _matchShown || _info.ForeColor == Theme.DangerText);
    }

    /// <summary>What a screen reader reads with the address field: the lines under it.</summary>
    private void Describe()
    {
        var text = _space.Visible ? $"{_info.Text}. {_space.Text}" : _info.Text;
        _url.AccessibleDescription = _matchShown ? $"{text}. {_matchNote.Text}" : text;
    }

    /// <summary>Offer to continue a download whose link stopped working, when this link can hardly be anything else.</summary>
    private void ShowMatch(DownloadItem? match)
    {
        _match = match;
        _matchShown = match is not null;
        _matchNote.Visible = _useMatch.Visible = _matchShown;
        if (match is null) return;
        var done = match.Size is long size ? $"{Format.Bytes(match.Received)} of {Format.Bytes(size)}" : Format.Bytes(match.Received);
        _matchNote.Text = $"This looks like the rest of \"{match.DisplayName}\" ({done} downloaded), whose link stopped working.";
        _matchNote.ForeColor = Theme.Text;
        _useMatch.Enabled = true;
        Describe();
    }

    /// <summary>Give the waiting download this link instead of adding a new one. Refused: the dialog is an ordinary New download again.</summary>
    private async Task ContinueMatchAsync()
    {
        if (_match is not { } item || _shell is null || Shell.AsHttpUrl(_url.Text) is not { } url) return;
        _useMatch.Enabled = false;
        _matchNote.Text = "Checking that it is the same file…"; // its end is said; this is not
        _matchNote.ForeColor = Theme.Muted;
        var result = await _shell.RefreshAsync(item, new NewAddress(url, _headers));
        if (IsDisposed) return;
        if (result.Ok)
        {
            Close(); // nothing is added: the waiting download continues, and the shell has said so
            return;
        }
        _match = null;
        _useMatch.Visible = false;
        _matchNote.Text = $"It is not the same file: {result.Message} You can still add it as a new download.";
        _matchNote.ForeColor = Theme.WarningText;
        Describe();
        Announcer.Say(_matchNote.Text, important: true);
    }

    /// <summary>Say plainly when the file is a program, and warn when its name poses as another type.</summary>
    private void ShowNameNote()
    {
        var name = Http.Sanitize(_name.Text);
        var risk = _name.Text.Trim().Length == 0 ? NameRisk.None : Http.RiskOf(name);
        _nameNote.Text = risk == NameRisk.None ? "" : Http.DescribeRisk(name) ?? "";
        _nameNote.ForeColor = risk == NameRisk.Disguised ? Theme.DangerText : Theme.WarningText;
        _nameNote.Visible = risk != NameRisk.None;
        var said = _name.AccessibleDescription;
        _name.AccessibleDescription = _nameNote.Visible ? _nameNote.Text : null; // read with the name field
        // A warning that appears while the dialog is open is said; one that was there from the start is read with the field.
        if (Visible && _nameNote.Visible && said != _nameNote.Text) Announcer.Say(_nameNote.Text, important: true);
    }

    /// <summary>Under the checksum field: what the text is read as, a word about old kinds, or why it can't be read.</summary>
    private Checksum? ShowChecksumNote()
    {
        var sum = Checksums.Parse(_checksum.Text, out var problem);
        var text = problem ?? (sum is null ? "" : sum.Legacy
            ? $"Read as {sum.Label}, an old kind of checksum: a match shows the file arrived undamaged, not that nobody replaced it on purpose."
            : $"Read as {sum.Label}. The file is checked when it has finished.");
        _checksumNote.Text = text;
        _checksumNote.ForeColor = problem is not null ? Theme.DangerText : sum is { Legacy: true } ? Theme.WarningText : Theme.Muted;
        _checksumNote.Visible = text.Length > 0;
        _checksum.AccessibleDescription = text.Length > 0 ? text : null; // read with the field
        return problem is null ? sum : null;
    }

    private void PasteChecksum()
    {
        if (Checksums.Parse(Shell.ClipboardText(), out _) is not { } sum)
        {
            Announcer.Say("The clipboard doesn't hold a checksum.");
            return;
        }
        _checksum.Text = sum.Algorithm == "sha256" ? sum.Hex : sum.ToString();
        _checksum.Focus();
    }

    private void SetName(string name)
    {
        _updating = true;
        _name.Text = name;
        _updating = false;
    }

    private void SetFolder(string folder)
    {
        _updating = true;
        _folder.Text = folder;
        _updating = false;
    }

    private void SelectCategory(string category)
    {
        if ((string?)_category.SelectedItem == category) return;
        _category.SelectedItem = category;
        if (!_folderEdited) SetFolder(_settings.FolderFor(category));
    }

    private void BrowseFolder()
    {
        using var dialog = new FolderBrowserDialog { SelectedPath = _folder.Text, UseDescriptionForTitle = true, Description = "Save downloads to" };
        if (dialog.ShowDialog(this) == DialogResult.OK) _folder.Text = dialog.SelectedPath;
    }

    private void Finish(bool startNow)
    {
        if (Shell.AsHttpUrl(_url.Text) is not { } url)
        {
            ShowInfo("Enter an http or https link first.", Theme.DangerText);
            _url.Focus();
            return;
        }
        DateTime? startAt = null;
        if (startNow && _startAt.Checked)
        {
            if (_startTime.Value is not { } time)
            {
                _startTime.Focus();
                Announcer.Say(_startDay.Text, important: true);
                return;
            }
            startAt = Schedule.NextTime(time, Now);
        }
        if (Checksums.Parse(_checksum.Text, out var problem) is null && problem is not null)
        {
            ShowChecksumNote();
            _checksum.Focus();
            Announcer.Say(problem, important: true);
            return;
        }
        var name = _name.Text.Trim();
        Result = new AddRequest(url, name.Length > 0 ? Http.Sanitize(name) : null, _folder.Text.Trim(),
            (int)_connections.Value, _headers, startNow, StartAt: startAt, Checksum: _checksum.Text.Trim().Length > 0 ? _checksum.Text : null);
        DialogResult = DialogResult.OK;
        Close();
    }
}
