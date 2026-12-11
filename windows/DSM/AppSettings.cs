using Dsm.Engine;
using Dsm.Platform;

namespace Dsm;

public sealed class AppSettings
{
    public string DownloadFolder { get; set; } = Native.DownloadsPath();
    public bool SortByCategory { get; set; } = true;
    public int DefaultConnections { get; set; } = 8;
    public int MaxConcurrent { get; set; } = 3;
    public long GlobalSpeedLimit { get; set; } // bytes per second, 0 = unlimited
    public bool PreferIPv4 { get; set; } = true;
    public bool UseOtherNetworks { get; set; }              // large downloads also use the networks in OtherNetworks
    public List<string> OtherNetworks { get; set; } = [];   // adapter ids, as Windows gives them
    public bool UseMeteredNetworks { get; set; }            // ... also the ones that cost money per megabyte
    public bool MarkDownloads { get; set; } = true; // Mark of the Web on finished files
    public bool FindChecksums { get; set; } = true; // look for a checksum published next to a program, archive or disc image
    public bool MonitorClipboard { get; set; } = true;
    public bool LaunchOnStartup { get; set; }
    public bool ShowProgressWindow { get; set; } = true;
    public bool ShowCompletionDialog { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool KeepAwake { get; set; } = true; // don't let the PC fall asleep by itself while downloads run
    public bool BrowserIntegration { get; set; } = true;
    public string Theme { get; set; } = "Dark"; // Dark, Light or System (follow Windows)
    public bool CheckForUpdates { get; set; } = true;
    public bool AutoInstallUpdates { get; set; } // install without asking when no downloads are running
    public int UpdateCheckHours { get; set; } = 6; // how often to check: 1, 6 or 24
    public DateTime? LastUpdateCheck { get; set; }

    /// <summary>Start and stop times, speed limits by time of day, and what to do afterwards.</summary>
    public ScheduleSettings Schedule { get => _schedule; set => _schedule = value ?? new(); } // "schedule": null in the file is an empty one
    private ScheduleSettings _schedule = new();

    /// <summary>
    /// No box in Options: "PerMonitorV2" makes text sharp on a second screen with another scale, and is still being tried
    /// (the windows are built for one scale). Anything else means "SystemAware", Microsoft's advice for Windows Forms.
    /// </summary>
    public string DpiMode { get; set; } = "SystemAware";

    /// <summary>The mode to start in, from <see cref="DpiMode"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public HighDpiMode StartDpiMode => string.Equals(DpiMode, "PerMonitorV2", StringComparison.OrdinalIgnoreCase) ? HighDpiMode.PerMonitorV2 : HighDpiMode.SystemAware;

    private static string FilePath => Path.Combine(AppPaths.DataDir, "settings.json");

    public static AppSettings Load() => Json.Read<AppSettings>(FilePath) ?? new AppSettings();

    public void Save() => Json.WriteAtomic(FilePath, this);

    /// <summary>Where a category's downloads are saved.</summary>
    public string FolderFor(string category) => SortByCategory ? Path.Combine(DownloadFolder, category) : DownloadFolder;
}
