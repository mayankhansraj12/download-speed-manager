using System.Text.Json;
using Dsm.Platform;
using Microsoft.Win32;

namespace Dsm.Integration;

/// <summary>What Options → Browser can honestly say about one browser. See <see cref="BrowserIntegration.Describe"/>.</summary>
internal enum BrowserState { Off, PendingOn, NotFound, NotRegistered, OtherCopy, Ready, ExtensionPaused, Connected, SeenEarlier }

/// <summary>What the registry and the native host's records say about one browser.</summary>
internal sealed record BrowserFacts(bool Installed, string? RegisteredExe, BrowserSeenInfo? Seen);

/// <summary>Registers the native-messaging host for the bundled browser extension (per user, no admin).</summary>
internal static class BrowserIntegration
{
    /// <summary>ID of the bundled extension, fixed by the public key in its manifest.</summary>
    public const string ChromeExtensionId = "glhkcjbcocbmlopkkbepbchghfkmplob";
    public const string FirefoxExtensionId = "capture@download-speed-manager.local";

    private static readonly (string Browser, string Key, string Exe)[] Browsers =
    [
        ("Chrome", @"Software\Google\Chrome\NativeMessagingHosts\", "chrome.exe"),
        ("Edge", @"Software\Microsoft\Edge\NativeMessagingHosts\", "msedge.exe"),
        ("Brave", @"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\", "brave.exe"),
        ("Firefox", @"Software\Mozilla\NativeMessagingHosts\", "firefox.exe"),
    ];

    /// <summary>The browsers the app registers itself for, in the order Options lists them.</summary>
    public static IEnumerable<string> BrowserNames => Browsers.Select(b => b.Browser);

    /// <summary>A browser's extension counts as connected this long after its last ping (sent every 30 minutes).</summary>
    public static readonly TimeSpan ConnectedFor = TimeSpan.FromMinutes(45);

    private static readonly JsonSerializerOptions ManifestJson = new() { WriteIndented = true };

    private static string ManifestFolder => Path.Combine(AppPaths.LocalDir, "native-messaging");

    private static string ManifestFor(string browser) =>
        Path.Combine(ManifestFolder, browser == "Firefox" ? "firefox.json" : "chromium.json");

    public static void Register()
    {
        if (AppPaths.Isolated) return; // a test copy must not take over the real browser registration
        Directory.CreateDirectory(ManifestFolder);
        var common = new Dictionary<string, object>
        {
            ["name"] = NativeHost.Name,
            ["description"] = "Download Speed Manager browser integration",
            ["path"] = AppPaths.ExecutablePath,
            ["type"] = "stdio",
        };
        Write(ManifestFor("Chrome"), new Dictionary<string, object>(common)
        {
            ["allowed_origins"] = new[] { $"chrome-extension://{ChromeExtensionId}/" },
        });
        Write(ManifestFor("Firefox"), new Dictionary<string, object>(common)
        {
            ["allowed_extensions"] = new[] { FirefoxExtensionId },
        });
        foreach (var (browser, key, _) in Browsers)
        {
            using var registryKey = Registry.CurrentUser.CreateSubKey(key + NativeHost.Name);
            registryKey.SetValue("", ManifestFor(browser));
        }
    }

    public static void Unregister()
    {
        if (AppPaths.Isolated) return;
        foreach (var (_, key, _) in Browsers) Registry.CurrentUser.DeleteSubKeyTree(key + NativeHost.Name, throwOnMissingSubKey: false);
    }

    /// <summary>
    /// The first row that applies. Pure (no registry or file access), so tests can cover every row.
    /// <paramref name="ticked"/> is the checkbox, <paramref name="applied"/> the saved setting.
    /// </summary>
    public static BrowserState Describe(bool ticked, bool applied, BrowserFacts facts, string thisExe, DateTime utcNow)
    {
        if (!ticked) return BrowserState.Off;
        if (!applied) return BrowserState.PendingOn;
        if (facts.Seen is null && !facts.Installed) return BrowserState.NotFound; // a seen record proves it is installed
        if (facts.RegisteredExe is null) return BrowserState.NotRegistered;
        if (!SamePath(facts.RegisteredExe, thisExe)) return BrowserState.OtherCopy;
        if (facts.Seen is not { } seen) return BrowserState.Ready;
        if (seen.Enabled == false) return BrowserState.ExtensionPaused;
        return utcNow - seen.At <= ConnectedFor ? BrowserState.Connected : BrowserState.SeenEarlier;
    }

    /// <summary>The words after "{browser}: ". Only <see cref="BrowserState.Connected"/> says "connected".</summary>
    public static string Text(BrowserState state, BrowserSeenInfo? seen) => state switch
    {
        BrowserState.Off => "off",
        BrowserState.PendingOn => "will be set up when you press OK",
        BrowserState.NotFound => "not found on this PC",
        // A copy with a test data folder never writes the registry, so it can't offer to.
        BrowserState.NotRegistered => AppPaths.Isolated ? "not set up" : "not set up. Press OK to set it up",
        BrowserState.OtherCopy => AppPaths.Isolated
            ? "set up for another copy of the app"
            : "set up for another copy of the app. Press OK to use this one",
        BrowserState.Ready => "ready. Add the extension to finish",
        BrowserState.ExtensionPaused => "the extension's \"Catch downloads\" switch is off",
        BrowserState.Connected => "connected",
        _ => seen is null ? "extension seen earlier" : $"extension last seen {seen.At.ToLocalTime():g}",
    };

    /// <summary>
    /// A second line for a browser whose extension is older than the one this app ships, or null. Pure.
    /// The extension updates itself from the app's folder; this says when that hasn't happened, and why if it said why.
    /// </summary>
    /// <param name="bundled">The version in the app's extension folder (<see cref="BundledExtension"/>).</param>
    public static string? ExtensionNote(BrowserState state, BrowserSeenInfo? seen, string? bundled)
    {
        if (state is not (BrowserState.Connected or BrowserState.ExtensionPaused)) return null;
        if (BrowserSeen.ParseVersion(seen?.Extension) is not { } running || BrowserSeen.ParseVersion(bundled) is not { } ships) return null;
        if (running >= ships)
        {
            // The manifest is this app's, or newer, and every worker of such a version says which code it is. One that
            // doesn't is an older worker the browser kept when it was restarted after the update; only a reload replaces it.
            return seen!.Code is null
                ? "The browser still runs the background part of an older version. Open the extension's menu in the browser once to finish the update."
                : null;
        }
        return seen!.Self switch
        {
            "store" => null, // the browser's store updates that copy
            "elsewhere" => $"Its extension is version {seen.Extension}, added from another folder, so it can't update itself. Remove it in the browser and add the folder below.",
            "stuck" => $"Its extension is still version {seen.Extension}. Reload it on the browser's extensions page, or restart the browser.",
            _ when seen.Code is null => $"Its extension is still version {seen.Extension}. That version looks for new files every 30 minutes; reloading it on the browser's extensions page does it at once.",
            _ => $"Its extension is still version {seen.Extension}. It updates itself to {bundled} within a few minutes; opening its menu does it at once.",
        };
    }

    /// <summary>Read-only look at the registry and the native host's record for one browser.</summary>
    public static BrowserFacts Facts(string browser)
    {
        var (_, key, exe) = Browsers.First(b => b.Browser == browser);
        return new BrowserFacts(IsInstalled(exe), RegisteredExe(key), BrowserSeen.Read(browser));
    }

    private static bool IsInstalled(string exe)
    {
        var appPath = @"Software\Microsoft\Windows\CurrentVersion\App Paths\" + exe;
        try
        {
            using (var user = Registry.CurrentUser.OpenSubKey(appPath)) if (user is not null) return true;
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = machine.OpenSubKey(appPath);
                if (key is not null) return true;
            }
        }
        catch
        {
            // Treated as not installed.
        }
        return false;
    }

    /// <summary>The exe the browser would start: the registration names a manifest, and the manifest names the exe.</summary>
    private static string? RegisteredExe(string key)
    {
        try
        {
            using var registryKey = Registry.CurrentUser.OpenSubKey(key + NativeHost.Name);
            if (registryKey?.GetValue("") is not string manifest || !File.Exists(manifest)) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(manifest));
            return document.RootElement.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String ? path.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    /// <summary>The extension folder shipped next to the app (or in the source tree during development).</summary>
    public static string? ExtensionFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "extension");
            if (File.Exists(Path.Combine(candidate, "manifest.json"))) return candidate;
        }
        return null;
    }

    /// <summary>The extension this copy of the app ships: its folder and the version in its manifest (null when unreadable).</summary>
    public static (string Folder, string? Version)? BundledExtension() =>
        ExtensionFolder() is { } folder ? (folder, ManifestVersion(Path.Combine(folder, "manifest.json"))) : null;

    internal static string? ManifestVersion(string manifestPath)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var version = document.RootElement.TryGetProperty("version", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            return BrowserSeen.ParseVersion(version) is not null ? version : null;
        }
        catch
        {
            return null;
        }
    }

    private static void Write(string path, Dictionary<string, object> manifest) =>
        File.WriteAllText(path, JsonSerializer.Serialize(manifest, ManifestJson));
}
