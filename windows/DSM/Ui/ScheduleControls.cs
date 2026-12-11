using System.ComponentModel;
using System.Globalization;
using Dsm.Engine;

namespace Dsm.Ui;

/// <summary>
/// A time of day in one text field: "01:00", "1:30", "7", "0730", "13.30", "1:30 pm". One field is read as one thing by a
/// screen reader and takes the theme's colours, which Windows' own time picker does not in the dark theme.
/// Up and Down move the time by a quarter of an hour. What can't be read as a time leaves <see cref="Value"/> null.
/// </summary>
internal sealed class TimeBox : TextBox
{
    public TimeBox()
    {
        Width = UiKit.Em(72);
        MaxLength = 12;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] // WFO1000: a control's property must say how a designer saves it
    public TimeOnly? Value
    {
        get => Parse(Text);
        set => Text = value is { } time ? Show(time) : "";
    }

    /// <summary>The time as the user's Windows writes a short time ("01:00", "1:00 AM").</summary>
    public static string Show(TimeOnly time) => time.ToString("t", CultureInfo.CurrentCulture);

    internal static TimeOnly? Parse(string? text)
    {
        text = text?.Trim().Replace('.', ':') ?? "";
        if (text.Length == 0) return null;
        if (text.All(char.IsAsciiDigit))
        {
            // "7" and "07" are an hour; "730" and "0730" an hour and minutes.
            var (hour, minute) = text.Length <= 2 ? (int.Parse(text, CultureInfo.InvariantCulture), 0)
                : text.Length <= 4 ? (int.Parse(text[..^2], CultureInfo.InvariantCulture), int.Parse(text[^2..], CultureInfo.InvariantCulture))
                : (99, 0);
            return hour <= 23 && minute <= 59 ? new TimeOnly(hour, minute) : null;
        }
        return TimeOnly.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.None, out var local) ? Minutes(local)
            : TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var plain) ? Minutes(plain)
            : null;

        static TimeOnly Minutes(TimeOnly time) => new(time.Hour, time.Minute);
    }

    /// <summary>Leaving the field writes the time the way it was understood, so "7" visibly becomes "07:00".</summary>
    protected override void OnLeave(EventArgs e)
    {
        if (Value is { } time && Text != Show(time)) Text = Show(time);
        base.OnLeave(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Up or Keys.Down && e.Modifiers == Keys.None && Value is { } time)
        {
            Value = time.AddMinutes(e.KeyCode == Keys.Up ? 15 : -15);
            SelectAll();
            e.Handled = e.SuppressKeyPress = true;
        }
        base.OnKeyDown(e);
    }
}

/// <summary>
/// Which days: a list of the usual answers (<see cref="Choice"/>), and seven boxes for the rest (<see cref="List"/>: one
/// Tab stop, arrows and Space), shown only for "Chosen days". The window that uses it places the two controls.
/// </summary>
internal sealed class DaysPicker
{
    private static readonly (string Text, Days Days)[] Usual =
        [("Every day", Days.All), ("Monday to Friday", Days.Weekdays), ("Saturday and Sunday", Days.Weekend)];
    private readonly DayOfWeek[] _order;
    private readonly int _chosenIndex;
    private readonly int _onceIndex = -1;

    /// <summary>The list and the seven boxes, in the order of this culture's week, set to every day.</summary>
    /// <param name="once">Offer "Only once (the next time)" too.</param>
    public DaysPicker(bool once = false)
    {
        Choice.Items.AddRange([.. Usual.Select(u => u.Text)]);
        _chosenIndex = Choice.Items.Add("Chosen days");
        if (once) _onceIndex = Choice.Items.Add("Only once (the next time)");
        var first = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        _order = [.. Enumerable.Range(0, 7).Select(i => (DayOfWeek)(((int)first + i) % 7))];
        foreach (var day in _order) List.Items.Add(CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(day));
        List.BackColor = Theme.Window;
        List.ForeColor = Theme.Text;
        List.ColumnWidth = UiKit.Em(58);
        List.Size = new Size(List.ColumnWidth * 7 + UiKit.Em(16), List.ItemHeight + 4); // one row of seven
        Choice.SelectedIndexChanged += (_, _) =>
        {
            List.Visible = Choice.SelectedIndex == _chosenIndex;
            Changed?.Invoke(this, EventArgs.Empty);
        };
        // The box changes after this event, so tell the listeners a moment later.
        List.ItemCheck += (_, _) => { if (List.IsHandleCreated) List.BeginInvoke(() => Changed?.Invoke(this, EventArgs.Empty)); };
        Value = Days.All;
    }

    public event EventHandler? Changed;

    /// <summary>The list of answers. Its caption is a label of the window that uses it.</summary>
    public ComboBox Choice { get; } = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = UiKit.Em(190), AccessibleName = "Days" };

    /// <summary>The seven boxes.</summary>
    public CheckedListBox List { get; } = new()
    {
        CheckOnClick = true, MultiColumn = true, BorderStyle = BorderStyle.None, IntegralHeight = false, Visible = false,
        AccessibleName = "Chosen days", Margin = new Padding(0, 2, 0, 4),
    };

    public bool Enabled
    {
        set => Choice.Enabled = List.Enabled = value;
    }

    public bool Once
    {
        get => _onceIndex >= 0 && Choice.SelectedIndex == _onceIndex;
        set { if (value && _onceIndex >= 0) Choice.SelectedIndex = _onceIndex; }
    }

    /// <summary>The days chosen. <see cref="Days.None"/> when "Chosen days" has no box ticked; every day for "once".</summary>
    public Days Value
    {
        get
        {
            if (Choice.SelectedIndex >= 0 && Choice.SelectedIndex < Usual.Length) return Usual[Choice.SelectedIndex].Days;
            if (Once) return Days.All;
            var days = Days.None;
            for (var i = 0; i < _order.Length; i++)
                if (List.GetItemChecked(i)) days |= (Days)(1 << (int)_order[i]);
            return days;
        }
        set
        {
            for (var i = 0; i < _order.Length; i++) List.SetItemChecked(i, Schedule.On(value, _order[i]));
            var usual = Array.FindIndex(Usual, u => u.Days == value);
            Choice.SelectedIndex = usual >= 0 ? usual : _chosenIndex;
        }
    }
}
