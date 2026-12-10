using System.Text;

namespace Dsm.Engine;

/// <summary>What a file name says about the file: nothing special, a program, or a program posing as another type.</summary>
public enum NameRisk { None, Program, Disguised }

/// <summary>
/// File names from servers, links and the user. The rules match sanitizeFileName in src/engine/http-client.js;
/// test/file-names.json holds the cases both engines must agree on.
/// </summary>
public static partial class Http
{
    public const int MaxNameLength = 200;

    private enum NameChar { Keep, Drop, Space, Replace }

    private static NameChar Classify(int c) => c switch
    {
        < 0x20 or (>= 0x7F and <= 0x9F) => NameChar.Replace,                              // control characters
        '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' => NameChar.Replace, // not allowed on Windows
        >= 0xD800 and <= 0xDFFF => NameChar.Replace,                                      // half of a surrogate pair
        ' ' or 0xA0 or 0x1680 or (>= 0x2000 and <= 0x200A) or 0x202F or 0x205F or 0x3000 => NameChar.Space,
        0xAD or 0x34F or 0x61C or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or (>= 0x180B and <= 0x180F)
            or (>= 0x200B and <= 0x200F) or (>= 0x2028 and <= 0x202E) or (>= 0x2060 and <= 0x206F)
            or 0x2800 or 0x3164 or 0xFEFF or 0xFFA0 or (>= 0xFFF9 and <= 0xFFFB) or (>= 0xFDD0 and <= 0xFDEF)
            or (>= 0x1BCA0 and <= 0x1BCA3) or (>= 0x1D173 and <= 0x1D17A) or (>= 0xE0000 and <= 0xE007F) => NameChar.Drop,
        _ when (c & 0xFFFE) == 0xFFFE => NameChar.Drop,                                    // non-characters
        _ => NameChar.Keep,
    };

    public static string FileNameFrom(HttpResponseMessage response, Uri uri)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        var name = (disposition?.FileNameStar ?? disposition?.FileName)?.Trim('"', ' ');
        if (string.IsNullOrWhiteSpace(name)) name = FileNameFromUrl(uri);
        return Sanitize(name);
    }

    public static string FileNameFromUrl(Uri uri)
    {
        var last = uri.Segments.LastOrDefault()?.TrimEnd('/') ?? "";
        try { return Uri.UnescapeDataString(last); } catch (UriFormatException) { return last; }
    }

    /// <summary>Make a name safe for Windows file systems and honest on screen.</summary>
    public static string Sanitize(string? name)
    {
        var text = name ?? "";
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            int c = text[i];
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                c = char.ConvertToUtf32(text[i], text[++i]);
            switch (Classify(c))
            {
                case NameChar.Drop:
                    break;
                case NameChar.Space: // runs of any kind of space become one; none at the start
                    if (builder.Length > 0 && builder[^1] != ' ') builder.Append(' ');
                    break;
                case NameChar.Replace:
                    builder.Append('_');
                    break;
                default:
                    builder.Append(char.ConvertFromUtf32(c));
                    break;
            }
        }
        var clean = builder.ToString().TrimEnd(' ', '.');
        if (clean.Length == 0) clean = "download";
        if (IsReservedName(clean)) clean = "_" + clean;
        return Fit(clean, MaxNameLength);
    }

    /// <summary>Names Windows keeps for devices and for its own folder files.</summary>
    public static bool IsReservedName(string name)
    {
        var dot = name.IndexOf('.');
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ').ToLowerInvariant();
        if (stem is "con" or "prn" or "aux" or "nul" or "conin$" or "conout$" or "clock$") return true;
        if (stem.Length == 4 && (stem.StartsWith("com", StringComparison.Ordinal) || stem.StartsWith("lpt", StringComparison.Ordinal))
            && (char.IsAsciiDigit(stem[3]) || stem[3] is (char)0xB9 or (char)0xB2 or (char)0xB3)) return true;
        return name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || name.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Shorten to <paramref name="max"/> UTF-16 units, keeping the extension and whole characters.</summary>
    public static string Fit(string name, int max)
    {
        if (name.Length <= max) return name;
        var dot = name.LastIndexOf('.');
        var ext = dot > 0 && name.Length - dot <= 16 ? name[dot..] : "";
        var keep = Math.Min(name.Length - ext.Length, Math.Max(0, max - ext.Length));
        if (keep > 0 && char.IsHighSurrogate(name[keep - 1])) keep--; // never leave half a pair
        var stem = name[..keep].TrimEnd(' ', '.');
        return (stem.Length == 0 ? "download" : stem) + ext;
    }

    /// <summary>Shorten a name so "folder\name (999).ext.part.dsm.tmp" stays within 259 characters where it can.</summary>
    public static string FitToFolder(string folder, string name)
    {
        var prefix = Path.Combine(Path.GetFullPath(folder), "x").Length - 1;
        var room = 259 - prefix - " (999)".Length - ".part.dsm.tmp".Length;
        return Fit(name, Math.Clamp(room, 32, MaxNameLength));
    }

    // Types that run code when opened, and the types a name might pose as. Keep both lists equal to
    // PROGRAMS and DECOYS in src/engine/http-client.js; the Node.js tests compare them.
    private static readonly HashSet<string> Programs =
    [
        .. ("exe com scr pif cpl msi msp msix msixbundle appx appxbundle appinstaller bat cmd ps1 psm1 vbs vbe js jse wsf wsh hta " +
            "jar lnk url scf reg msc inf dll chm application docm dotm xlsm xltm xlam pptm ppam").Split(' '),
    ];

    private static readonly HashSet<string> Decoys =
    [
        .. ("mp4 mkv avi mov wmv flv webm m4v mpg mpeg 3gp ts m2ts vob mp3 flac wav aac m4a ogg opus wma aiff " +
            "pdf doc docx xls xlsx ppt pptx txt rtf odt ods odp epub csv zip rar 7z tar gz tgz bz2 xz zst iso cab " +
            "jpg jpeg png gif webp bmp tif tiff svg heic psd").Split(' '),
    ];

    /// <summary>"exe" for "Setup.EXE"; "" when there is no dot.</summary>
    public static string ExtensionOf(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot < 0 ? "" : name[(dot + 1)..].Trim().ToLowerInvariant();
    }

    public static NameRisk RiskOf(string name) => RiskOf(name, out _, out _);

    /// <summary>Program: the type runs code when opened. Disguised: the name also poses as another type.</summary>
    public static NameRisk RiskOf(string name, out string type, out string looksLike)
    {
        type = ExtensionOf(name);
        looksLike = "";
        if (!Programs.Contains(type)) return NameRisk.None;
        looksLike = ExtensionOf(name[..name.LastIndexOf('.')].TrimEnd(' ', '.'));
        return Decoys.Contains(looksLike) ? NameRisk.Disguised : NameRisk.Program;
    }

    /// <summary>One sentence for the user, or null when there is nothing to say.</summary>
    public static string? DescribeRisk(string name) => RiskOf(name, out var type, out var looksLike) switch
    {
        NameRisk.Program => $"This file is a program (.{type}). Open it only if you trust where it came from.",
        NameRisk.Disguised => $"The name looks like a .{looksLike} file, but this is a program (.{type}).",
        _ => null,
    };
}
