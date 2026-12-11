using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dsm.Platform;

public static class AppPaths
{
    public const string AppName = "Download Speed Manager";
    public const string AppId = "DownloadSpeedManager";

    /// <summary>Roaming data: settings and the download list.</summary>
    public static string DataDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppId);

    /// <summary>Machine-local data: browser integration manifests.</summary>
    public static string LocalDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppId);

    /// <summary>True when DSM_DATA_DIR gives this copy a private data folder (development and tests).
    /// Such a copy never writes the browser registration or the start-with-Windows entry.</summary>
    public static bool Isolated { get; set; }

    /// <summary>False in a copy with a test data folder: such a copy never sleeps, hibernates or shuts down the PC and never
    /// arms a timer that wakes it. It says where it would have. DSM_REAL_POWER=1 is for the one person who wants to see the
    /// real thing from a test copy.</summary>
    public static bool RealPower => !Isolated || Environment.GetEnvironmentVariable("DSM_REAL_POWER") == "1";

    /// <summary>The folders a DSM_DATA_DIR value asks for, or null when it is unset.</summary>
    public static (string DataDir, string LocalDir)? IsolatedFolders(string? dataDir) =>
        string.IsNullOrEmpty(dataDir) ? null : (dataDir, Path.Combine(dataDir, "local"));

    /// <summary>Apply DSM_DATA_DIR: keep every file of this copy, and nothing else, in that folder.</summary>
    public static void UseDataDir(string? dataDir)
    {
        if (IsolatedFolders(dataDir) is not { } folders) return;
        DataDir = folders.DataDir;
        LocalDir = folders.LocalDir;
        Isolated = true;
    }

    /// <summary>The version this exe was built as. Everything that shows or sends a version reads it here.</summary>
    public static Version Version { get; } = Normalize(typeof(AppPaths).Assembly.GetName().Version);

    /// <summary>"1.2.1": <see cref="Version"/> as people and servers see it.</summary>
    public static string VersionText => Version.ToString(3);

    private static Version Normalize(Version? v) => v is null ? new Version(0, 0, 0) : new Version(v.Major, v.Minor, Math.Max(0, v.Build));

    public static string ExecutablePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, AppId + ".exe");
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Single-line JSON for pipe and native-messaging messages.</summary>
    public static readonly JsonSerializerOptions Compact = new(Options) { WriteIndented = false };

    /// <summary>Write via a temporary file so a crash never leaves half a file behind.</summary>
    public static void WriteAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        File.Move(tmp, path, overwrite: true);
    }

    public static T? Read<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) : null; }
        catch { return null; }
    }
}
