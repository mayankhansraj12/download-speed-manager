using System.Text;

namespace Dsm.Engine;

/// <summary>
/// Looks for a checksum published next to a download's address: "name.iso.sha256", or a list such as SHA256SUMS in the
/// same folder. A handful of small requests, sent without the download's cookies or Authorization, after the transfer
/// has finished. What is found says the file arrived as the server has it; it is the server's word, not the user's.
/// </summary>
internal static class ChecksumFiles
{
    private const int MaxBytes = 1024 * 1024;   // a list for a whole folder of releases is a few hundred kilobytes at most

    /// <summary>Options → Save to; on by default. The test runner turns it off, as for the Mark of the Web.</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>Tests: settings can't turn the search on, so ordinary test downloads send no extra requests.</summary>
    internal static bool HeldOff;

    /// <summary>All the requests together may take this long.</summary>
    internal static TimeSpan Budget = TimeSpan.FromSeconds(4);

    // Where projects publish checksums by convention, the most specific first. Suffix: added to the file's own address.
    private static readonly (string Name, bool Suffix, string Algorithm)[] Places =
    [
        (".sha256", true, "sha256"), ("SHA256SUMS", false, "sha256"), ("checksums.txt", false, "sha256"),
        ("SHA256SUMS.txt", false, "sha256"), (".sha512", true, "sha512"),
    ];

    /// <summary>Programs, archives and disc images are published with checksums; pictures, films and documents are not.</summary>
    public static bool Worth(string fileName) => Categories.For(fileName) is "Software" or "Archives";

    /// <summary>The addresses to ask, in order, for a download's own address. Empty when the address names no file.</summary>
    internal static List<(Uri Address, bool OwnFile, string Algorithm)> Candidates(Uri address)
    {
        var path = address.AbsolutePath;
        var slash = path.LastIndexOf('/');
        if (slash < 0 || slash == path.Length - 1) return [];
        var folder = new UriBuilder(address) { Path = path[..(slash + 1)], Query = "", Fragment = "" }.Uri;
        var file = new UriBuilder(address) { Query = "", Fragment = "" }.Uri;
        return [.. Places.Select(p => (p.Suffix ? new Uri(file.AbsoluteUri + p.Name) : new Uri(folder, p.Name), p.Suffix, p.Algorithm))];
    }

    /// <summary>The checksum published for the file at <paramref name="address"/>, and where; null when none was found in time.
    /// <paramref name="names"/>: what the file may be called in a list (its name on the server, and the name it is saved under).</summary>
    public static async Task<(Checksum Sum, Uri Where)?> FindAsync(Uri address, IReadOnlyCollection<string> names,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var candidates = Candidates(address);
        if (candidates.Count == 0) return null;
        // The browser's name goes along; the sign-in and the page the download came from do not.
        var plain = headers.Where(h => h.Key.Equals("user-agent", StringComparison.OrdinalIgnoreCase)).ToDictionary(h => h.Key, h => h.Value);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Budget);
        var asked = candidates.Select(c => ReadAsync(c.Address, address, names, c.Algorithm, c.OwnFile, plain, budget.Token)).ToList();
        try
        {
            // All at once, on connections the transfer has just left; the first in the list that has an answer counts.
            foreach (var answer in asked)
                if (await answer is { } found) return found;
            return null;
        }
        finally
        {
            budget.Cancel(); // the rest are not waited for
            foreach (var answer in asked) _ = answer.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        }
    }

    private static async Task<(Checksum, Uri)?> ReadAsync(Uri place, Uri address, IReadOnlyCollection<string> names, string algorithm,
        bool ownFile, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        try
        {
            var (response, final) = await Http.GetAsync(place, headers, null, null, null, ct);
            using (response)
            {
                if ((int)response.StatusCode != 200) return null;
                if (address.Scheme == "https" && final.Scheme != "https") return null; // never a weaker channel than the file's own
                var type = response.Content.Headers.ContentType?.MediaType;
                if (string.Equals(type, "text/html", StringComparison.OrdinalIgnoreCase)) return null; // a "not found" page sent as 200
                if (response.Content.Headers.ContentLength > MaxBytes) return null;
                var bytes = new byte[MaxBytes + 1];
                var got = 0;
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                while (got < bytes.Length)
                {
                    var read = await stream.ReadAsync(bytes.AsMemory(got), ct);
                    if (read == 0) break;
                    got += read;
                }
                if (got > MaxBytes) return null;
                return Checksums.FromSumsFile(Decode(bytes.AsSpan(0, got)), names, algorithm, ownFile) is { } sum ? (sum, final) : null;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or UriFormatException)
        {
            return null; // not there, not reachable, too slow, or stopped: no checksum from this place
        }
    }

    /// <summary>UTF-8, or UTF-16 when the file starts with its byte order mark (PowerShell writes checksum lists that way).</summary>
    internal static string Decode(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE ? Encoding.Unicode.GetString(bytes[2..])
        : bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF ? Encoding.BigEndianUnicode.GetString(bytes[2..])
        : Encoding.UTF8.GetString(bytes);
}
