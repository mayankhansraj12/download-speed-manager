using System.Windows.Forms.Automation;
using Dsm.Engine;

namespace Dsm.Ui;

/// <summary>What assistive technology is told about the windows: names and roles the controls don't have by themselves.</summary>
internal static class Accessible
{
    /// <summary>
    /// A layout panel has no text of its own, so Windows Forms names it after the label before it ("Yes", or a whole
    /// paragraph), and a screen reader says that name when focus moves into the panel. Give it a name that fits, or none.
    /// </summary>
    public static T Called<T>(this T control, string name) where T : Control
    {
        control.AccessibleName = name;
        return control;
    }

    /// <summary>A picture that says something ("Done", "Warning"): a graphic with that as its name.</summary>
    public static PictureBox Picture(this PictureBox picture, string name)
    {
        picture.AccessibleRole = AccessibleRole.Graphic;
        picture.AccessibleName = name;
        return picture;
    }

    /// <summary>"3 downloads", "1 download", "no downloads".</summary>
    public static string Count(int count) => count switch { 0 => "no downloads", 1 => "1 download", _ => $"{count} downloads" };

    /// <summary>What the segment map shows, in words.</summary>
    public static string Parts(SegmentState[] segments, long? size, long received, DownloadStatus status)
    {
        if (status == DownloadStatus.Completed) return "The whole file is downloaded.";
        if (size is not long total || total <= 0) return "The size of the file isn't known yet.";
        if (segments.Length == 0) return received > 0 ? "One part, in progress." : "Not started.";
        var finished = segments.Count(s => s.Received >= s.End - s.Start + 1);
        var started = segments.Count(s => s.Received > 0) - finished;
        var waiting = segments.Length - finished - started;
        return $"{segments.Length} parts: {finished} finished, {started} in progress, {waiting} not started.";
    }
}

/// <summary>
/// Says a short sentence through the screen reader (a UI Automation notification) without moving focus.
/// For the few things nobody would otherwise hear: a download finished or failed, an update, the result of a key press.
/// Never for progress.
/// </summary>
internal static class Announcer
{
    private static Control? _home;

    /// <summary>Tests and tools: receives every sentence, whether or not a screen reader is running.</summary>
    internal static Action<string, bool>? Heard;

    /// <summary>The window announcements come from while none of the app's windows is active.</summary>
    public static void Home(Control control) => _home = control;

    /// <summary>Call on the UI thread. <paramref name="important"/>: never dropped in favour of a later sentence.</summary>
    public static void Say(string text, bool important = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        Heard?.Invoke(text, important);
        var source = Form.ActiveForm ?? _home;
        if (source is null || source.IsDisposed || !source.IsHandleCreated) return;
        try
        {
            source.AccessibilityObject.RaiseAutomationNotification(
                important ? AutomationNotificationKind.Other : AutomationNotificationKind.ActionCompleted,
                important ? AutomationNotificationProcessing.ImportantAll : AutomationNotificationProcessing.MostRecent,
                text);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or NotSupportedException)
        {
            // No UI Automation on this system, or the window is going away: the sentence is simply not spoken.
        }
    }
}

/// <summary>
/// Collects events of one kind for a moment, so ten downloads that end together make one notice, not ten.
/// Used on the UI thread only.
/// </summary>
internal sealed class Digest(Action<IReadOnlyList<(string Name, string Detail)>> flush) : IDisposable
{
    private readonly List<(string Name, string Detail)> _items = [];
    private System.Windows.Forms.Timer? _timer;

    /// <summary>How long to wait for more of the same. Tests shorten it.</summary>
    internal static int QuietMs = 1500;

    public void Add(string name, string detail = "")
    {
        _items.Add((name, detail));
        if (_timer is null)
        {
            _timer = new System.Windows.Forms.Timer();
            _timer.Tick += (_, _) => Flush();
        }
        _timer.Stop(); // each arrival pushes the notice back
        _timer.Interval = QuietMs;
        _timer.Start();
    }

    private void Flush()
    {
        _timer?.Stop();
        if (_items.Count == 0) return;
        var items = _items.ToList();
        _items.Clear();
        flush(items);
    }

    /// <summary>"Download failed" + "report.pdf. The server answered 404." or "3 downloads failed" + "a.zip, b.zip, c.zip".</summary>
    public static (string Title, string Text) Summary(string one, string many, IReadOnlyList<(string Name, string Detail)> items) =>
        items.Count == 1
            ? (one, items[0].Detail.Length > 0 ? $"{items[0].Name}. {items[0].Detail}" : items[0].Name)
            : ($"{items.Count} {many}", string.Join(", ", items.Take(3).Select(i => i.Name)) + (items.Count > 3 ? $" and {items.Count - 3} more" : ""));

    public void Dispose() => _timer?.Dispose();
}
