using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Dsm.Platform;
using Microsoft.Win32.SafeHandles;

namespace Dsm.Engine;

public enum DownloadStatus { Queued, Connecting, Downloading, Paused, Completed, Error, Cancelled }

/// <summary>Why a running download is not transferring right now.</summary>
public enum WaitReason { None, Network, Server }

/// <summary>What the download list stores for each download.</summary>
public sealed class DownloadRecord
{
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    public string? FileName { get; set; }
    public string? SuggestedName { get; set; }
    public string Folder { get; set; } = "";
    public string Category { get; set; } = "Other";
    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;
    public long? Size { get; set; }
    public long Received { get; set; }
    public int Connections { get; set; } = 8;
    public long SpeedLimit { get; set; }
    public bool Resumable { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime? LastTryAt { get; set; }
    public Dictionary<string, string> Headers { get; set; } = []; // referer and user-agent. Lists from before 1.3.0 also hold cookie and authorization here
    public string? FirstAddress { get; set; }   // the address the download was added with, without its query; set by the first refresh
    public DateTime? RefreshedAt { get; set; }  // when the address was last replaced
    public bool LinkExpired { get; set; }       // the last run ended because the address no longer gives this file
    public DateTime? StartAt { get; set; }      // start by itself at this local time (wall clock, no offset)
    public string? Checksum { get; set; }       // what the file should hash to: "sha256:9f86…"
    public string? ChecksumFrom { get; set; }   // who said so: You, Site, Server or File
    public string? ChecksumWhere { get; set; }  // the site, or the checksum file's address
    public Dictionary<string, string>? Hashes { get; set; } // what the finished file hashed to, by algorithm
    public string? Verify { get; set; }         // Verified, Mismatch or Unknown; a string, so that a later version's values don't break this one
    public string? VerifyNote { get; set; }     // why it wasn't checked
    public long? CheckedSize { get; set; }      // the file's size and time of last change when it was hashed
    public DateTime? CheckedWrite { get; set; }
    public bool OneNetwork { get; set; }        // this download uses the route Windows chooses and no extra network
    public string? Secrets { get; set; }                          // cookie and authorization, encrypted for this Windows account
}

/// <summary>The file a download expects: what a reply must match to continue the progress on disk.</summary>
internal sealed record Expected(long Size, string? ETag, string? LastModified);

public readonly record struct ConnectionInfo(int Number, long Start, long End, long Received, double Speed, string State, string? Network = null);

internal sealed class ResumeState
{
    public int Version { get; set; } = 1;
    public string Url { get; set; } = "";
    public long Size { get; set; }
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public List<SegmentState> Segments { get; set; } = [];
}

public sealed partial class DownloadItem
{
    private const int MaxRetries = 8;
    private const double MinHelperSpeed = 32 * 1024;
    private const int FruitlessWaits = 3; // waits in a row after which nothing was written: the server answers, but the transfer can't work

    // Timing. Fields rather than constants so tests can shorten them; the app never changes them.
    internal TimeSpan RetryBase = TimeSpan.FromMilliseconds(500); // first wait after a failed attempt, doubled each time
    internal TimeSpan RetryCap = TimeSpan.FromSeconds(30);        // longest wait between attempts
    internal long SaveIntervalMs = 2000; // a running download saves its progress this often
    internal long RecoverMs = 10_000;   // after a server refused connections, re-test one this often
    internal long DeadMs = 30_000;      // reconnect any connection that has been silent this long
    internal long QuietLimitMs = 120_000; // a connection out of options fails the file once nothing was written this long
    internal long StallMs = 6000;       // reconnect a quiet connection while others are flowing
    internal TimeSpan WaitProbeBase = TimeSpan.FromSeconds(2);     // first look after the download started waiting, doubled each time
    internal TimeSpan WaitProbeCap = TimeSpan.FromSeconds(30);     // longest time between looks
    internal TimeSpan WaitProbeTimeout = TimeSpan.FromSeconds(20); // one look may take this long
    internal TimeSpan WaitStep = TimeSpan.FromSeconds(2);          // how often Windows is asked whether the network changed
    internal long NetQuietMs = 3_000;                    // a network failure parks the download once nothing was written this long
    internal long ChangeStallMs = 3_000;                 // after a network change, replace a connection that stayed silent this long
    internal long HurryMs = 15_000;                      // ... during this long after the change
    internal long NetworkWaitLimitMs = 24 * 3_600_000L;  // give up when the network stayed away this long (time awake)
    internal long ServerWaitLimitMs = 10 * 60_000L;      // give up on a server that can't be reached while the network looks fine
    internal int StartRetries = 4;                       // extra tries of the first request before a new download fails
    internal TimeSpan WakeGap = TimeSpan.FromSeconds(20); // the one-second timer was silent this long: the PC slept
    internal long DiskCheckMs = 5_000;                    // how often a running download looks at the free space (the timer ticks once a second)

    /// <summary>A download waiting for the network stops keeping the PC awake after this long.</summary>
    internal static TimeSpan AwakeGrace = TimeSpan.FromMinutes(5);

    /// <summary>Tests: make a write at this position fail with this exception.</summary>
    internal static Func<DownloadItem, long, Exception?>? WriteFault;

    internal const string FileChanged =
        "The file on the server changed while it was downloading. Refresh the address if the link expired, or restart the download from the beginning.";
    internal const string AddressChanged =
        "The address now gives a different file than the part already downloaded. Refresh the address if the link expired, or restart the download from the beginning.";
    internal const string NoResume =
        "The server no longer lets the download continue where it stopped. Refresh the address if the link expired, or restart the download from the beginning.";
    internal const string SignInPage =
        "The network answers with a sign-in page instead of the file. Sign in to the network; the download continues by itself.";
    internal const string WebPageInstead =
        "The server answered with a web page instead of the file. The link may have expired, or the network needs a sign-in. The part already downloaded was kept.";
    internal const string ProgressDamaged =
        "This download's progress file is damaged, so the download can't continue where it stopped. Restart it from the beginning.";
    internal const string NoNetwork = "There is no network connection.";

    private readonly object _sync = new();
    private readonly Throttle _limiter = new();
    private readonly Throttle? _global;
    private readonly Func<string, string>? _folderFor;
    private readonly List<Segment> _segments = [];
    private readonly HashSet<Segment> _active = [];
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _running;
    private volatile bool _cancelRequested;
    private Action? _reschedule;
    private Exception? _fatal;
    private int _limit = 1;
    private double _connSpeed;
    private long _lastCappedAt;
    private long _lastProgressAt;
    private Task<bool>? _changeCheck;
    private long _changeCheckAt;
    private long _windowBytes;
    private long _lastTick;
    private long _lastSave;
    private string? _validator;
    private string? _sealed; // the secret headers as they are written to the list
    private bool _finishing; // guarded by _sync: the transfer is done, no more resume saves
    private object? _gate;   // guarded by _sync: non-null while the segmented transfer waits for the network or the server
    private Action<WaitReason, Exception>? _park; // guarded by _sync: set while the segmented transfer runs
    private TaskCompletionSource _poke = new(TaskCreationOptions.RunContinuationsAsynchronously); // guarded by _sync: "look now"
    private long _netChangedAt; // guarded by _sync
    private int _epoch;       // guarded by _sync: counts starts, cancels and restarts; a check of a new address applies only if none came since it began
    private bool _startOver;  // guarded by _sync: the next run ignores the progress on disk (StartOver)
    private bool _owned;      // guarded by _sync: this run has taken over the part, so _segments describes what is in it. Only then is progress saved
    private DateTime _lastTickUtc;
    private DateTime _waitStartedUtc;   // guarded by _sync: the clock for AwakeGrace, unaffected by daylight saving
    private long _receivedAtGateEnd;    // guarded by _sync: Received when the last wait ended, -1 before the first
    private int _fruitlessWaits;        // guarded by _sync
    private volatile bool _thin;           // the .part takes no space until it is written (sparse, or growing)
    private long _lastDiskCheck;
    private int _diskChecking;             // 1 while a look at the free space runs
    private Action<Exception>? _abort;     // guarded by _sync: set while the segmented transfer runs; ends the run with this error
    private StorageError? _diskError;      // single-connection mode picks this up before its next write

    public DownloadItem(DownloadRecord record, Throttle? globalThrottle = null, Func<string, string>? folderFor = null)
    {
        Id = string.IsNullOrEmpty(record.Id) ? Guid.NewGuid().ToString("N") : record.Id;
        Url = record.Url;
        FileName = record.FileName is { } saved && Path.GetFileName(saved) == saved ? saved : null; // a name with a folder in it claims a new one
        SuggestedName = string.IsNullOrWhiteSpace(record.SuggestedName) ? null : Http.Sanitize(record.SuggestedName);
        Folder = record.Folder;
        Category = record.Category;
        Status = record.Status;
        Size = record.Size;
        Received = record.Status == DownloadStatus.Cancelled ? 0 : record.Received; // lists saved by 1.2.0 kept it
        Connections = Math.Clamp(record.Connections, 1, 32);
        _limiter.Rate = record.SpeedLimit;
        Resumable = record.Resumable;
        Error = record.Error;
        CreatedAt = record.CreatedAt == default ? DateTime.Now : record.CreatedAt;
        CompletedAt = record.CompletedAt;
        LastTryAt = record.LastTryAt;
        FirstAddress = record.FirstAddress;
        RefreshedAt = record.RefreshedAt;
        LinkExpired = record.LinkExpired;
        LoadCheck(record);
        OneNetwork = record.OneNetwork;
        // Wall-clock time, whatever kind the list or the caller gave it. A finished or cancelled download has none.
        StartAt = record.Status is DownloadStatus.Paused or DownloadStatus.Error && record.StartAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Unspecified) : null;
        var headers = new Dictionary<string, string>(record.Headers ?? [], StringComparer.OrdinalIgnoreCase);
        if (record.Status == DownloadStatus.Completed)
        {
            foreach (var name in headers.Keys.Where(Secrets.IsSecret).ToList()) headers.Remove(name); // a finished download needs no sign-in
        }
        else if (record.Secrets is { } stored)
        {
            _sealed = stored; // written back unchanged, so the list file doesn't change on every save
            if (Secrets.Unprotect(stored, record.Url) is { } secret)
            {
                foreach (var (name, value) in secret)
                    if (Secrets.IsSecret(name) && !string.IsNullOrEmpty(value)) headers[name] = value;
            }
            else
            {
                SecretsUnreadable = true; // another Windows account or PC wrote it: kept, but no use here
            }
        }
        Headers = headers;
        _global = globalThrottle;
        _folderFor = folderFor;
    }

    public string Id { get; }
    public string Url { get; private set; }
    public string? FirstAddress { get; private set; }
    public DateTime? RefreshedAt { get; private set; }
    public bool LinkExpired { get; private set; }
    public string? FileName { get; private set; }
    public string? SuggestedName { get; }
    public string Folder { get; private set; }
    public string Category { get; private set; }
    public DownloadStatus Status { get; private set; }
    public long? Size { get; private set; }
    public long Received { get; private set; }
    public int Connections { get; private set; }
    public long SpeedLimit => (long)_limiter.Rate;
    public bool Resumable { get; private set; }
    public string? Error { get; private set; }
    public DateTime CreatedAt { get; }
    public DateTime? CompletedAt { get; private set; }
    public DateTime? LastTryAt { get; private set; }

    /// <summary>The download starts by itself at this local time. Gone as soon as it starts, by itself or by hand.</summary>
    public DateTime? StartAt { get; private set; }
    public IReadOnlyDictionary<string, string> Headers { get; private set; }

    /// <summary>What happened to the Mark of the Web on this run. Not saved in the list.</summary>
    public MarkResult? Mark { get; private set; }

    /// <summary>True while Windows checks the finished file.</summary>
    public bool Checking { get; private set; }

    /// <summary>The saved sign-in (cookie, Authorization) was written by another Windows account or PC, or for another site.</summary>
    public bool SecretsUnreadable { get; private set; }
    public Uri? FinalUrl { get; private set; }
    public string? ETag { get; private set; }
    public string? LastModified { get; private set; }
    public double Speed { get; private set; }

    /// <summary>Why a running download is not transferring right now. Not saved in the list.</summary>
    public WaitReason Waiting { get; private set; }

    /// <summary>Since when it waits, for the tooltip and the keep-awake rule.</summary>
    public DateTime? WaitingSince { get; private set; }

    public string DisplayName => FileName ?? SuggestedName ?? Http.FileNameFromUrl(new Uri(Url));
    public string? TargetPath => FileName is null || Folder.Length == 0 ? null : Path.Join(Folder, FileName);
    private string PartPath => TargetPath + ".part";
    private string MetaPath => TargetPath + ".part.dsm";
    public bool IsRunning { get { lock (_sync) return _running is { IsCompleted: false }; } }
    public bool IsActive => Status is DownloadStatus.Connecting or DownloadStatus.Downloading;
    public int ActiveConnections { get { lock (_sync) return _active.Count; } }

    /// <summary>Connections over the route Windows chooses: the ones the download's own limit counts.</summary>
    private int OwnConnections { get { lock (_sync) return ActiveOn(null); } }

    /// <summary>True while this download is a reason to keep the PC awake: it runs (also just started by the queue),
    /// and it has not been waiting for the network or the server for longer than <see cref="AwakeGrace"/>.</summary>
    public bool KeepsAwake
    {
        get
        {
            if (!IsRunning || !(IsActive || Status == DownloadStatus.Queued)) return false;
            lock (_sync) return Waiting == WaitReason.None || DateTime.UtcNow - _waitStartedUtc < AwakeGrace;
        }
    }
    public double? EtaSeconds => Size is long size && Speed > 1 ? Math.Max(0, (size - Received) / Speed) : null;
    public double? Fraction => Status == DownloadStatus.Completed ? 1 : Size is long size && size > 0 ? Math.Min(1, (double)Received / size) : null;

    /// <summary>Raised on a background thread whenever <see cref="Status"/> changes.</summary>
    public event Action<DownloadItem>? StatusChanged;

    /// <summary>Raised on a background thread about once a second while running.</summary>
    public event Action<DownloadItem>? Progress;

    public Task StartAsync()
    {
        lock (_sync)
        {
            if (_running is { IsCompleted: false }) return _running;
            if (Status == DownloadStatus.Completed) return Task.CompletedTask;
            StartAt = null;
            _cancelRequested = false;
            Error = null;
            _epoch++;
            LinkExpired = false;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _running = Task.Run(() => RunAsync(token));
            return _running;
        }
    }

    /// <summary>Wait for a free slot; the queue starts queued downloads in order.</summary>
    public void Queue()
    {
        if (IsRunning || Status == DownloadStatus.Completed) return;
        StartAt = null; // before the status event, so the saved list and every listener see it gone
        SetStatus(DownloadStatus.Queued);
    }

    /// <summary>Only through <see cref="DownloadQueue.SetStartAtAsync"/>, which saves the list and tells the windows.</summary>
    internal void SetStartAt(DateTime? at) => StartAt = at is { } time ? DateTime.SpecifyKind(time, DateTimeKind.Unspecified) : null;

    public async Task PauseAsync()
    {
        Task? running;
        lock (_sync) running = _running is { IsCompleted: false } ? _running : null;
        if (running is not null)
        {
            _cts?.Cancel();
            await running;
        }
        else if (Status is DownloadStatus.Queued or DownloadStatus.Error)
        {
            SetStatus(DownloadStatus.Paused);
        }
    }

    /// <summary>Stop, delete the partial file and forget the progress. Completed files are left alone.</summary>
    public async Task CancelAsync()
    {
        if (Status == DownloadStatus.Completed) return;
        lock (_sync) _epoch++;
        _cancelRequested = true;
        Task? running;
        lock (_sync) running = _running is { IsCompleted: false } ? _running : null;
        if (running is not null)
        {
            _cts?.Cancel();
            await running;
        }
        if (Status == DownloadStatus.Completed) return; // it finished before the cancel landed: keep the file
        await DiscardAsync();
        SetStatus(DownloadStatus.Cancelled);
    }

    /// <summary>Delete the partial files and forget the progress. Safe to call twice.</summary>
    private async Task DiscardAsync()
    {
        await _saveLock.WaitAsync(); // a resume save in flight must not re-create the .part.dsm
        try
        {
            lock (_sync)
            {
                _segments.Clear(); // also stops later saves: there is nothing left to save
                Received = 0;
                Speed = 0;
                Error = null;
            }
            if (TargetPath is not null)
            {
                TryDelete(PartPath);
                TryDelete(MetaPath);
                TryDelete(MetaPath + ".tmp");
            }
        }
        finally
        {
            _saveLock.Release();
        }
    }

    public void SetConnections(int count)
    {
        Action? reschedule;
        lock (_sync)
        {
            Connections = Math.Clamp(count, 1, 32);
            _limit = Connections;
            var live = Math.Max(1, _lanes.Count(l => l.State != LaneState.Gone));
            foreach (var lane in _lanes) lane.Limit = lane.Cap = Math.Max(1, Math.Min(Connections, (MaxConnectionsInAll - Connections) / live));
            reschedule = _reschedule;
        }
        reschedule?.Invoke();
    }

    public void SetSpeedLimit(long bytesPerSecond)
    {
        _limiter.Rate = Math.Max(0, bytesPerSecond);
        LookAtNetworks(); // a metered network is not used under a limit
    }

    public SegmentState[] SnapshotSegments()
    {
        lock (_sync) return [.. States()];
    }

    /// <summary>The ranges as they are saved and shown. The caller holds <see cref="_sync"/>.</summary>
    private List<SegmentState> States() => Segments.Tidy(_segments.Select(s => new SegmentState(s.Start, s.End, s.Received)));

    public ConnectionInfo[] SnapshotConnections()
    {
        lock (_sync)
        {
            var number = 0;
            var now = Environment.TickCount64;
            return [.. _active.OrderBy(s => s.Start).Select(s => new ConnectionInfo(++number, s.Start, s.End, s.Received,
                s.Speed ?? 0, State(s, now), s.Lane is { } lane ? lane.Link.Name : _ownName))];
        }

        static string State(Segment s, long now) =>
            s.Attempt is null ? "Waiting to retry"
            : s.LastDataAt < s.AttemptStart ? "Connecting"
            : now - s.LastDataAt > 2000 ? "Waiting for data" // connected, but nothing has arrived for a while
            : "Receiving data";
    }

    public DownloadRecord ToRecord()
    {
        var record = Record();
        SaveCheck(record);
        return record;
    }

    private DownloadRecord Record() => new()
    {
        Id = Id, Url = Url, FileName = FileName, SuggestedName = SuggestedName, Folder = Folder, Category = Category,
        Status = Status, Size = Size, Received = Received, Connections = Connections, SpeedLimit = SpeedLimit,
        Resumable = Resumable, Error = Error, CreatedAt = CreatedAt, CompletedAt = CompletedAt, LastTryAt = LastTryAt,
        FirstAddress = FirstAddress, RefreshedAt = RefreshedAt, LinkExpired = LinkExpired, StartAt = StartAt, OneNetwork = OneNetwork,
        Headers = Headers.Where(h => !Secrets.IsSecret(h.Key)).ToDictionary(h => h.Key, h => h.Value),
        Secrets = Status == DownloadStatus.Completed ? null : _sealed ??= Secrets.Protect(Headers, Url),
    };

    /// <summary>A finished download needs no sign-in any more: drop cookies and Authorization, in memory and in the list.</summary>
    private void ForgetSecrets()
    {
        Headers = Headers.Where(h => !Secrets.IsSecret(h.Key)).ToDictionary(h => h.Key, h => h.Value, StringComparer.OrdinalIgnoreCase);
        _sealed = null;
        SecretsUnreadable = false;
    }

    /// <summary>The run ended because the address no longer gives this file: a new address may help.</summary>
    internal static bool IsLinkTrouble(Exception ex) =>
        ex is HttpStatusError { Retryable: false } or DownloadError { Message: WebPageInstead or FileChanged or AddressChanged or NoResume };

    /// <summary>The next run downloads from the beginning, under the same name, instead of continuing the part on disk.
    /// False when the download is running or complete.</summary>
    public bool StartOver()
    {
        lock (_sync)
        {
            if (_running is { IsCompleted: false } || Status == DownloadStatus.Completed) return false;
            _epoch++; // a new address being checked right now must not undo this
            _startOver = true;
            return true;
        }
    }

    private void SetStatus(DownloadStatus status)
    {
        if (Status == status) return;
        Status = status;
        Raise(StatusChanged, "StatusChanged handler");
    }

    /// <summary>Call every listener on its own: a listener's problem must not change the download's result.</summary>
    private void Raise(Action<DownloadItem>? handlers, string source)
    {
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action<DownloadItem>>())
        {
            try { handler(this); }
            catch (Exception ex) { ErrorLog.Write(ex, source); }
        }
    }

    /// <summary>Once a second: speeds, stall recycling, connection-limit recovery, waking up, progress events.</summary>
    private void Tick()
    {
        try
        {
            var utc = DateTime.UtcNow; // the wall clock on purpose: it counts time asleep on every .NET version
            var slept = _lastTickUtc != default && utc - _lastTickUtc > WakeGap;
            _lastTickUtc = utc;
            if (slept) OnWake();
            var net = NetworkWatch.State; // before _sync: it may ask Windows
            var now = Environment.TickCount64;
            var seconds = (now - _lastTick) / 1000.0;
            if (seconds <= 0) return;
            var reschedule = _reschedule;
            var stalled = new List<CancellationTokenSource>();
            var rejoin = new List<Lane>();
            Action<Lane>? join;
            bool park;
            lock (_sync)
            {
                join = _join;
                var flowing = _windowBytes > 0;
                var instant = _windowBytes / seconds;
                Speed = Speed > 0 ? Speed * 0.7 + instant * 0.3 : instant;
                _windowBytes = 0;
                _lastTick = now;

                var measured = new List<double>();
                foreach (var seg in _active)
                {
                    var segInstant = seg.WindowBytes / seconds;
                    seg.WindowBytes = 0;
                    if (now - seg.ActiveSince >= 1500)
                    {
                        seg.Speed = seg.Speed is double previous ? previous * 0.5 + segInstant * 0.5 : segInstant;
                        if (seg.Lane is null) measured.Add(seg.Speed.Value); // an extra network keeps its own figure (TickLanes)
                    }
                    var quiet = now - Math.Max(Math.Max(seg.LastDataAt, seg.LastReadAt), seg.AttemptStart);
                    var othersCanHelp = flowing || ActiveOn(null) < _limit;
                    // A connection that predates a network change and has been silent since: replace it, without counting a failure.
                    var heardAt = Math.Max(seg.LastDataAt, seg.LastReadAt);
                    var hurry = _netChangedAt != 0 && now - _netChangedAt < HurryMs && now - _netChangedAt > ChangeStallMs
                        && seg.AttemptStart < _netChangedAt && heardAt < _netChangedAt;
                    if (seg.Attempt is { } old && !seg.IsDone && hurry)
                    {
                        seg.Recycled = true;
                        stalled.Add(old);
                    }
                    else if (seg.Attempt is { } attempt && !seg.IsDone && ((othersCanHelp && quiet > StallMs) || quiet > DeadMs))
                    {
                        seg.Stalled = true;
                        stalled.Add(attempt);
                    }
                }
                if (measured.Count >= 2)
                {
                    measured.Sort();
                    var median = measured[measured.Count / 2];
                    _connSpeed = _connSpeed > 0 ? _connSpeed * 0.8 + median * 0.2 : median;
                }
                if (reschedule is not null && _limit < Connections && now - _lastCappedAt > RecoverMs)
                {
                    _limit++; // probe whether the server accepts one more connection now
                    _lastCappedAt = now;
                }
                if (join is not null) TickLanes(now, seconds, rejoin); // only while the segmented transfer runs
                // Every socket went silent while Windows says there is no network: wait for it instead of DeadMs.
                var heard = _lastProgressAt;
                foreach (var seg in _active) heard = Math.Max(heard, seg.LastReadAt);
                park = _park is not null && _gate is null && _active.Count > 0 && now - heard > StallMs
                    && net is NetState.Offline or NetState.NoInternet;
            }
            foreach (var attempt in stalled) TryCancel(attempt);
            foreach (var lane in rejoin) join!(lane);
            if (park) Park(WaitReason.Network, new DownloadError(NoNetwork, retryable: true));
            // The free space, as a task of its own: a network drive that doesn't answer must not hold this timer.
            if (_thin && Status == DownloadStatus.Downloading && now - _lastDiskCheck >= DiskCheckMs
                && Interlocked.CompareExchange(ref _diskChecking, 1, 0) == 0)
            {
                _lastDiskCheck = now;
                _ = Task.Run(() =>
                {
                    try { CheckSpaceWhileRunning(); }
                    catch (Exception ex) { ErrorLog.Write(ex, "Disk space check"); }
                    finally { Volatile.Write(ref _diskChecking, 0); }
                });
            }
            reschedule?.Invoke();
            if (Status == DownloadStatus.Downloading && Waiting == WaitReason.None) _ = SaveStateAsync(); // nothing changes while waiting
            Raise(Progress, "Progress handler");
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "Download timer"); // a timer callback must never take the application down
        }
    }

    /// <summary>Stop when what is left of this file no longer fits in what is free. No margin here: at this point it is certain.
    /// Free space drops as soon as bytes are written into a sparse file, so "free" already counts what this download wrote.</summary>
    private void CheckSpaceWhileRunning()
    {
        var left = Size is long total ? total - Received : (long?)null;
        if (DiskSpace.Free(Folder) is not long free || !(left is long l ? free < l : free < DiskSpace.OtherDriveReserve)) return;
        var volume = DiskSpace.Volume(Folder);
        var error = new StorageError(left is long need
            ? $"Not enough free space on {volume}: {Dsm.Ui.Format.Bytes(need)} of this download is still to come and {Dsm.Ui.Format.Bytes(free)} is free. Free up space, then resume."
            : $"The drive {volume} is almost full. Free up space, then start the download again.");
        Action<Exception>? abort;
        lock (_sync) abort = _abort;
        if (abort is not null) abort(error);
        else _diskError = error;
    }

    private void OnNetworkChanged()
    {
        Nudge(everything: false);
        Action? replan;
        lock (_sync) replan = _replan;
        replan?.Invoke(); // a network came or went: the lanes follow
    }

    /// <summary>Called by <see cref="Tick"/> when it sees a gap; tests call it directly.</summary>
    internal void OnWake() => Nudge(everything: true);

    /// <summary>The network changed, or the PC woke: end every back-off wait, and a wait for the network looks at once.
    /// After a wake every connection is replaced, because every socket is dead after sleep.</summary>
    private void Nudge(bool everything)
    {
        var release = new List<CancellationTokenSource>();
        TaskCompletionSource poke;
        lock (_sync)
        {
            var now = Environment.TickCount64;
            _netChangedAt = now;
            _lastProgressAt = now; // what was silent before says nothing about now
            foreach (var seg in _active)
            {
                if (seg.Wake is { } wake) release.Add(wake);   // try now instead of sitting out a wait of up to 30 s
                if (everything && seg.Attempt is { } attempt)  // after sleep every socket is dead: replace them all at once
                {
                    seg.Recycled = true;
                    release.Add(attempt);
                }
            }
            poke = _poke;
        }
        foreach (var cts in release) TryCancel(cts);
        poke.TrySetResult(); // a waiting download looks at once; kept until a wait consumes it, so none is lost
    }

    /// <summary>Wait until the download's own server answers again. Returns its answer, or null when it answers
    /// with an HTTP error (the usual rules then deal with that). Throws when the limit is reached.
    /// <paramref name="expect"/>: the file the progress on disk belongs to; null when there is none.</summary>
    private async Task<ProbeResult?> WaitUntilReachableAsync(WaitReason reason, Exception cause, Expected? expect, CancellationToken ct)
    {
        var last = cause;
        var delay = WaitProbeBase;
        long waited = 0, sinceReason = 0;
        var mismatches = 0;
        try
        {
            lock (_sync)
            {
                Waiting = reason;
                WaitingSince = DateTime.Now;
                _waitStartedUtc = DateTime.UtcNow;
                Speed = 0;
            }
            await SaveStateAsync(force: true);
            var seen = NetworkWatch.State; // what Windows said when the last look was decided
            while (true)
            {
                // Sit out the delay in short steps. A network event, a wake, or a change in what Windows reports ends it early.
                var left = Jitter(delay);
                while (left > TimeSpan.Zero)
                {
                    var step = left < WaitStep ? left : WaitStep;
                    var started = Stopwatch.GetTimestamp();
                    var poked = await PokedAsync(step, ct);
                    // Time asleep is not time waited: each step counts at most its planned length.
                    var took = (long)Math.Min(Stopwatch.GetElapsedTime(started).TotalMilliseconds, step.TotalMilliseconds);
                    waited += took;
                    sinceReason += took;
                    left -= step;
                    if (poked || NetworkWatch.State != seen) break;
                }

                var net = NetworkWatch.State;
                seen = net; // a change while the look runs is noticed at the next step, not lost
                var now = reason;
                var looking = Stopwatch.GetTimestamp();
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(WaitProbeTimeout);
                    var info = await Http.ProbeAsync(new Uri(Url), Headers, timeout.Token);
                    if (expect is null ? !LooksLikeSignIn(info, net) : Continues(expect, info)) return info;
                    // The server answered, but not with this file. A web page while Windows reports no internet is a
                    // sign-in page, most likely: keep what is on disk and keep waiting. Anything else is believed.
                    if (expect is null || (net is NetState.Offline or NetState.NoInternet && IsWebPageReply(info)))
                    {
                        now = WaitReason.Network;
                        last = new DownloadError(SignInPage);
                    }
                    else if (++mismatches >= 2)
                    {
                        throw new DownloadError(IsWebPageReply(info) && !IsWebPageName(DisplayName) ? WebPageInstead : FileChanged);
                    }
                }
                catch (HttpStatusError) when (!ct.IsCancellationRequested)
                {
                    return null; // the server answers again
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && Http.IsTransport(ex))
                {
                    last = ex;
                    now = net is NetState.Offline or NetState.NoInternet || Http.IsNoRoute(ex) ? WaitReason.Network : WaitReason.Server;
                }
                // The look counts too, at most its own limit: otherwise "10 minutes" could take 15.
                var spent = (long)Math.Min(Stopwatch.GetElapsedTime(looking).TotalMilliseconds, WaitProbeTimeout.TotalMilliseconds);
                waited += spent;
                sinceReason += spent;
                if (now != reason)
                {
                    reason = now;
                    sinceReason = 0;
                    lock (_sync) Waiting = reason;
                }
                var limit = reason == WaitReason.Network ? NetworkWaitLimitMs : ServerWaitLimitMs;
                if (sinceReason >= limit || waited >= NetworkWaitLimitMs) throw GaveUp(reason, last);
                delay = TimeSpan.FromMilliseconds(Math.Min(WaitProbeCap.TotalMilliseconds, delay.TotalMilliseconds * 2));
            }
        }
        finally
        {
            lock (_sync)
            {
                Waiting = WaitReason.None;
                WaitingSince = null;
            }
        }
    }

    /// <summary>True when a poke arrived (now, or since the last one was consumed); false after <paramref name="step"/>.
    /// A poke is consumed by exactly one call: the completed source is swapped for a fresh one under the lock.</summary>
    private async Task<bool> PokedAsync(TimeSpan step, CancellationToken ct)
    {
        TaskCompletionSource poke;
        lock (_sync) poke = _poke;
        if (!poke.Task.IsCompleted)
        {
            try { await poke.Task.WaitAsync(step, ct); }
            catch (TimeoutException) { return false; }
        }
        lock (_sync)
        {
            if (ReferenceEquals(_poke, poke)) _poke = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        return true;
    }

    /// <summary>The rule Resume uses (<see cref="Fit"/>), plus "ranges are still supported".</summary>
    private static bool Continues(Expected expect, ProbeResult info) =>
        info.Resumable && info.Size == expect.Size && Http.SameValidators(expect.ETag, expect.LastModified, info.ETag, info.LastModified);

    /// <summary>Behind a sign-in page (Windows reports a network without internet) a web page answers every request.</summary>
    private bool LooksLikeSignIn(ProbeResult info, NetState net) =>
        net is NetState.NoInternet && IsWebPageReply(info) && !IsWebPageName(DisplayName);

    private static bool IsWebPageReply(ProbeResult info) => string.Equals(info.ContentType, "text/html", StringComparison.OrdinalIgnoreCase);

    /// <summary>A name a web page is saved under: .htm, .html, .xhtml, .php, .asp, .aspx, or none.</summary>
    private static bool IsWebPageName(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".htm" or ".html" or ".xhtml" or ".php" or ".asp" or ".aspx" or "";

    private DownloadError GaveUp(WaitReason reason, Exception last) => reason == WaitReason.Network
        ? new DownloadError($"The network didn't come back within {Span(NetworkWaitLimitMs)}. Resume to continue the download.")
        : new DownloadError($"The server can't be reached. {Sentence(Http.Describe(last))} Resume to try again.");

    /// <summary>A reason as a sentence of its own: with a full stop.</summary>
    private static string Sentence(string text)
    {
        text = text.Trim();
        return text.Length == 0 || text[^1] is '.' or '!' or '?' ? text : text + ".";
    }

    /// <summary>"24 hours", "10 minutes", or "the time allowed" below a minute (tests).</summary>
    private static string Span(long ms) =>
        ms >= 3_600_000 && ms % 3_600_000 == 0 ? $"{ms / 3_600_000} hours" : ms >= 60_000 ? $"{ms / 60_000} minutes" : "the time allowed";

    private static TimeSpan Jitter(TimeSpan delay) => delay * (0.8 + Random.Shared.NextDouble() * 0.4); // many downloads must not all look in the same instant

    /// <summary>Stop every connection and wait, if the segmented transfer is running.</summary>
    private void Park(WaitReason reason, Exception cause)
    {
        Action<WaitReason, Exception>? park;
        lock (_sync) park = _park;
        park?.Invoke(reason, cause);
    }

    /// <summary>No connection wrote a byte for more than <paramref name="ms"/>.</summary>
    private bool QuietFor(long ms)
    {
        lock (_sync) return Environment.TickCount64 - _lastProgressAt > ms;
    }

    private double HelperSpeed() =>
        Math.Max(_connSpeed > 0 ? _connSpeed : Speed / Math.Max(1, _active.Count), MinHelperSpeed);

    /// <summary>Write the progress beside the part. <paramref name="force"/>: now, and tried again for half a second when another
    /// program is in the way; otherwise at most every two seconds, and the next save is the second try.</summary>
    private async Task SaveStateAsync(bool force = false)
    {
        lock (_sync)
        {
            if (!CanSave()) return;
            var now = Environment.TickCount64;
            if (!force && now - _lastSave < SaveIntervalMs) return;
            _lastSave = now;
        }
        await _saveLock.WaitAsync();
        try
        {
            ResumeState state;
            lock (_sync)
            {
                if (!CanSave()) return; // discarded, finished, or a new run that hasn't taken the part over, while this save waited
                // Collected only now: what is written is what is true now, however long the wait was.
                state = new ResumeState
                {
                    Url = Url, Size = Size ?? 0, ETag = ETag, LastModified = LastModified,
                    Segments = States(),
                };
            }
            await WriteProgressAsync(state, force ? SavePatience : TimeSpan.Zero);
        }
        catch
        {
            // Retried on the next save.
        }
        finally
        {
            _saveLock.Release();
        }

        // _finishing: the sidecar is deleted when the file is moved into place; never write it again.
        bool CanSave() => Resumable && _owned && !_finishing && _segments.Count > 0 && TargetPath is not null;
    }

    private static readonly TimeSpan SavePatience = TimeSpan.FromMilliseconds(500);

    /// <summary>Replace the sidecar. The caller holds <see cref="_saveLock"/>. Throws when it still can't after <paramref name="patience"/>.</summary>
    private async Task WriteProgressAsync(ResumeState state, TimeSpan patience)
    {
        var text = JsonSerializer.Serialize(state, Json.Options);
        var tmp = MetaPath + ".tmp";
        var problem = await Json.TryPatientlyAsync(async () =>
        {
            await File.WriteAllTextAsync(tmp, text);
            File.Move(tmp, MetaPath, overwrite: true);
        }, patience);
        if (problem is not null) ExceptionDispatchInfo.Throw(problem);
    }

    /// <summary>What is on disk for this download, with patience (see <see cref="Json.PatientlyAsync"/>). Missing: nothing that could
    /// be continued. The value can be progress of zero bytes.</summary>
    private Task<ReadResult<ResumeState>> ReadProgressAsync(CancellationToken ct) => Json.PatientlyAsync(LookAtProgress, ct);

    private ReadResult<ResumeState> LookAtProgress()
    {
        if (TargetPath is null) return new(ReadState.Missing);
        try
        {
            using var part = File.OpenHandle(PartPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var read = Json.TryRead<ResumeState>(MetaPath, s => s.Size > 0 && Segments.AreValid(s.Segments, s.Size));
            if (read.Value is not { } state) return read;
            if (RandomAccess.GetLength(part) != state.Size) return new(ReadState.Missing); // the part was emptied or replaced: no progress is left
            state.Segments = Segments.Tidy(state.Segments);
            state.Segments = OnlyWritten(part, state);
            return read;
        }
        catch (Exception ex) when (Json.IsMissing(ex, PartPath))
        {
            return new(ReadState.Missing); // no part: whatever a sidecar says, there is nothing to continue
        }
        catch (Exception ex)
        {
            return new(ReadState.Unreadable, Error: new PartUnreadable(ex));
        }
    }

    private sealed class PartUnreadable(Exception inner) : IOException(inner.Message, inner);

    /// <summary>The saved ranges without what a sparse part never got (<see cref="Segments.OnlyWritten"/>). Whatever is odd about the
    /// answer, the progress stays as it was saved: a strange file system must not cost anything.</summary>
    private List<SegmentState> OnlyWritten(SafeFileHandle part, ResumeState state)
    {
        if (!Native.IsLocal(PartPath)) return state.Segments; // some servers call zeros that were written a hole
        try
        {
            var kind = File.GetAttributes(part);
            // In a compressed file a unit of zeros takes no space, so it looks as if it had never been written.
            if (!kind.HasFlag(FileAttributes.SparseFile) || kind.HasFlag(FileAttributes.Compressed)) return state.Segments;
            var written = Native.WrittenRanges(part, state.Size);
            if (written is null || ReferenceEquals(Segments.OnlyWritten(state.Segments, written, (_, _) => true), state.Segments)) return state.Segments;
            // A hole, or bytes that are still in Windows' cache: those take no space yet and look the same. Written out, they don't.
            using var file = File.OpenHandle(PartPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            RandomAccess.FlushToDisk(file);
            written = Native.WrittenRanges(file, state.Size);
            return written is null ? state.Segments : Segments.OnlyWritten(state.Segments, written, (start, length) =>
            {
                var bytes = new byte[length];
                var read = RandomAccess.Read(file, bytes, start);
                return read > 0 && !bytes.AsSpan(0, read).ContainsAnyExcept((byte)0);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return state.Segments;
        }
    }

    /// <summary>The progress a run may build on: null when there is none. Progress that is there but can't be read, or is damaged,
    /// ends the run instead: starting over would throw it away.</summary>
    private static ResumeState? Trusted(ReadResult<ResumeState> read) => read.State switch
    {
        ReadState.Unreadable => throw new DownloadError($"{WhyUnreadable(read.Error)} Nothing was lost: resume to try again."),
        ReadState.Damaged => throw new DownloadError(ProgressDamaged),
        _ => read.Value,
    };

    private static string WhyUnreadable(Exception? problem) => problem is PartUnreadable { InnerException: var inner }
        ? Json.Why(inner, "the part already downloaded")
        : Json.Why(problem, "this download's progress file");

    private static long Got(ResumeState? state) => state?.Segments.Sum(s => s.Received) ?? 0;

    /// <summary>The ranges to continue with, for the file the server offers now. Null: nothing was downloaded yet, start at 0.</summary>
    private List<Segment>? Fit(ResumeState? saved)
    {
        if (saved is null) return null;
        var fits = Resumable && saved.Size == Size && Http.SameValidators(saved.ETag, saved.LastModified, ETag, LastModified);
        if (fits) return [.. saved.Segments.OrderBy(s => s.Start).Select(s => new Segment { Start = s.Start, End = s.End, Received = s.Received })];
        return Got(saved) == 0 ? null : throw new DownloadError(AddressChanged); // only StartOver throws progress away
    }

    /// <summary>Give the run an empty part. The old progress must never describe it: the sidecar is confirmed gone before a byte
    /// of the part is touched. When that can't be done nothing has changed.</summary>
    private async Task StartAtZeroAsync(CancellationToken ct)
    {
        await _saveLock.WaitAsync(ct);
        try
        {
            lock (_sync) _segments.Clear(); // a save that waits for the lock finds nothing to write
            // The old part first, held until its progress is gone: when it is in use, its progress must still be there afterwards.
            using (await HoldOldPartAsync(ct))
            {
                // The sidecar last: once it is gone, the old progress is.
                if (await Json.TryPatientlyAsync(() =>
                    {
                        Json.Remove(MetaPath + ".tmp");
                        Json.Remove(MetaPath);
                        return Task.CompletedTask;
                    }, Json.Patience, ct) is { } stuck)
                    throw new DownloadError(CantReplace(stuck, "The old progress file can't be removed"));
                lock (_sync)
                {
                    _startOver = false; // done: there is nothing left to go back to
                    Received = 0;
                    _before = null;
                }
            }
            // Opened again to empty it: shortening it to 0 through a handle that stays open leaves its old space "written" (OnlyWritten).
            using var part = await CreatePartAsync(ct);
            PreparePartFile(part, Resumable ? Size : null, Folder);
        }
        finally
        {
            _saveLock.Release();
        }
    }

    /// <summary>The part of an earlier run, opened so that nobody else can use it. Null: there is none.</summary>
    private async Task<FileStream?> HoldOldPartAsync(CancellationToken ct)
    {
        FileStream? part = null;
        if (await Json.TryPatientlyAsync(() =>
            {
                try { part = new FileStream(PartPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
                catch (FileNotFoundException) { /* no old part: a new one is made */ }
                return Task.CompletedTask;
            }, Json.Patience, ct) is { } held)
            throw new DownloadError(CantReplace(held, "The part already downloaded can't be replaced"));
        return part;
    }

    /// <summary>A new, empty part, in place of the old one when there is one.</summary>
    private async Task<FileStream> CreatePartAsync(CancellationToken ct)
    {
        FileStream? part = null;
        if (await Json.TryPatientlyAsync(() =>
            {
                part = new FileStream(PartPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                return Task.CompletedTask;
            }, Json.Patience, ct) is { } taken) ExceptionDispatchInfo.Throw(taken);
        return part!;
    }

    private static string CantReplace(Exception problem, string what) =>
        $"{what}{(Json.InUse(problem) ? " because another program is using it." : $": {Json.Reason(problem)}")} Nothing was changed: resume to try again.";

    /// <summary>The first request of a run. A hiccup (a busy server, a name that doesn't resolve for a moment) is tried
    /// again a few times; with no network, or with progress on disk, the download waits instead of failing.
    /// Progress on disk is never traded for a web page.</summary>
    private async Task<ProbeResult> ProbeWithPatienceAsync(Expected? saved, CancellationToken ct)
    {
        var failures = 0;
        while (true)
        {
            try
            {
                var info = await Http.ProbeAsync(new Uri(Url), Headers, ct);
                if (saved is null || Continues(saved, info)) return info;
                // There is progress on disk and this reply can't continue it. A web page while Windows reports no
                // internet is a sign-in page, most likely: wait for the network instead.
                if (IsWebPageReply(info) && NetworkWatch.State is NetState.Offline or NetState.NoInternet)
                {
                    if (await WaitUntilReachableAsync(WaitReason.Network, new DownloadError(SignInPage), saved, ct) is { } back) return back;
                    continue; // the server answers with an HTTP error: ask it the normal way
                }
                if (IsWebPageReply(info) && !IsWebPageName(DisplayName))
                    throw new DownloadError(WebPageInstead); // keeps the partial file: nothing was touched yet
                // There is progress on disk and this reply can't continue it. The progress is kept: only StartOver throws it away.
                var sameFile = info.Size == saved.Size && Http.SameValidators(saved.ETag, saved.LastModified, info.ETag, info.LastModified);
                throw new DownloadError(sameFile && !info.Resumable ? NoResume : AddressChanged);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && (Http.IsTransport(ex) || ex is HttpStatusError { Retryable: true }))
            {
                var transport = Http.IsTransport(ex);
                var reason = !transport ? WaitReason.None
                    : NetworkWatch.State is NetState.Offline or NetState.NoInternet || (saved is not null && Http.IsNoRoute(ex)) ? WaitReason.Network
                    : WaitReason.Server;
                if (reason != WaitReason.Network && ++failures <= StartRetries)
                {
                    await Task.Delay(Backoff(failures), ct); // a DNS hiccup, a 502, a busy server: try again shortly
                    continue;
                }
                if (reason == WaitReason.None || (reason == WaitReason.Server && saved is null)) throw; // a new download that can't reach its server fails after a few tries
                if (await WaitUntilReachableAsync(reason, ex, saved, ct) is { } info) return info;
                failures = 0; // the server answers again, with an HTTP error: ask it the normal way
            }
        }
    }

    /// <summary>A reply didn't fit this file. Ask the server again: has the file itself changed?</summary>
    private Task<bool> RemoteChangedAsync(CancellationToken ct)
    {
        lock (_sync)
        {
            var now = Environment.TickCount64;
            if (_changeCheck is null || now - _changeCheckAt > RecoverMs) // one probe answers a burst of bad replies
            {
                _changeCheckAt = now;
                _changeCheck = Task.Run(() => ProbeForChangeAsync(ct), CancellationToken.None);
            }
            return _changeCheck;
        }
    }

    private async Task<bool> ProbeForChangeAsync(CancellationToken ct)
    {
        // Workers wait on this answer, so it must end: a server that never answers means "can't tell".
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var now = await Http.ProbeAsync(new Uri(Url), Headers, timeout.Token);
            // The same rule Resume uses (Fit), so the answer is always the one Resume would give.
            return (now.Size is long size && size != Size) || !Http.SameValidators(ETag, LastModified, now.ETag, now.LastModified);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false; // can't tell: treat the reply as that connection's problem
        }
    }

    private Task<bool>? _retarget;   // guarded by _sync
    private Uri? _retargetFor;       // guarded by _sync: the target that question was about
    private long _retargetAt;        // guarded by _sync

    /// <summary>A redirect target refused a segment: its signature may have run out. Ask the download's own address again.
    /// True when it now points somewhere else for the same file (FinalUrl is replaced), or another connection found that already.</summary>
    private Task<bool> FreshTargetAsync(Uri? used, CancellationToken ct)
    {
        lock (_sync)
        {
            if (used is null || used == new Uri(Url)) return Task.FromResult(false); // no redirect: nothing to ask again
            if (FinalUrl != used) return Task.FromResult(true);                       // already replaced: try the new one
            var now = Environment.TickCount64;
            if (_retarget is not null && now - _retargetAt <= RecoverMs)
                return _retargetFor == used ? _retarget : Task.FromResult(false);     // one question per burst; none about a target that just arrived
            _retargetAt = now;
            _retargetFor = used;
            return _retarget = Task.Run(() => RetargetAsync(used, ct), CancellationToken.None);
        }
    }

    private async Task<bool> RetargetAsync(Uri used, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30)); // workers wait on this answer, so it must end
        try
        {
            var info = await Http.ProbeAsync(new Uri(Url), Headers, timeout.Token);
            if (info.FinalUri == used || !Continues(new Expected(Size!.Value, ETag, LastModified), info)) return false;
            lock (_sync)
            {
                if (FinalUrl == used) FinalUrl = info.FinalUri;
                foreach (var seg in _segments) seg.Failures = 0; // refusals by the old target say nothing about the new one
            }
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false; // can't tell: the usual rules count the failure
        }
    }

    /// <summary>End this worker and put its range back in the pool, running with one connection fewer for now.</summary>
    private void HandBack()
    {
        lock (_sync)
        {
            // The own route's connections: an extra network has its own limit. While one is at work the own route may rest.
            _limit = Math.Max(AnyLaneActive() ? 0 : 1, ActiveOn(null) - 1);
            _lastCappedAt = Environment.TickCount64;
        }
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); } catch (ObjectDisposedException) { /* attempt already finished */ }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }
}
