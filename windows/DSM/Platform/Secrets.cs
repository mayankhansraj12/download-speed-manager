using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Dsm.Platform;

/// <summary>Cookies and Authorization headers at rest: encrypted for the current Windows account (DPAPI).</summary>
public static class Secrets
{
    private const string Prefix = "dpapi:";
    private static readonly string[] Names = ["cookie", "authorization"];

    /// <summary>Tests only: stands in for ProtectedData.Protect, to act out a Windows that can't encrypt.</summary>
    internal static Func<byte[], byte[], byte[]>? ProtectOverride;

    public static bool IsSecret(string header) => Names.Contains(header, StringComparer.OrdinalIgnoreCase);

    /// <summary>Ties the result to the site it is for: moved to another download's record, it can't be read.</summary>
    private static byte[] Entropy(string url)
    {
        var uri = new Uri(url);
        return Encoding.UTF8.GetBytes($"DownloadSpeedManager/secrets/v1\n{uri.Scheme}://{uri.Authority}");
    }

    /// <summary>The secret headers as one protected string. Null when there are none, or when Windows can't protect them.</summary>
    public static string? Protect(IReadOnlyDictionary<string, string> headers, string url)
    {
        var secret = headers.Where(h => IsSecret(h.Key)).ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value);
        if (secret.Count == 0) return null;
        try
        {
            var plain = JsonSerializer.SerializeToUtf8Bytes(secret);
            var entropy = Entropy(url);
            var blob = ProtectOverride is { } protect
                ? protect(plain, entropy)
                : ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser);
            return Prefix + Convert.ToBase64String(blob);
        }
        catch (Exception ex) when (ex is CryptographicException or UriFormatException)
        {
            ErrorLog.Write(ex, "Saving sign-in details"); // the exception names no header and no value
            return null;
        }
    }

    /// <summary>Null when the text was written by another Windows account or PC, for another site, or is damaged.</summary>
    public static Dictionary<string, string>? Unprotect(string? text, string url)
    {
        if (text is null || !text.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try
        {
            var plain = ProtectedData.Unprotect(Convert.FromBase64String(text[Prefix.Length..]), Entropy(url), DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or UriFormatException)
        {
            return null;
        }
    }
}
