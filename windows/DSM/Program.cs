using Dsm.Engine;
using Dsm.Integration;
using Dsm.Platform;
using Dsm.Ui;

namespace Dsm;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // A private data folder for development and tests. Such a copy also leaves the registry alone.
        AppPaths.UseDataDir(Environment.GetEnvironmentVariable("DSM_DATA_DIR"));
        ErrorLog.HookBackground(); // before the native-host branch, so its crashes are logged too

        // Started by a browser for the extension: speak native messaging on stdin/stdout, no UI.
        if (NativeHost.IsInvocation(args)) return NativeHost.Run(args);

        var command = CommandLine.Parse(args);
        using var instance = new SingleInstance();
        if (!instance.IsFirst)
        {
            // Already running: hand over the command (show the window, add a link, exit) and leave.
            return SingleInstance.Send(command) ? 0 : 1;
        }
        if (command.Type == "exit") return 0; // nothing running, nothing to close

        var settings = AppSettings.Load(); // before the start-up code: it only reads a file, and may wait for it
        // Must come before ApplicationConfiguration.Initialize(): the first call decides, and Initialize() makes one for SystemAware.
        if (settings.StartDpiMode == HighDpiMode.PerMonitorV2) Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ReportCrash(e.Exception);
#if DEBUG
        // Screenshots in a contrast theme or at a larger Windows Text size, without changing either setting:
        // DSM_CAPTURE_CONTRAST=1 and DSM_CAPTURE_TEXT=150 (percent). The text size is what Windows Forms applies by itself.
        if (Environment.GetEnvironmentVariable("DSM_CAPTURE_CONTRAST") == "1") Theme.HighContrastOverride = true;
        if (int.TryParse(Environment.GetEnvironmentVariable("DSM_CAPTURE_TEXT"), out var percent) && percent is >= 100 and <= 225)
            Application.SetDefaultFont(new Font("Segoe UI", 9f * percent / 100f));
#endif
        ApplyTheme(settings.Theme); // must happen before any window is created
        var queue = new DownloadQueue(settings);
        queue.Load();
        // Settings that couldn't be read are the defaults for now: the user may have turned these off.
        if (settings.BrowserIntegration && !settings.Unread) TryRun(BrowserIntegration.Register); // keeps the host path current
        if (settings.LaunchOnStartup) TryRun(() => Startup.Apply(true));
        NetworkWatch.Start(); // downloads waiting for the network look again as soon as Windows reports a change

        using var shell = new Shell(settings, queue, startHidden: command.Tray);
        instance.CommandReceived += received => shell.Post(() => shell.HandleCommand(received));
        instance.Listen();
        shell.ResumeAfterUpdate(); // continue downloads an update interrupted
        if (command.Type is "add" or "update" || command.StartQueue) shell.HandleCommand(command);
#if DEBUG
        var capture = Array.IndexOf(args, "--capture");
        if (capture >= 0 && capture + 1 < args.Length) Capture.Schedule(shell, args[capture + 1]);
        var frames = Array.IndexOf(args, "--capture-frames");
        if (frames >= 0 && frames + 1 < args.Length) Capture.ScheduleFrames(shell, args[frames + 1]);
        // Checking the update bar by hand (it has no feed in a test copy): DSM_SHOW_UPDATE=1.6.0 shows it for a made-up version.
        if (Environment.GetEnvironmentVariable("DSM_SHOW_UPDATE") is { Length: > 0 } version)
            shell.Post(() => shell.MainWindow.ShowUpdate(new Updates.UpdateCheck(Updates.UpdateState.Available, new Updates.UpdateManifest { Version = version }), portable: false));
#endif
        Application.Run(shell);
        return 0;
    }

#pragma warning disable WFO5001 // WinForms dark mode is marked experimental
    internal static void ApplyTheme(string theme)
    {
        // A contrast theme decides every colour, whatever theme was chosen in Options.
        Application.SetColorMode(Theme.HighContrastOverride ?? SystemInformation.HighContrast ? SystemColorMode.Classic : theme switch
        {
            "Light" => SystemColorMode.Classic,
            "System" => SystemColorMode.System,
            _ => SystemColorMode.Dark,
        });
        Theme.Use(Application.IsDarkModeEnabled);
    }
#pragma warning restore WFO5001

    private static void TryRun(Action action)
    {
        try { action(); } catch { /* integration is optional */ }
    }

    private static void ReportCrash(Exception ex)
    {
        ErrorLog.Write(ex, "UI thread");
        MessageBox.Show($"Something went wrong:\n\n{ex.Message}\n\nDetails were written to errors.log in the app's data folder.",
            AppPaths.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
