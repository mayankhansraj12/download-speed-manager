namespace Dsm.Ui;

/// <summary>Bar under the toolbar: "Version X is available" with Install update / What's new / Later.</summary>
internal sealed class UpdateBar : Panel
{
    private readonly Label _text = new() { AutoSize = true, UseMnemonic = false, Anchor = AnchorStyles.Left, Margin = new Padding(8, 7, 0, 0) }; // an error text can contain "&"
    private readonly PictureBox _icon = new() { SizeMode = PictureBoxSizeMode.CenterImage, Margin = new Padding(0, 3, 0, 0) };
    private readonly Button _install;
    private readonly Button _notes;
    private readonly Button _later;
    private Color _stripe = Theme.Success; // left edge: green available, yellow important, red failed

    public UpdateBar()
    {
        Dock = DockStyle.Top;
        Visible = false;
        BackColor = Theme.Chrome;
        Padding = new Padding(14, 7, 12, 7);
        Height = LogicalToDeviceUnits(46);
        _icon.Size = new Size(LogicalToDeviceUnits(22), LogicalToDeviceUnits(22));

        _install = UiKit.Button("&Install update", (_, _) => InstallClicked?.Invoke(this, EventArgs.Empty));
        Theme.Tint(_install, ButtonRole.Go);
        _notes = UiKit.Button("What's &new", (_, _) => NotesClicked?.Invoke(this, EventArgs.Empty));
        _later = UiKit.Button("&Later", (_, _) => Visible = false);
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            AutoSize = true,
            BackColor = Theme.Chrome,
        };
        buttons.Controls.AddRange([_later, _notes, _install]);
        // The row is filled from the right; Tab still goes the way the buttons are read, left to right.
        _install.TabIndex = 0;
        _notes.TabIndex = 1;
        _later.TabIndex = 2;
        // Focus doesn't stay on a button that has just been hidden: it moves on to the next part of the window.
        _later.Click += (_, _) => Parent?.SelectNextControl(this, forward: true, tabStopOnly: true, nested: true, wrap: true);
        var message = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Theme.Chrome, TabStop = false };
        message.Controls.AddRange([_icon, _text]);
        message.Called("");
        buttons.Called("");
        _icon.Picture("Update");
        AccessibleRole = AccessibleRole.Grouping;
        AccessibleName = "Update";
        Controls.Add(message);
        Controls.Add(buttons);
        message.TabIndex = 1;
        buttons.TabIndex = 0;
    }

    /// <summary>F6 lands on the first button that can be used.</summary>
    public void FocusFirst() => (_install.Enabled ? _install : _notes).Focus();

    /// <summary>What the bar last said, so each text is said once.</summary>
    private string _said = "";

    private void Tell(string text, bool important)
    {
        if (text == _said) return;
        _said = text;
        Announcer.Say(text, important);
    }

    public event EventHandler? InstallClicked;
    public event EventHandler? NotesClicked;

    public void ShowAvailable(string version, string current, bool required, bool portable)
    {
        SetStripe(required ? Theme.Warning : Theme.Success);
        _icon.Image = Glyphs.Render(Glyphs.Download, LogicalToDeviceUnits(20), _stripe);
        _text.ForeColor = Theme.Text;
        _text.Text = required
            ? $"Important update: version {version} fixes problems in version {current}."
            : $"Version {version} is available. You have {current}.";
        _install.Text = portable ? "Do&wnload" : "&Install update";
        _install.Enabled = _notes.Enabled = _later.Enabled = true;
        _later.Visible = true;
        Visible = true;
        _icon.AccessibleName = required ? "Important update" : "Update available";
        Tell($"{_text.Text} Press F6 to move to the update bar.", important: true);
    }

    public void ShowProgress(string text)
    {
        SetStripe(Theme.Success); // running fine (also after "Try again" replaced an error)
        _icon.Image = Glyphs.Render(Glyphs.Download, LogicalToDeviceUnits(20), Theme.Success);
        _text.ForeColor = Theme.Text;
        _text.Text = text;
        _install.Enabled = _later.Enabled = false;
        Visible = true;
        _icon.AccessibleName = "Updating";
        // "Downloading the update… 42%" changes every percent: say the sentence once, without the number.
        var at = text.IndexOf('…');
        Tell(at >= 0 && at < text.Length - 1 && text.EndsWith('%') ? text[..(at + 1)] : text, important: false);
    }

    public void ShowError(string text)
    {
        SetStripe(Theme.Danger);
        _icon.Image = Glyphs.Render(Glyphs.Info, LogicalToDeviceUnits(20), Theme.Danger);
        _text.ForeColor = Theme.DangerText;
        _text.Text = text;
        _install.Text = "Try &again";
        _install.Enabled = _later.Enabled = true;
        Visible = true;
        _icon.AccessibleName = "Update failed";
        Tell(text, important: true);
    }

    private void SetStripe(Color color)
    {
        if (_stripe == color) return;
        _stripe = color;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var accent = new SolidBrush(_stripe);
        e.Graphics.FillRectangle(accent, 0, 0, LogicalToDeviceUnits(3), Height);
        using var line = new Pen(Theme.Border);
        e.Graphics.DrawLine(line, 0, Height - 1, Width, Height - 1);
    }
}
