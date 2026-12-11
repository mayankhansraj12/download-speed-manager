using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Dsm.Engine;

/// <summary>What a file should hash to: the algorithm ("sha256") and the value in lower-case hex.</summary>
public sealed record Checksum(string Algorithm, string Hex)
{
    /// <summary>MD5 and SHA-1: a match shows the file arrived undamaged. It can't show that nobody made a second file with
    /// the same value on purpose.</summary>
    public bool Legacy => Algorithm is "md5" or "sha1";

    public string Label => Checksums.Label(Algorithm);

    public override string ToString() => $"{Algorithm}:{Hex}";
}

/// <summary>Who said what a file should hash to, most trusted first. A later one never replaces an earlier one.</summary>
public enum ChecksumFrom
{
    You,     // typed, pasted, or given on the command line
    Site,    // the download's own site said it while sending the download on to another server
    Server,  // the server that sent the file said it in its reply
    File,    // a checksum file found next to the download's address
}

/// <summary>What the check of a finished file found.</summary>
public enum VerifyState { None, Verified, Mismatch, Unknown }

public static partial class Checksums
{
    private static readonly (string Name, int Bytes, HashAlgorithmName Hash, string Label)[] Known =
    [
        ("sha256", 32, HashAlgorithmName.SHA256, "SHA-256"), ("sha512", 64, HashAlgorithmName.SHA512, "SHA-512"),
        ("sha384", 48, HashAlgorithmName.SHA384, "SHA-384"), ("sha1", 20, HashAlgorithmName.SHA1, "SHA-1"),
        ("md5", 16, HashAlgorithmName.MD5, "MD5"),
    ];

    public const string Supported = "SHA-256, SHA-512, SHA-384, SHA-1 and MD5";

    public static string Label(string algorithm) => Known.FirstOrDefault(k => k.Name == algorithm).Label ?? algorithm.ToUpperInvariant();

    internal static HashAlgorithmName Hash(string algorithm) => Known.First(k => k.Name == algorithm).Hash;

    internal static int Bytes(string algorithm) => Known.First(k => k.Name == algorithm).Bytes;

    /// <summary>"SHA-256", "sha2-256", "SHA256" give "sha256"; "SHA" gives "sha1", as in the Digest header. Null when unknown.</summary>
    internal static string? Name(string token)
    {
        var name = token.Trim().ToLowerInvariant().Replace("-", "").Replace("_", "");
        if (name == "sha") return "sha1";
        if (name.StartsWith("sha2", StringComparison.Ordinal) && name.Length > 6) name = "sha" + name[4..];
        return Known.Any(k => k.Name == name) ? name : null;
    }

    /// <summary>The form a checksum is saved in ("sha256:9f86…"), read back. Null for anything else.</summary>
    internal static Checksum? FromSaved(string? saved) =>
        saved?.Split(':') is [var algorithm, var hex] && Known.Any(k => k.Name == algorithm && k.Bytes * 2 == hex.Length) && hex.All(IsLowerHex)
            ? new Checksum(algorithm, hex) : null;

    private static bool IsLowerHex(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'f';

    /// <summary>
    /// Read a checksum the way people copy one: plain hex ("9f86d0…"), with its kind ("sha256:9f86…", "SHA-256=9f86…"),
    /// a line of a checksum file ("9f86…  name.iso", "SHA256 (name.iso) = 9f86…"), hex in pairs ("9f 86 d0 …"), base64
    /// with its kind ("sha256-n4bQ…=", "sha-256=:n4bQ…=:"), or several lines of which one is a checksum (certutil's output).
    /// Null when the text is none of these; <paramref name="problem"/> then says why, and is null for empty text.
    /// </summary>
    public static Checksum? Parse(string? text, out string? problem)
    {
        problem = null;
        var lines = (text ?? "").Split('\n').Select(l => l.Trim().Trim('"', '\'', '`').Trim()).Where(l => l.Length > 0).Take(8).ToList();
        if (lines.Count == 0) return null;
        string? firstProblem = null;
        var found = new List<Checksum>();
        foreach (var line in lines)
        {
            if (ParseLine(line, out var why) is { } sum) found.Add(sum);
            else firstProblem ??= why;
        }
        var distinct = found.Distinct().ToList();
        if (distinct.Count == 1) return distinct[0];
        problem = distinct.Count > 1 ? "That is more than one checksum. Paste the one for this file." : firstProblem ?? NotOne;
        return null;
    }

    private const string NotOne = $"That isn't a checksum this app can read. It reads {Supported}, as the letters and digits a website shows.";

    private static Checksum? ParseLine(string s, out string? problem)
    {
        problem = NotOne;
        if (s.Length > 512) return null;
        string? algorithm = null;
        if (Tagged().Match(s) is { Success: true } tag)
        {
            if (Name(tag.Groups[1].Value) is not { } tagged) return Unsupported(tag.Groups[1].Value, out problem);
            (algorithm, s) = (tagged, tag.Groups[3].Value);
        }
        else if (Prefixed().Match(s) is { Success: true } prefix)
        {
            var kind = prefix.Groups[1].Value;
            if (Name(kind) is { } named) (algorithm, s) = (named, prefix.Groups[2].Value.Trim());
            else if (kind.Length >= 3 && !kind.All(Uri.IsHexDigit) && Value().IsMatch(prefix.Groups[2].Value)) return Unsupported(kind, out problem);
        }
        s = s.Trim(':'); // an HTTP digest's value stands between colons
        var word = Paired().IsMatch(s) ? s.Replace(" ", "").Replace(":", "") : s.Split([' ', '\t'], 2)[0];
        if (word.Length > 0 && word.All(Uri.IsHexDigit))
        {
            algorithm ??= Known.FirstOrDefault(k => k.Bytes * 2 == word.Length).Name;
            if (algorithm is not null && Bytes(algorithm) * 2 == word.Length) return new Checksum(algorithm, word.ToLowerInvariant());
            var (label, length) = algorithm is null ? ("SHA-256", 64) : (Label(algorithm), Bytes(algorithm) * 2);
            problem = $"{label} checksums have {length} letters and digits; this has {word.Length}. Copy all of it.";
            return null;
        }
        if (algorithm is not null && FromBase64(algorithm, word) is { } decoded) return decoded;
        return null;
    }

    private static Checksum? Unsupported(string kind, out string? problem)
    {
        problem = $"This app can't check {kind} checksums. It checks {Supported}.";
        return null;
    }

    internal static Checksum? FromBase64(string algorithm, string value)
    {
        var bytes = new byte[Bytes(algorithm)];
        return value.Length <= 100 && Convert.TryFromBase64String(value, bytes, out var written) && written == bytes.Length
            ? new Checksum(algorithm, Convert.ToHexString(bytes).ToLowerInvariant()) : null;
    }

    [GeneratedRegex(@"^([A-Za-z0-9-]+)\s*\((.+)\)\s*=\s*([0-9A-Fa-f]+)$")]
    private static partial Regex Tagged();     // SHA256 (name) = hex

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9_]*(?:-[0-9]+)?)\s*[:=-]\s*(\S.*)$")]
    private static partial Regex Prefixed();   // sha256:hex, SHA-256=hex, sha256-base64, sha-256=:base64:

    [GeneratedRegex(@"^:?[0-9A-Za-z+/=]{16,}:?$")]
    private static partial Regex Value();      // what follows the name of a kind this app doesn't know

    [GeneratedRegex(@"^[0-9A-Fa-f]{2}(?:[ :][0-9A-Fa-f]{2}){15,}$")]
    private static partial Regex Paired();     // 9f 86 d0 …, or 9F:86:D0:…
}
