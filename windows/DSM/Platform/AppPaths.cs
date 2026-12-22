using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dsm.Platform;

public static class AppPaths
{
    public const string AppName = "Download Speed Manager";
    public const string AppId = "DownloadSpeedManager";

    /// <summary>Roaming data: settings and the download list.</summary>
    public static string DataDir { get; set; } =
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppId);

    /// <summary>Machine-local data: browser integration manifests.</summary>
    public static string LocalDir { get; set; } =
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppId);

    /// <summary>True when DSM_DATA_DIR gives this copy a private data folder (development and tests).
    /// Such a copy never writes the browser registration or the start-with-Windows entry.</summary>
    public static bool Isolated { get; set; }

    /// <summary>False in a copy with a test data folder: such a copy never sleeps, hibernates or shuts down the PC and never
    /// arms a timer that wakes it. It says where it would have. DSM_REAL_POWER=1 is for the one person who wants to see the
    /// real thing from a test copy.</summary>
    public static bool RealPower => !Isolated || Environment.GetEnvironmentVariable("DSM_REAL_POWER") == "1";

    /// <summary>The folders a DSM_DATA_DIR value asks for, or null when it is unset.</summary>
    public static (string DataDir, string LocalDir)? IsolatedFolders(string? dataDir) =>
        string.IsNullOrEmpty(dataDir) ? null : (dataDir, Path.Join(dataDir, "local"));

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

    public static string ExecutablePath => Environment.ProcessPath ?? Path.Join(AppContext.BaseDirectory, AppId + ".exe");
}

/// <summary>What became of reading a file. Only Missing means there is nothing to lose: the file was "not found" on a drive that is
/// there. Unreadable: it is there, or may be, and can't be read now. Damaged: it was read, and it isn't what this app writes.</summary>
public enum ReadState { Missing, Read, Damaged, Unreadable }

/// <summary>The answer of <see cref="Json.TryRead"/>. Value is set for Read, Error for Damaged and Unreadable.</summary>
public sealed record ReadResult<T>(ReadState State, T? Value = null, Exception? Error = null) where T : class
{
    internal string? Text { get; init; } // what the file held, when it was read. A damaged one with another text at the next look is being written
}

public static class Json
{
    /// <summary>How long a file that can't be read, replaced or removed is tried again before that is an error. Tests shorten it.</summary>
    internal static TimeSpan Patience = TimeSpan.FromSeconds(2);

    internal static readonly TimeSpan Step = TimeSpan.FromMilliseconds(100); // the time between two tries
    private const int DamagedAnswers = 3; // the same broken text this often in a row: nobody is in the middle of writing it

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
        WriteTextAtomic(path, JsonSerializer.Serialize(value, Options));
    }

    /// <summary>The same for a text that is JSON already.</summary>
    internal static void WriteTextAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Read a file whose loss would matter: one try, and the answer says why there is no value. Only a program that
    /// holds the file for itself alone gets in the way.</summary>
    /// <param name="sound">False for a value this app would not have written: the file is damaged.</param>
    public static ReadResult<T> TryRead<T>(string path, Func<T, bool>? sound = null) where T : class
    {
        string text;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
        }
        catch (Exception ex) when (IsMissing(ex, path)) { return new(ReadState.Missing); }
        catch (Exception ex) { return new(ReadState.Unreadable, Error: ex); }
        try
        {
            if (JsonSerializer.Deserialize<T>(text, Options) is { } value && (sound is null || sound(value))) return new(ReadState.Read, value) { Text = text };
            return new(ReadState.Damaged, Error: new InvalidDataException("The file doesn't hold what the app writes.")) { Text = text };
        }
        catch (Exception ex) { return new(ReadState.Damaged, Error: ex) { Text = text }; }
    }

    /// <summary>Does this problem mean that the file isn't there? "No such folder" is also what Windows says about a drive that isn't
    /// connected (yet), and then the file may well be there. Any folder above it proves that the drive is there: on a share the user
    /// may not be allowed to look at the first one.</summary>
    internal static bool IsMissing(Exception problem, string path)
    {
        if (problem is not DirectoryNotFoundException) return problem is FileNotFoundException;
        for (var folder = Path.GetDirectoryName(Path.GetFullPath(path)); folder is not null; folder = Path.GetDirectoryName(folder))
            if (Directory.Exists(folder)) return true;
        return false;
    }

    /// <summary>The same with patience: a file in use is tried again for <see cref="Patience"/>, and one that looks damaged is
    /// looked at three times. Not on the UI thread.</summary>
    public static Task<ReadResult<T>> ReadAsync<T>(string path, CancellationToken ct = default) where T : class =>
        PatientlyAsync(() => TryRead<T>(path), ct);

    /// <summary>Ask <paramref name="look"/> until its answer can be believed.</summary>
    internal static async Task<ReadResult<T>> PatientlyAsync<T>(Func<ReadResult<T>> look, CancellationToken ct = default) where T : class
    {
        var judge = new Judge<T>();
        while (true)
        {
            if (judge.Decide(look()) is { } answer) return answer;
            await Task.Delay(Step, ct);
        }
    }

    /// <summary>The same, blocking. For the settings, which are read at start-up before any window exists, and for pool threads.</summary>
    public static ReadResult<T> ReadBlocking<T>(string path) where T : class
    {
        var judge = new Judge<T>();
        while (true)
        {
            if (judge.Decide(TryRead<T>(path)) is { } answer) return answer;
            Thread.Sleep(Step);
        }
    }

    private sealed class Judge<T> where T : class
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private string? _text;
        private int _same;

        /// <summary>The answer to give, or null: look again.</summary>
        public ReadResult<T>? Decide(ReadResult<T> now)
        {
            if (now.State is ReadState.Read or ReadState.Missing) return now;
            _same = now.State != ReadState.Damaged ? 0 : _same > 0 && now.Text == _text ? _same + 1 : 1;
            _text = now.Text;
            if (_same >= DamagedAnswers) return now;
            // Time is up. A text that was still changing is not called damaged: it is being written.
            return _clock.Elapsed >= Patience ? new(ReadState.Unreadable, Error: now.Error) : null;
        }
    }

    /// <summary>Do something to a file that another program may be holding, tried again for <paramref name="patience"/>.
    /// Returns the last problem, or null when it worked.</summary>
    internal static async Task<Exception?> TryPatientlyAsync(Func<Task> action, TimeSpan patience, CancellationToken ct = default)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await action();
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (clock.Elapsed >= patience) return ex;
            }
            await Task.Delay(Step, ct);
        }
    }

    /// <summary>Delete a file and make sure that it is gone. Throws when it isn't: a file that can't be looked at counts as there.</summary>
    internal static void Remove(string path)
    {
        try
        {
            File.Delete(path);
            File.GetAttributes(path); // throws "not found" when it is gone; a file deleted while someone reads it can stay until that ends
        }
        catch (Exception ex) when (IsMissing(ex, path)) { return; }
        throw new IOException("Windows hasn't removed it yet.");
    }

    /// <summary>Put a damaged file away under "name-damaged-time.json", so that nothing writes over it. Null when it can't be moved.</summary>
    /// <param name="like">The file to take the name from, when that isn't <paramref name="path"/>.</param>
    internal static string? SetAside(string path, DateTime now, string? like = null)
    {
        try
        {
            var target = Free(like ?? path, "damaged", now);
            File.Move(path, target);
            return Path.GetFileName(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorLog.Write(ex, "Setting a damaged file aside");
            return null;
        }
    }

    /// <summary>A name beside <paramref name="path"/> that isn't taken: "downloads-damaged-20261222-184500.json".</summary>
    internal static string Free(string path, string why, DateTime now)
    {
        var stem = Path.Join(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}-{why}-{now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}");
        var name = stem + ".json";
        for (var i = 2; File.Exists(name); i++) name = $"{stem}-{i}.json";
        return name;
    }

    /// <summary>A name that was never used before, not even by a file that is gone: "downloads-unsaved-20261222-184500-123-k3x9q0.json".
    /// In the order of the names, older files come first.</summary>
    internal static string Fresh(string path, string why, DateTime now) =>
        Path.Join(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}-{why}-{now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)}-{RandomNumberGenerator.GetString("abcdefghijkmnpqrstuvwxyz23456789", 6)}.json");

    /// <summary>"Another program is using settings.json.", or why else it can't be read.</summary>
    internal static string Why(Exception? problem, string what) => InUse(problem)
        ? $"Another program is using {what}."
        : $"{(what.EndsWith(".json", StringComparison.Ordinal) ? what : char.ToUpperInvariant(what[0]) + what[1..])} can't be read: {Reason(problem)}";

    /// <summary>Another program holds the file (ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION).</summary>
    internal static bool InUse(Exception? problem) => problem is IOException && (problem.HResult & 0xFFFF) is 32 or 33;

    internal static string Reason(Exception? problem)
    {
        var text = problem?.Message.Trim() ?? "Windows doesn't say why.";
        return text[^1] is '.' or '!' or '?' ? text : text + ".";
    }

    /// <summary>For the small files where nothing is lost: null when there is no answer, whatever the reason.</summary>
    public static T? Read<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) : null; }
        catch { return null; }
    }
}
