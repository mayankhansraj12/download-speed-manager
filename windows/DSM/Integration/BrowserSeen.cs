using System.Text.RegularExpressions;
using Dsm.Platform;

namespace Dsm.Integration;

/// <summary>The last time a browser's extension reached the native host, and what it said then.</summary>
internal sealed record BrowserSeenInfo(DateTime At, bool? Enabled, string? Extension);

/// <summary>
/// One small file per browser, written by the native host on every ping, so Options can say whether the
/// extension really talks to the app. Nothing here leaves the PC: a time, a switch state and a version.
/// </summary>
internal static partial class BrowserSeen
{
    /// <summary>Every name a record can have. "Other" covers browsers that don't say which they are.</summary>
    public static readonly string[] Names = ["Chrome", "Edge", "Brave", "Firefox", "Other"];

    private static readonly TimeSpan RewriteAfter = TimeSpan.FromSeconds(60);

    /// <summary>Tests point this at a temporary folder.</summary>
    public static string? FolderOverride { get; set; }

    private static string Folder => FolderOverride ?? Path.Combine(AppPaths.LocalDir, "native-messaging");

    [GeneratedRegex(@"^\d+(\.\d+){0,3}$")]
    private static partial Regex VersionPattern();

    /// <summary>One of <see cref="Names"/>, ignoring case. Anything else is "Other".</summary>
    public static string Normalize(string? browser) =>
        Names.FirstOrDefault(n => string.Equals(n, browser?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "Other";

    // Built from the normalised name, never from the input, so a message can't choose the path.
    private static string PathFor(string? browser) => Path.Combine(Folder, $"seen-{Normalize(browser).ToLowerInvariant()}.json");

    /// <summary>Remember a ping. Never throws: a ping must not fail because of this file.</summary>
    public static void Record(string? browser, bool? enabled, string? extension, DateTime utcNow)
    {
        try
        {
            var version = extension is not null && VersionPattern().IsMatch(extension) ? extension : null;
            var path = PathFor(browser);
            if (Read(browser) is { } stored && utcNow - stored.At < RewriteAfter && stored.Enabled == enabled && stored.Extension == version)
                return; // nothing new to say
            Json.WriteAtomic(path, new BrowserSeenInfo(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), enabled, version));
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "Recording a visit from the browser extension");
        }
    }

    /// <summary>The stored record, or null. A time in the future is read as now.</summary>
    public static BrowserSeenInfo? Read(string? browser)
    {
        try
        {
            if (Json.Read<BrowserSeenInfo>(PathFor(browser)) is not { } info) return null;
            var at = info.At.Kind == DateTimeKind.Local ? info.At.ToUniversalTime() : DateTime.SpecifyKind(info.At, DateTimeKind.Utc);
            var now = DateTime.UtcNow;
            return info with { At = at > now ? now : at };
        }
        catch
        {
            return null;
        }
    }
}
