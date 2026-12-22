using System.Text.Json.Serialization;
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
    [JsonIgnore]
    public HighDpiMode StartDpiMode => string.Equals(DpiMode, "PerMonitorV2", StringComparison.OrdinalIgnoreCase) ? HighDpiMode.PerMonitorV2 : HighDpiMode.SystemAware;

    private static string FilePath => Path.Join(AppPaths.DataDir, "settings.json");

    /// <summary>The saved settings are there, but they haven't been read: these are the defaults, and they are not saved.</summary>
    [JsonIgnore]
    public bool Unread { get; private set; }

    /// <summary>Why, as a sentence. Only meaningful while <see cref="Unread"/>.</summary>
    [JsonIgnore]
    public string UnreadWhy { get; private set; } = "";

    /// <summary>The name the saved settings were put away under, when they were damaged.</summary>
    [JsonIgnore]
    public string? DamagedCopy { get; private set; }

    private bool _readingAgain;

    /// <summary>Read the settings, waiting up to two seconds for a file in use. Only before the first window exists.</summary>
    public static AppSettings Load()
    {
        var read = Json.ReadBlocking<AppSettings>(FilePath);
        var settings = read.Value ?? new AppSettings();
        if (read.State == ReadState.Damaged) settings.DamagedCopy = Json.SetAside(FilePath, DateTime.Now);
        settings.Unread = StillUnread(read, settings.DamagedCopy);
        settings.UnreadWhy = Why(read);
        return settings;
    }

    /// <summary>Look at settings that couldn't be read once more. The reading happens on a pool thread. True when that is settled:
    /// this object now holds what the file says, or the file was damaged and put away.</summary>
    /// <param name="hold">Asked just before the settings change: true leaves them as they are until the next call.</param>
    public async Task<bool> ReadAgainAsync(Func<bool> hold)
    {
        if (!Unread || _readingAgain) return false;
        _readingAgain = true;
        try
        {
            var (read, copy) = await Task.Run(async () =>
            {
                var answer = await Json.ReadAsync<AppSettings>(FilePath);
                return (answer, answer.State == ReadState.Damaged ? Json.SetAside(FilePath, DateTime.Now) : null);
            });
            UnreadWhy = Why(read);
            DamagedCopy ??= copy;
            if (StillUnread(read, copy) || hold()) return false; // held after a damaged file was moved: the next look finds none, and that settles it
            if (read.Value is { } saved) Adopt(saved);
            Unread = false;
            return true;
        }
        finally
        {
            _readingAgain = false;
        }
    }

    private static bool StillUnread(ReadResult<AppSettings> read, string? copy) =>
        read.State == ReadState.Unreadable || (read.State == ReadState.Damaged && copy is null);

    private static string Why(ReadResult<AppSettings> read) =>
        read.State == ReadState.Damaged ? "settings.json is damaged and can't be moved out of the way." : Json.Why(read.Error, "settings.json");

    /// <summary>Take over every setting that is saved. This object stays the one everybody holds.</summary>
    private void Adopt(AppSettings saved)
    {
        foreach (var setting in typeof(AppSettings).GetProperties().Where(p => p.SetMethod is { IsPublic: true })) setting.SetValue(this, setting.GetValue(saved));
    }

    /// <summary>Save the settings. Throws while the saved ones haven't been read: these would replace them.</summary>
    public void Save()
    {
        if (Unread) throw new IOException($"{UnreadWhy} Changes to Options aren't saved until it can be read.");
        Json.WriteAtomic(FilePath, this);
    }

    /// <summary>Where a category's downloads are saved.</summary>
    public string FolderFor(string category) => SortByCategory ? Path.Join(DownloadFolder, category) : DownloadFolder;
}
