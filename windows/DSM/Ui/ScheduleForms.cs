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
