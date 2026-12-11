using System.Runtime.InteropServices;

namespace Dsm.Ui;

/// <summary>Small helpers for code-built dialogs that size themselves (DPI-safe).</summary>
internal static partial class UiKit
{
    private static float? s_systemScale;

    /// <summary>
    /// How much larger than its 9 points the app's text is: 1 at Windows' default Text size, 1.5 at 150%. Windows' Text size
    /// setting arrives here: Windows Forms applies it to the default font by itself.
    /// </summary>
    public static float TextScale => Control.DefaultFont.SizeInPoints / 9f;

    /// <summary>
    /// Device pixels for something that holds text (a column, a row, a field): it grows with the screen's scale and with the
    /// text size. Icons, lines and gaps keep LogicalToDeviceUnits. Nothing changes at the default text size.
    /// </summary>
    public static int Em(this Control control, int logical) => control.LogicalToDeviceUnits((int)Math.Round(logical * TextScale));

    /// <summary>The same for a size set before there is a control to ask (a field initialiser): at the system's scale.</summary>
    public static int Em(int logical) => (int)Math.Round((int)Math.Round(logical * TextScale) * (s_systemScale ??= GetDpiForSystem() / 96f));

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForSystem();

    public static TableLayoutPanel Grid(params float[] columnPercents)
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = columnPercents.Length,
            Padding = new Padding(16, 14, 16, 6),
            AccessibleName = "", // a layout grid: without this it is named after the label before it
        };
        foreach (var percent in columnPercents)
            grid.ColumnStyles.Add(percent > 0 ? new ColumnStyle(SizeType.Percent, percent) : new ColumnStyle(SizeType.AutoSize));
        return grid;
    }

    /// <summary>
    /// A label. <paramref name="data"/>: the text is a name, an address, a size or an error, so an "&amp;" in it is shown as
    /// it is instead of marking an Alt shortcut.
    /// </summary>
    public static Label Caption(string text, bool muted = false, bool data = false) => new()
    {
        Text = text,
        UseMnemonic = !data,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(0, 7, 12, 7),
        ForeColor = muted ? Theme.Muted : Theme.Text,
    };

    /// <summary>A value that can be read, selected and copied but not changed: a text box without a frame, in the window's
    /// colours, that Tab reaches. A screen reader names it after the label before it.</summary>
    public static TextBox Field(int width) => new()
    {
        ReadOnly = true,
        BorderStyle = BorderStyle.None,
        BackColor = Theme.Window,
        ForeColor = Theme.Text,
        Width = width,
        Margin = new Padding(0, 7, 0, 7),
    };

    public static Button Button(string text, EventHandler? onClick = null)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(Em(92), Em(30)),
            Padding = new Padding(10, 1, 10, 1),
            Margin = new Padding(6, 0, 0, 0),
            UseVisualStyleBackColor = true,
        };
        if (onClick is not null) button.Click += onClick;
        return button;
    }

    public static FlowLayoutPanel ButtonRow(params Control[] buttons)
    {
        var row = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(12, 6, 16, 14),
        };
        row.Controls.AddRange(buttons);
        // The row is filled from the right, so the buttons arrive last-first; Tab goes the way they are read, left to right.
        for (var i = 0; i < buttons.Length; i++) buttons[i].TabIndex = buttons.Length - 1 - i;
        return row.Called("");
    }

    /// <summary>Common settings for a fixed-size, self-sizing dialog.</summary>
    public static void Dialog(Form form, string title)
    {
        form.Text = title;
        form.AutoScaleMode = AutoScaleMode.Font;
        form.FormBorderStyle = FormBorderStyle.FixedDialog;
        form.MaximizeBox = false;
        form.MinimizeBox = false;
        form.AutoSize = true;
        form.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        form.StartPosition = FormStartPosition.CenterScreen;
        // With a large Windows Text size a dialog could outgrow the screen: it stops at the screen's edge.
        form.MaximumSize = (Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen)?.WorkingArea.Size ?? Size.Empty;
        Theme.Apply(form);
        form.ShowInTaskbar = true;
    }
}
