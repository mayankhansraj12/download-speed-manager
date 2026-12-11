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
            DownloadStatus.Downloading => d.Verifying ? Verifying(d) : d.Checking ? "Checking the file…"
                : d.Networks is var networks and > 1 ? $"Downloading, {networks} networks" : "Downloading",
            DownloadStatus.Paused => d.StartAt is { } at ? $"Starts {Schedule.Describe(at, DateTime.Now)}" : "Paused", // only shown: no decision is made here
            DownloadStatus.Completed => d.Verifying ? Verifying(d) : d.Verify switch
            {
                VerifyState.Verified => Vouched(d) ? "Complete, verified" : "Complete, intact",
                VerifyState.Mismatch => "Checksum doesn't match",
                _ => d.Expected is null ? "Complete" : "Complete, not verified",
            },
            DownloadStatus.Error => "Error",
            DownloadStatus.Cancelled => "Cancelled",
            _ => d.Status.ToString(),
        },
    };

    /// <summary>"Wi-Fi 3.10 MB/s, Ethernet 3 1.20 MB/s (metered, 180 MB)": the networks a download uses. Empty with one.</summary>
    public static string Networks(IEnumerable<LaneInfo> lanes)
    {
        var used = lanes.Where(l => l.Own || l.State == LaneState.Active).ToList();
        return used.Count < 2 ? "" : string.Join(", ", used.Select(l =>
            $"{l.Name} {Speed(l.Speed, "0 B/s")}{(l.Metered ? $" (metered, {Bytes(l.Bytes)})" : "")}"));
    }

    /// <summary>A reason as a sentence of its own: a capital, a full stop. "" for none.</summary>
    public static string Sentence(string? text)
    {
        var trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0) return "";
        trimmed = char.ToUpperInvariant(trimmed[0]) + trimmed[1..];
        return trimmed.EndsWith('.') || trimmed.EndsWith('?') || trimmed.EndsWith('!') ? trimmed : trimmed + ".";
    }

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

    /// <summary>"Verifying… 42%", or "Looking for a checksum…" while a published one is searched for.</summary>
    public static string Verifying(DownloadItem d) =>
        d.LookingForChecksum ? "Looking for a checksum…" : d.VerifyFraction is double done ? $"Verifying… {done * 100:0}%" : "Verifying…";

    /// <summary>What is known about a file and its checksum, as a sentence that says whose checksum it is. "" when none is expected.</summary>
    public static string Checksum(DownloadItem d)
    {
        if (d.Expected is not { } expected) return "";
        var whose = d.ExpectedFrom switch
        {
            ChecksumFrom.You => $"the {expected.Label} you gave",
            ChecksumFrom.Site => $"the {expected.Label} that {d.ExpectedWhere} gave for it",
            ChecksumFrom.Server => $"the {expected.Label} its server sent with it",
            _ => $"the {expected.Label} published next to it ({FileOf(d.ExpectedWhere)})",
        };
        var old = expected.Legacy ? $" {expected.Label} is an old kind of checksum: a match shows the file arrived undamaged, not that nobody replaced it on purpose." : "";
        return d.Verify switch
        {
            VerifyState.Verified => $"{(Vouched(d) ? "Verified" : "Intact")}: the file matches {whose}.{old}",
            VerifyState.Mismatch => $"The file does not match {whose}. It may be damaged or incomplete, or it is a different file.",
            VerifyState.Unknown => $"Not checked against {whose}. {d.VerifyNote}".TrimEnd(),
            _ => d.Status == DownloadStatus.Completed ? $"Not checked yet against {whose}. {d.VerifyNote}".TrimEnd()
                : $"It will be checked against {whose} when it has finished.",
        };
    }

    /// <summary>"Verified" is kept for a strong checksum that came from somewhere else than the server that sent the file:
    /// from the user, or from the link's own site when it sent the download on to a mirror. Everything else that matches
    /// is "intact": the file arrived as its server has it.</summary>
    public static bool Vouched(DownloadItem d) =>
        d.Expected is { Legacy: false } && d.ExpectedFrom is ChecksumFrom.You or ChecksumFrom.Site && d.Verify == VerifyState.Verified;

    /// <summary>"SHA256SUMS on example.org" for a checksum file's address.</summary>
    private static string FileOf(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) ? $"{Uri.UnescapeDataString(uri.Segments[^1])} on {uri.Host}" : "a checksum file";

    public static string Date(DateTime? date) => date?.ToString("g") ?? "";

    /// <summary>"Limit 1 MB/s until 18:00 (schedule)" or "No limit until 07:00 (schedule)": the scheduled limit in force.</summary>
    public static string ScheduledLimit(DownloadQueue queue)
    {
        var now = queue.Now;
        var until = Schedule.LimitChange(queue.Settings.Schedule.Limits, now) is { } change ? $" until {Schedule.Describe(change, now)}" : "";
        return (queue.SpeedLimit > 0 ? $"Limit {Limit(queue.SpeedLimit)}" : "No limit") + until + " (schedule)";
    }
}
