using Dsm.Engine;

namespace Dsm.Ui;

internal static class Format
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    /// <summary>
    /// Three significant digits with zeros kept ("6.00 MB", "6.03 MB", "10.0 MB", "100 MB"), so the text keeps
    /// its width while the number changes. The decimals are chosen after rounding, and a value that rounds
    /// to 1024 moves to the next unit, so "10.00 KB", "100.0 MB" and "1024 KB" can't appear.
    /// </summary>
    public static string Bytes(long? bytes)
    {
        if (bytes is not long value) return "Unknown";
        if (value < 1024) return $"{Math.Max(0, value)} B";
        double size = value;
        var unit = 0;
        while (true)
        {
            size /= 1024;
            unit++;
            var decimals = size < 9.995 ? 2 : size < 99.95 ? 1 : 0;
            var rounded = Math.Round(size, decimals, MidpointRounding.AwayFromZero);
            if (rounded < 1024 || unit == Units.Length - 1)
                return rounded.ToString(decimals == 2 ? "0.00" : decimals == 1 ? "0.0" : "0") + " " + Units[unit];
        }
    }

    /// <summary>A live speed. <paramref name="idle"/> is shown below 1 B/s.</summary>
    public static string Speed(double bytesPerSecond, string idle = "") =>
        bytesPerSecond < 1 ? idle : Bytes((long)bytesPerSecond) + "/s";

    /// <summary>A limit the user chose, in its short form: "1 MB/s", "1.5 MB/s", "256 KB/s".</summary>
    public static string Limit(long bytesPerSecond)
    {
        double size = Math.Max(0, bytesPerSecond);
        var unit = 0;
        while (size >= 1024 && unit < Units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return unit == 0 ? $"{size:0} B/s" : $"{size:0.##} {Units[unit]}/s";
    }

    public static string Eta(double? seconds)
    {
        if (seconds is not double s || double.IsInfinity(s)) return "";
        var t = TimeSpan.FromSeconds(Math.Ceiling(s));
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} h {t.Minutes:00} min";
        if (t.TotalMinutes >= 1) return $"{t.Minutes} min {t.Seconds:00} s";
        return $"{t.Seconds} s";
    }

    /// <summary>"42.0%", or "" when unknown. A cancelled download has no progress to show.</summary>
    public static string Percent(DownloadItem d) =>
        d.Status != DownloadStatus.Cancelled && d.Fraction is double f ? $"{f * 100:0.0}%" : "";

    public static string Status(DownloadItem d) => d.Waiting switch
    {
        WaitReason.Network => "Waiting for the network…",
        WaitReason.Server => "Waiting for the server…",
        _ => d.Status switch
        {
            DownloadStatus.Queued => "Queued",
            DownloadStatus.Connecting => "Connecting…",
            DownloadStatus.Downloading => d.Checking ? "Checking the file…" : "Downloading",
            DownloadStatus.Paused => d.StartAt is { } at ? $"Starts {Schedule.Describe(at, DateTime.Now)}" : "Paused", // only shown: no decision is made here
            DownloadStatus.Completed => "Complete",
            DownloadStatus.Error => "Error",
            DownloadStatus.Cancelled => "Cancelled",
            _ => d.Status.ToString(),
        },
    };

    /// <summary>"Waiting for the network", "Waiting for the server", or both, for running downloads that all wait.</summary>
    public static string Waiting(IEnumerable<DownloadItem> waiting)
    {
        var reasons = waiting.Select(d => d.Waiting).Where(w => w != WaitReason.None).Distinct().ToList();
        return reasons.Count == 1 && reasons[0] == WaitReason.Server ? "Waiting for the server"
            : reasons.Count == 1 ? "Waiting for the network"
            : "Waiting for the network or the server";
    }

    /// <summary>What to do about a download whose address stopped giving the file, when its error doesn't already say.</summary>
    public static string Advice(DownloadItem d) =>
        d is { Status: DownloadStatus.Error, LinkExpired: true } && d.Error?.Contains("Refresh the address", StringComparison.Ordinal) != true
            ? "The link may have expired. Refresh the address to carry on with a new one." : "";

    public static string Date(DateTime? date) => date?.ToString("g") ?? "";

    /// <summary>"Limit 1 MB/s until 18:00 (schedule)" or "No limit until 07:00 (schedule)": the scheduled limit in force.</summary>
    public static string ScheduledLimit(DownloadQueue queue)
    {
        var now = queue.Now;
        var until = Schedule.LimitChange(queue.Settings.Schedule.Limits, now) is { } change ? $" until {Schedule.Describe(change, now)}" : "";
        return (queue.SpeedLimit > 0 ? $"Limit {Limit(queue.SpeedLimit)}" : "No limit") + until + " (schedule)";
    }
}
