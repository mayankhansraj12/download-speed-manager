using Dsm.Engine;

namespace Dsm.Ui;

/// <summary>
/// "Shutting down in 60 seconds": the last word before the app exits or the PC sleeps, hibernates or shuts down.
/// Cancel has the focus and is the default, so a key pressed by someone who was typing elsewhere cancels, never confirms.
/// </summary>
internal sealed class CountdownForm : Form
{
    private readonly WhenDone _action;
    private readonly TimeProvider _clock;
    private readonly DateTime _deadline; // UTC
    private readonly Label _line = new() { AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 0, 0, 6) };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private int _shown = -1;
    private bool _saidTen;
    private bool _ended;

    /// <summary>The time ran past the end by more than this: the PC slept, or the clock was changed. Then nothing happens.</summary>
    internal static readonly TimeSpan Overdue = TimeSpan.FromSeconds(5);

    public CountdownForm(Shell shell, WhenDone action, string why, string? note, int seconds, TimeProvider? clock = null)
    {
        _action = action;
        _clock = clock ?? TimeProvider.System;
        _deadline = _clock.GetUtcNow().UtcDateTime.AddSeconds(seconds);
        UiKit.Dialog(this, Title(seconds));
        Icon = shell.AppIcon;

        var grid = UiKit.Grid(0, 100);
        var icon = new PictureBox
        {
            Image = Glyphs.Render(Glyphs.Clock, LogicalToDeviceUnits(36), Theme.Warning),
            SizeMode = PictureBoxSizeMode.CenterImage,
            Size = new Size(LogicalToDeviceUnits(48), LogicalToDeviceUnits(48)),
            Margin = new Padding(0, 0, 12, 0),
        }.Picture("Warning");
        var heading = new Label
        {
            Text = why, UseMnemonic = false, AutoSize = true, MaximumSize = new Size(this.Em(400), 0),
            Font = new Font(Font.FontFamily, 11f * UiKit.TextScale, FontStyle.Bold),
        };
        _line.MaximumSize = new Size(this.Em(400), 0);
        grid.Controls.Add(icon, 0, 0);
        grid.SetRowSpan(icon, 3);
        grid.Controls.Add(heading, 1, 0);
        grid.Controls.Add(_line, 1, 1);
        var details = action switch
        {
            WhenDone.ShutDown => "Programs with unsaved work will ask before Windows closes them.",
            WhenDone.ExitApp => "Downloads that are paused stay in the list.",
            _ => "",
        };
        if (note is not null) details = $"{note} {details}".Trim();
        if (details.Length > 0)
        {
            var small = UiKit.Caption(details, muted: true, data: true);
            small.MaximumSize = new Size(this.Em(400), 0);
            grid.Controls.Add(small, 1, 2);
        }

        var now = UiKit.Button(action switch
        {
            WhenDone.ExitApp => "E&xit now", WhenDone.Sleep => "&Sleep now", WhenDone.Hibernate => "&Hibernate now", _ => "&Shut down now",
        }, (_, _) => Finish(confirmed: true));
        var cancel = UiKit.Button("Cancel", (_, _) => Finish(confirmed: false));
        var buttons = UiKit.ButtonRow(cancel, now);
        Controls.Add(grid);
        Controls.Add(buttons);
        MinimumSize = SizeFromClientSize(new Size(buttons.GetPreferredSize(Size.Empty).Width, 0));
        AcceptButton = cancel; // Enter cancels too
        CancelButton = cancel;
        ActiveControl = cancel;
        ShowLine(seconds);

        _timer.Tick += (_, _) => Step();
        _timer.Start();
        Shown += (_, _) =>
        {
            TopMost = true; // it must be seen: in a minute the PC is off
            Activate();
            System.Media.SystemSounds.Exclamation.Play();
            Announcer.Say($"{why} {_line.Text} Press Escape to cancel.", important: true);
        };
    }

    /// <summary>True when the time ran out or "now" was pressed; false when it was cancelled, closed, or the PC slept meanwhile.</summary>
    public bool Confirmed { get; private set; }

    /// <summary>Raised once, however the countdown ends, with <see cref="Confirmed"/>. (FormClosed is not raised for a window
    /// that was never shown, which is how the tests run it.)</summary>
    public event Action<bool>? Ended;

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        End(confirmed: false); // closed with the X, Alt+F4 or by the app exiting: nothing happens
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }

    private void End(bool confirmed)
    {
        if (_ended) return;
        _ended = true;
        Confirmed = confirmed;
        _timer.Stop();
        Ended?.Invoke(confirmed);
    }

    private string Verb => _action switch
    {
        WhenDone.ExitApp => "Download Speed Manager exits", WhenDone.Sleep => "This PC goes to sleep", WhenDone.Hibernate => "This PC hibernates", _ => "This PC shuts down",
    };

    private string Title(int seconds) => _action switch
    {
        WhenDone.ExitApp => "Exiting", WhenDone.Sleep => "Going to sleep", WhenDone.Hibernate => "Hibernating", _ => "Shutting down",
    } + $" in {Seconds(seconds)}";

    private static string Seconds(int seconds) => seconds == 1 ? "1 second" : $"{seconds} seconds";

    private void ShowLine(int seconds)
    {
        if (seconds == _shown) return;
        _shown = seconds;
        _line.Text = $"{Verb} in {Seconds(seconds)}.";
        Text = Title(seconds);
    }

    /// <summary>Four times a second; tests call it after moving their clock.</summary>
    internal void Step()
    {
        if (IsDisposed) return;
        var left = _deadline - _clock.GetUtcNow().UtcDateTime;
        if (left <= -Overdue)
        {
            Finish(confirmed: false); // the PC slept through the end of the countdown: whoever woke it finds it on
            return;
        }
        if (left <= TimeSpan.Zero)
        {
            Finish(confirmed: true);
            return;
        }
        var seconds = (int)Math.Ceiling(left.TotalSeconds);
        ShowLine(seconds);
        // Nothing is said second by second. Once more near the end, for someone who came back to the keyboard late.
        if (seconds <= 10 && !_saidTen)
        {
            _saidTen = true;
            Announcer.Say($"{Seconds(seconds)}. Press Escape to cancel.", important: true);
        }
    }

    private void Finish(bool confirmed)
    {
        End(confirmed);
        Close();
    }
}

/// <summary>One speed limit for part of the day: from, to, days, limit.</summary>
internal sealed class LimitRuleForm : Form
{
    private readonly TimeBox _from = new();
    private readonly TimeBox _to = new();
    private readonly DaysPicker _days = new();
    private readonly NumericUpDown _limit = new() { Minimum = 0, Maximum = 1_000_000, Increment = 64, Width = UiKit.Em(90) };
    private readonly Label _problem = UiKit.Caption("", data: true);

    public LimitRuleForm(Shell shell, LimitRule? rule)
    {
        UiKit.Dialog(this, rule is null ? "Add a speed limit" : "Edit the speed limit");
        Icon = shell.AppIcon;
        rule ??= new LimitRule { BytesPerSecond = 1024 * 1024 };
        var grid = UiKit.Grid(0, 100);
        grid.Controls.Add(UiKit.Caption("&From"), 0, 0);
        grid.Controls.Add(_from, 1, 0);
        grid.Controls.Add(UiKit.Caption("&To"), 0, 1);
        grid.Controls.Add(_to, 1, 1);
        grid.Controls.Add(UiKit.Caption("&Days"), 0, 2);
        grid.Controls.Add(_days.Choice, 1, 2);
        grid.Controls.Add(_days.List, 0, 3);
        grid.SetColumnSpan(_days.List, 2);
        grid.Controls.Add(UiKit.Caption("&Limit (KB/s, 0 = no limit)"), 0, 4);
        grid.Controls.Add(_limit, 1, 4);
        var note = UiKit.Caption("A limit that ends at or before the time it begins runs past midnight. The same time twice means the whole day.", muted: true, data: true);
        note.MaximumSize = new Size(this.Em(410), 0);
        grid.Controls.Add(note, 0, 5);
        grid.SetColumnSpan(note, 2);
        _problem.ForeColor = Theme.DangerText;
        _problem.Visible = false;
        grid.Controls.Add(_problem, 0, 6);
        grid.SetColumnSpan(_problem, 2);
        _from.Value = rule.From;
        _to.Value = rule.To;
        _days.Value = rule.Days;
        _limit.Value = Math.Clamp(rule.BytesPerSecond / 1024, 0, 1_000_000);

        var ok = UiKit.Button("OK", (_, _) => Accept());
        var cancel = UiKit.Button("Cancel", (_, _) => Close());
        Controls.Add(grid);
        Controls.Add(UiKit.ButtonRow(cancel, ok));
        AcceptButton = ok;
        CancelButton = cancel;
    }

    /// <summary>The rule, set when OK was pressed with times that can be read.</summary>
    public LimitRule? Result { get; private set; }

    private void Accept()
    {
        Control? field = null;
        string? problem = null;
        if (_from.Value is null) (field, problem) = (_from, "Type the time the limit begins, for example 09:00.");
        else if (_to.Value is null) (field, problem) = (_to, "Type the time the limit ends, for example 18:00.");
        else if (_days.Value == Days.None) (field, problem) = (_days.Choice, "Choose at least one day.");
        if (field is not null)
        {
            _problem.Text = problem;
            _problem.Visible = true;
            field.AccessibleDescription = problem; // read with the field the focus goes to
            field.Focus();
            Announcer.Say(problem!, important: true);
            return;
        }
        Result = new LimitRule { From = _from.Value!.Value, To = _to.Value!.Value, Days = _days.Value, BytesPerSecond = (long)_limit.Value * 1024 };
        DialogResult = DialogResult.OK;
        Close();
    }
}

/// <summary>"Start at": a time for one or more downloads to start by themselves.</summary>
internal sealed class StartAtForm : Form
{
    private readonly TimeBox _time = new();
    private readonly Label _day = UiKit.Caption("", muted: true, data: true);
    private readonly Func<DateTime> _now;

    public StartAtForm(Shell shell, IReadOnlyList<DownloadItem> items)
    {
        _now = () => shell.Queue.Now;
        UiKit.Dialog(this, items.Count == 1 ? $"Start {items[0].DisplayName} at" : $"Start {items.Count} downloads at");
        AccessibleName = Text; // as it is: a window's default name drops the "&" of a file name
        Icon = shell.AppIcon;
        var grid = UiKit.Grid(0, 100);
        grid.Controls.Add(UiKit.Caption("&Start at"), 0, 0);
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty }.Called("");
        row.Controls.AddRange([_time, _day]);
        grid.Controls.Add(row, 1, 0);
        var note = UiKit.Caption("The download stays paused until then. If the PC is asleep or the app isn't running at that time, it starts as soon as they are back.", muted: true, data: true);
        note.MaximumSize = new Size(this.Em(380), 0);
        grid.Controls.Add(note, 0, 1);
        grid.SetColumnSpan(note, 2);

        var current = items.Select(i => i.StartAt).FirstOrDefault(at => at is not null);
        _time.Value = current is { } at ? TimeOnly.FromDateTime(at) : new TimeOnly(1, 0);
        _time.TextChanged += (_, _) => ShowDay();
        ShowDay();

        var ok = UiKit.Button("OK", (_, _) =>
        {
            if (_time.Value is not { } time)
            {
                _time.Focus();
                Announcer.Say(_day.Text, important: true);
                return;
            }
            Result = Schedule.NextTime(time, _now());
            DialogResult = DialogResult.OK;
            Close();
        });
        var none = UiKit.Button("&No start time", (_, _) =>
        {
            Result = null;
            DialogResult = DialogResult.OK;
            Close();
        });
        none.Enabled = current is not null;
        var cancel = UiKit.Button("Cancel", (_, _) => Close());
        Controls.Add(grid);
        Controls.Add(UiKit.ButtonRow(cancel, ok, none));
        AcceptButton = ok;
        CancelButton = cancel;
    }

    /// <summary>With <see cref="Form.DialogResult"/> OK: the time to start at, or null to take the start time away.</summary>
    public DateTime? Result { get; private set; }

    private void ShowDay()
    {
        var now = _now();
        _day.Text = _time.Value is { } time
            ? Schedule.NextTime(time, now) is var at && at.Date == now.Date ? "today" : $"tomorrow, {at:M}"
            : "Type a time, for example 01:00.";
        _time.AccessibleDescription = _day.Text;
    }
}
