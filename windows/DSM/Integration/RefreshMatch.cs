using Dsm.Engine;

namespace Dsm.Integration;

internal static partial class RefreshMatch
{
    /// <summary>How well a download that was handed over fits a download that could use a new address. 0: not at all.</summary>
    public static int Score(DownloadItem waiting, Uri found, string? name, long? size, bool windowOpen)
    {
        if (waiting.Status == DownloadStatus.Completed || !Uri.TryCreate(waiting.Url, UriKind.Absolute, out var old)) return 0;
        if (size is > 0 && waiting.Size is long known && size != known) return 0; // another size is another file
        var sameSize = size is > 0 && size == waiting.Size;
        var sameHost = Same(found.Host, old.Host);
        var first = waiting.FirstAddress is { } text && Uri.TryCreate(text, UriKind.Absolute, out var parsed) ? parsed : null;
        var asNow = sameHost && found.AbsolutePath == old.AbsolutePath;
        var asFirst = first is not null && Same(found.Host, first.Host) && found.AbsolutePath == first.AbsolutePath;
        var samePath = found.AbsolutePath.Length > 1 && (asNow || asFirst);
        var offered = Plain(string.IsNullOrWhiteSpace(name) ? Http.FileNameFromUrl(found) : name); // a link without a name: its last part
        var sameName = offered.Length > 0 && Names(waiting, old, first).Any(n => Same(n, offered));
        if (!windowOpen)
            return waiting is { Status: DownloadStatus.Error, LinkExpired: true } && sameHost && sameSize && (sameName || samePath) ? 8 : 0;
        return samePath || sameSize || sameName ? (samePath ? 4 : 0) + (sameSize ? 3 : 0) + (sameName ? 2 : 0) + (sameHost ? 1 : 0) : 0;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Names(DownloadItem d, Uri address, Uri? first) =>
        new[] { d.FileName, d.SuggestedName, Http.FileNameFromUrl(address), first is null ? null : Http.FileNameFromUrl(first) }
            .Select(Plain).Where(n => n.Length > 0);

    /// <summary>"Movie (1).mkv" and "movie.mkv" are one name: browsers and this app number a second copy.</summary>
    private static string Plain(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "" : Numbered().Replace(Http.Sanitize(name), "");

    [System.Text.RegularExpressions.GeneratedRegex(@" \(\d{1,3}\)(?=(\.[^.]*)?$)")]
    private static partial System.Text.RegularExpressions.Regex Numbered();
}
