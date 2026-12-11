using System.Buffers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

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

    /// <summary>
    /// The checksum a checksum file gives for a download. Lines of sha256sum ("hex  name", "hex *name") and of the BSD tools
    /// ("SHA256 (name) = hex") count when they name the file; in a file that belongs to this download alone
    /// (<paramref name="ownFile"/>: "name.iso.sha256") a single checksum counts whatever name stands beside it.
    /// Null when the file isn't listed, or is listed with two different values.
    /// </summary>
    internal static Checksum? FromSumsFile(string text, IReadOnlyCollection<string> names, string algorithm, bool ownFile)
    {
        var length = Bytes(algorithm) * 2;
        var named = new HashSet<string>();
        var all = new HashSet<string>();
        // Not the empty lines, the comments, or a name written with escapes.
        var lines = text.Split('\n').Select(raw => raw.Trim('\r', ' ', '\t', '﻿')).Where(line => line.Length > 0 && line[0] is not ('#' or '\\'));
        foreach (var line in lines)
        {
            string hex, name;
            if (Tagged().Match(line) is { Success: true } tag)
            {
                if (Name(tag.Groups[1].Value) != algorithm) continue;
                (hex, name) = (tag.Groups[3].Value, tag.Groups[2].Value);
            }
            else
            {
                var gap = line.IndexOfAny([' ', '\t']);
                (hex, name) = gap < 0 ? (line, "") : (line[..gap], line[gap..].TrimStart(' ', '\t').TrimStart('*'));
            }
            if (hex.Length != length || !hex.All(Uri.IsHexDigit)) continue;
            hex = hex.ToLowerInvariant();
            all.Add(hex);
            var last = name.Replace('\\', '/').Split('/')[^1];
            if (names.Contains(last, StringComparer.Ordinal)) named.Add(hex);
        }
        if (named.Count == 1) return new Checksum(algorithm, named.First());
        return named.Count == 0 && ownFile && all.Count == 1 ? new Checksum(algorithm, all.First()) : null;
    }

    /// <summary>
    /// The checksum a reply's headers give for the whole file, or null. Repr-Digest and Digest describe the whole file also
    /// in a reply that carries one part of it; x-goog-hash too. Content-Digest and Content-MD5 describe what this reply
    /// carries, so they count only when that is the whole file (<paramref name="whole"/>).
    /// </summary>
    internal static Checksum? FromHeaders(HttpResponseMessage reply, bool whole)
    {
        var found = new List<Checksum>();
        void Take(string header)
        {
            foreach (var item in Values(reply, header).SelectMany(v => v.Split(',')))
            {
                var at = item.IndexOf('=');
                if (at <= 0 || Name(item[..at]) is not { } algorithm) continue; // crc32c, unixsum and the like
                if (FromBase64(algorithm, item[(at + 1)..].Trim().Trim(':', '"')) is { } sum) found.Add(sum);
            }
        }
        Take("Repr-Digest");
        Take("Digest");
        Take("x-goog-hash");
        if (whole)
        {
            Take("Content-Digest");
            foreach (var value in Values(reply, "Content-MD5"))
                if (FromBase64("md5", value.Trim()) is { } md5) found.Add(md5);
        }
        // SHA-256 first: it is the one shown and the fastest here; then the other strong ones; the old ones last.
        return found.OrderBy(s => Array.FindIndex(Known, k => k.Name == s.Algorithm)).FirstOrDefault();
    }

    private static IEnumerable<string> Values(HttpResponseMessage reply, string header) =>
        reply.Headers.TryGetValues(header, out var values) ? values
        : reply.Content.Headers.TryGetValues(header, out var content) ? content : [];

    /// <summary>The value an HTTP digest would have if it described nothing, or only these bytes: a server that misreads
    /// the Digest header describes its reply instead of the file.</summary>
    internal static string Of(string algorithm, ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(CryptographicOperations.HashData(Hash(algorithm), bytes)).ToLowerInvariant();
}

/// <summary>Hashes a file in one pass, a megabyte at a time, on the calling thread.</summary>
internal static class FileHasher
{
    private const int Block = 1024 * 1024;

    /// <summary>Tests: called before every attempt to open; may throw what a scanner holding the file would cause.</summary>
    internal static Action<string>? OpenFault;

    /// <summary>Tests: called after every block with the bytes read so far; may wait or throw.</summary>
    internal static Action<string, long>? AfterBlock;

    internal static int OpenTries = 8;
    internal static TimeSpan OpenWait = TimeSpan.FromMilliseconds(250);

    /// <summary>The hashes of the file, by algorithm, in lower-case hex. <paramref name="progress"/> gets (bytes read, length).</summary>
    public static Dictionary<string, string> Hash(string path, IReadOnlyCollection<string> algorithms, Action<long, long>? progress, CancellationToken ct)
    {
        using var file = Open(path, ct);
        var length = RandomAccess.GetLength(file);
        var hashers = algorithms.Distinct().ToDictionary(a => a, a => IncrementalHash.CreateHash(Checksums.Hash(a)));
        var buffer = ArrayPool<byte>.Shared.Rent(Block);
        try
        {
            long at = 0;
            progress?.Invoke(0, length);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var read = RandomAccess.Read(file, buffer.AsSpan(0, Block), at);
                if (read == 0) break;
                foreach (var hasher in hashers.Values) hasher.AppendData(buffer, 0, read);
                at += read;
                progress?.Invoke(at, length);
                AfterBlock?.Invoke(path, at);
            }
            if (at != length || RandomAccess.GetLength(file) != length) throw new IOException("The file changed while it was being checked.");
            return hashers.ToDictionary(h => h.Key, h => Convert.ToHexString(h.Value.GetHashAndReset()).ToLowerInvariant());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            foreach (var hasher in hashers.Values) hasher.Dispose();
        }
    }

    /// <summary>Open for reading while others may read, write, rename or delete. A file that is in use for a moment
    /// (error 32 or 33: a scanner looking at what was just written) is tried again for about two seconds.</summary>
    private static SafeFileHandle Open(string path, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                OpenFault?.Invoke(path);
                return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
            }
            catch (IOException ex) when (attempt < OpenTries && (ex.HResult & 0xFFFF) is 32 or 33)
            {
                if (ct.WaitHandle.WaitOne(OpenWait)) throw new OperationCanceledException(ct);
            }
        }
    }

    /// <summary>A file's size and time of last change: what tells whether it is still the file that was hashed.</summary>
    public static (long Size, DateTime WriteUtc)? Stamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
