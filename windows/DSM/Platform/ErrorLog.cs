using System.Globalization;

namespace Dsm.Platform;

/// <summary>errors.log in the data folder: when, which version, where, what. Never throws.</summary>
public static class ErrorLog
{
    private const long MaxBytes = 1024 * 1024;
    private static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(60);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, DateTime> Recent = [];
    private static int _hooked;

    public static string FilePath => Path.Combine(AppPaths.DataDir, "errors.log");

    /// <summary>Append one entry. The same source, type and message within a minute is written once.</summary>
    public static void Write(Exception? exception, string source)
    {
        try
        {
            var now = DateTime.Now;
            var key = $"{source}\n{exception?.GetType().FullName}\n{exception?.Message}";
            lock (Gate)
            {
                if (Recent.TryGetValue(key, out var last) && now - last < RepeatWindow) return;
                Recent[key] = now;
                if (Recent.Count > 200)
                {
                    foreach (var old in Recent.Where(r => now - r.Value >= RepeatWindow).Select(r => r.Key).ToList()) Recent.Remove(old);
                }

                var path = FilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var file = new FileInfo(path);
                if (file.Exists && file.Length > MaxBytes) File.Move(path, Path.Combine(file.DirectoryName!, "errors.old.log"), overwrite: true);
                var time = now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
                File.AppendAllText(path, $"{time} [{AppPaths.VersionText}] {source}\n{exception?.ToString() ?? "(no details)"}\n\n");
            }
        }
        catch
        {
            // Logging must never become the problem.
        }
    }

    /// <summary>Log exceptions nobody caught on background threads and in forgotten tasks. Safe to call twice.</summary>
    public static void HookBackground()
    {
        if (Interlocked.Exchange(ref _hooked, 1) == 1) return;
        // No dialog from these: one runs while the process is ending, the other on the finalizer thread.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Write(e.ExceptionObject as Exception, e.IsTerminating ? "Unhandled exception, the app is closing" : "Unhandled exception");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Write(e.Exception, "Unobserved task exception");
            e.SetObserved();
        };
    }
}
