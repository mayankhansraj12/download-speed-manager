using Dsm.Platform;

namespace Dsm.Engine;

public sealed record AddRequest(string Url, string? FileName = null, string? Folder = null, int? Connections = null,
    IReadOnlyDictionary<string, string>? Headers = null, bool StartNow = true, long? Size = null, DateTime? StartAt = null,
    string? Checksum = null);

/// <summary>All downloads: concurrency limit, global speed limit and persistence across restarts.</summary>
public sealed class DownloadQueue
{
    private static readonly HashSet<string> ForwardedHeaders =
        new(StringComparer.OrdinalIgnoreCase) { "cookie", "referer", "user-agent", "authorization" };

    private readonly object _gate = new();
    private readonly object _flushGate = new();
    private readonly object _awakeGate = new();
    private readonly List<DownloadItem> _items = [];
    private readonly Throttle _global = new();
    private readonly System.Threading.Timer _saveTimer;
    private bool _pumping;
    private bool _pumpAgain;
    private bool _closing; // guarded by _gate: set by ShutdownAsync, after which nothing new starts
    private long? _scheduledLimit;  // guarded by _gate: the limit the schedule asks for now; null outside its hours
    private bool _limitChosen;      // guarded by _gate: a limit was chosen by hand during those hours, and holds until the schedule changes
    private long _manualLimit;      // guarded by _gate: Settings.GlobalSpeedLimit as it was last applied

    /// <summary>An empty queue that follows <paramref name="settings"/>: their limits apply at once, and changes are saved a moment after they happen.</summary>
    /// <param name="clock">Tests: the time. The app uses the system's.</param>
    public DownloadQueue(AppSettings settings, TimeProvider? clock = null)
    {
        Settings = settings;
        Clock = clock ?? TimeProvider.System;
        _manualLimit = settings.GlobalSpeedLimit;
        _saveTimer = new System.Threading.Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        ApplySettings();
    }

    public AppSettings Settings { get; }

    /// <summary>What decides by the time asks this clock, never DateTime.Now, so tests can set the time.</summary>
    public TimeProvider Clock { get; }

    /// <summary>Local time as the wall clock shows it (kind Unspecified): what start times are compared with.</summary>
    public DateTime Now => Clock.GetLocalNow().DateTime;

    public event Action<DownloadItem>? ItemAdded;
    public event Action<DownloadItem>? ItemRemoved;
    public event Action<DownloadItem>? ItemChanged;
    /// <summary>What a download expects or found about its checksum changed, or a check began or ended. Not a status change:
    /// the scheduler must not take a finished file being checked again for a download that just ended.</summary>
    public event Action<DownloadItem>? ItemDetailsChanged;
    public event Action<DownloadItem>? ItemProgress;
    public event Action<DownloadItem>? ItemCompleted;

    /// <summary>The saved list is there, but it hasn't been read: another program holds it, or Windows refuses. Until
    /// <see cref="ReadAgainAsync"/> manages it, nothing is written over it, and what is added is kept in a file of its own.</summary>
    public bool Unread { get; private set; } // changed under _flushGate, so that no save falls between "read" and "merged"

    /// <summary>Why, as a sentence. Only meaningful while <see cref="Unread"/>.</summary>
    public string UnreadWhy { get; private set; } = "";

    /// <summary>The name the saved list was put away under, when it was damaged.</summary>
    public string? DamagedCopy { get; private set; }

    /// <summary>The saved list was read, or put away, after the app had started. Raised on the thread that called <see cref="ReadAgainAsync"/>.</summary>
    public event Action? ListRead;

    private bool _readingAgain;
    private string? _unsaved;                       // guarded by _flushGate: where this session keeps what was added while the list is unread
    private readonly List<string> _merged = [];     // guarded by _flushGate: such files whose downloads are in the list, to delete once that is saved

    private static string ListPath => Path.Join(AppPaths.DataDir, "downloads.json");

    public IReadOnlyList<DownloadItem> Items
    {
        get { lock (_gate) return [.. _items]; }
    }

    public DownloadItem? Find(string id)
    {
        lock (_gate) return _items.FirstOrDefault(i => i.Id == id);
    }

    /// <summary>Read the saved list: one try, because this runs on the UI thread. A list that can't be read, or that looks
    /// damaged, leaves the queue <see cref="Unread"/>, and <see cref="ReadAgainAsync"/> looks at it with patience.</summary>
    public void Load()
    {
        var read = Json.TryRead<List<DownloadRecord>>(ListPath);
        if (read.State is ReadState.Unreadable or ReadState.Damaged)
        {
            UnreadWhy = read.State == ReadState.Unreadable ? Json.Why(read.Error, "downloads.json") : "The app is looking at downloads.json again.";
            Unread = true;
            return;
        }
        Merge(read.Value ?? [], KeptApart());
    }

    /// <summary>Look at a list that couldn't be read once more, and take it in when it can be. The reading happens on a pool
    /// thread, the rest on the caller's (the app: the UI thread). False when there was nothing to do, or another call is at it.</summary>
    public async Task<bool> ReadAgainAsync()
    {
        if (!Unread || _readingAgain) return false;
        _readingAgain = true;
        try
        {
            var (read, copy, apart) = await Task.Run(async () =>
            {
                var answer = await Json.ReadAsync<List<DownloadRecord>>(ListPath);
                var aside = answer.State == ReadState.Damaged ? Json.SetAside(ListPath, Now) : null;
                return (answer, aside, KeptApart());
            });
            lock (_gate)
            {
                if (_closing) return true; // the last save is under way: what this session has goes to its own file
            }
            if (read.State == ReadState.Unreadable || (read.State == ReadState.Damaged && copy is null))
            {
                UnreadWhy = read.State == ReadState.Unreadable ? Json.Why(read.Error, "downloads.json") : "downloads.json is damaged and can't be moved out of the way.";
                return true;
            }
            DamagedCopy = copy;
            Merge(read.Value ?? [], apart);
            ListRead?.Invoke();
            return true;
        }
        finally
        {
            _readingAgain = false;
        }
    }

    /// <summary>The downloads of sessions that couldn't read the list, by file.</summary>
    private List<(string Path, List<DownloadRecord> Records)> KeptApart()
    {
        var found = new List<(string, List<DownloadRecord>)>();
        string[] files;
        try { files = Directory.GetFiles(AppPaths.DataDir, "downloads-unsaved-*.json"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return found; } // no data folder yet
        foreach (var path in files.Order(StringComparer.Ordinal))
        {
            var read = Json.TryRead<List<DownloadRecord>>(path);
            if (read.Value is { } records) found.Add((path, records));
            else if (read.State != ReadState.Missing) ErrorLog.Write(read.Error, "Reading " + Path.GetFileName(path)); // it stays: the next start tries again
        }
        return found;
    }

    /// <summary>Put the saved downloads in front of what this session has, and go back to saving in the list itself.</summary>
    private void Merge(List<DownloadRecord> list, List<(string Path, List<DownloadRecord> Records)> apart)
    {
        var plain = list.Any(r => r?.Headers?.Keys.Any(Secrets.IsSecret) == true);
        lock (_flushGate) // no save falls in between
        {
            var ids = Items.Select(i => i.Id).ToHashSet();
            var loaded = new List<DownloadItem>();
            foreach (var record in list.Concat(apart.SelectMany(f => f.Records)))
            {
                if (record is null || (!string.IsNullOrEmpty(record.Id) && !ids.Add(record.Id))) continue; // in this session already
                // Interrupted downloads come back paused; their .part.dsm file knows where to resume.
                if (record.Status is not (DownloadStatus.Completed or DownloadStatus.Error or DownloadStatus.Cancelled))
                    record.Status = DownloadStatus.Paused;
                loaded.Add(new DownloadItem(record, _global, Settings.FolderFor));
            }
            for (var i = 0; i < loaded.Count; i++) Track(loaded[i], at: i);
            _merged.AddRange(apart.Select(f => f.Path));
            if (_unsaved is { } own && !_merged.Contains(own)) _merged.Add(own);
            _unsaved = null;
            Unread = false;
        }
        // Now, not at the next change: a list from before 1.3.0 has readable cookies in it, and downloads kept apart belong in the list.
        if (plain || _merged.Count > 0 || DamagedCopy is not null) Flush();
    }

    public DownloadItem Add(AddRequest request)
    {
        var uri = new Uri(request.Url);
        if (uri.Scheme is not ("http" or "https")) throw new ArgumentException("Only http and https links are supported.");
        var headers = Pick(request.Headers);
        var checksum = Checksums.Parse(request.Checksum, out var problem);
        if (problem is not null) throw new ArgumentException(problem);
        var record = new DownloadRecord
        {
            Url = uri.AbsoluteUri,
            SuggestedName = request.FileName,
            Folder = request.Folder ?? "", // empty: decided by category once the file name is known
            Category = Categories.For(request.FileName ?? Http.FileNameFromUrl(uri)),
            Connections = request.Connections ?? Settings.DefaultConnections,
            Headers = headers,
            Status = request.StartNow && request.StartAt is null ? DownloadStatus.Queued : DownloadStatus.Paused,
            StartAt = request.StartAt,
            Checksum = checksum?.ToString(),
            ChecksumFrom = checksum is null ? null : nameof(ChecksumFrom.You),
            CreatedAt = DateTime.Now,
        };
        var item = new DownloadItem(record, _global, Settings.FolderFor);
        Track(item);
        ItemAdded?.Invoke(item);
        ScheduleSave();
        Pump();
        return item;
    }

    public void Resume(DownloadItem item)
    {
        item.Queue();
        Pump();
    }

    private static Dictionary<string, string> Pick(IReadOnlyDictionary<string, string>? headers) =>
        (headers ?? new Dictionary<string, string>())
            .Where(h => ForwardedHeaders.Contains(h.Key) && !string.IsNullOrEmpty(h.Value) && h.Value.IndexOfAny(['\r', '\n']) < 0)
            .ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value);

    /// <summary>Give a download a new address (see <see cref="DownloadItem.RebindAsync"/>). A running or queued download is
    /// paused for the check; it continues afterwards, with the new address when the check passed and the old one when not.</summary>
    public async Task<RebindResult> RebindAsync(DownloadItem item, NewAddress address, bool resume = true, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(address.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return new RebindResult(RebindOutcome.BadAddress, "Only http and https links are supported."); // a typo pauses nothing
        var wasActive = item.IsRunning || item.Status == DownloadStatus.Queued;
        if (wasActive) await item.PauseAsync();
        RebindResult result;
        try
        {
            result = await item.RebindAsync(address with { Headers = Pick(address.Headers) }, ct);
        }
        catch
        {
            if (wasActive) Resume(item); // the window was closed during the check: put back what was paused for it
            throw;
        }
        if (result.Ok) Flush(); // the new address and its sign-in are on disk before anything else happens
        if (result.Ok ? resume : wasActive) Resume(item);
        return result;
    }

    /// <summary>Download again from the beginning, under the same name. What is on disk is discarded when the new run begins.</summary>
    public async Task RestartAsync(DownloadItem item)
    {
        if (item.Status == DownloadStatus.Completed) return;
        if (item.IsRunning) await item.PauseAsync();
        if (item.StartOver()) Resume(item);
    }

    public async Task RemoveAsync(DownloadItem item, bool deleteFile)
    {
        if (item.Status != DownloadStatus.Completed) await item.CancelAsync();
        // Checked again: a download that finished while being cancelled is a complete file now.
        if (item.Status == DownloadStatus.Completed && deleteFile && item.TargetPath is { } path) TryDelete(path);
        lock (_gate) _items.Remove(item);
        ItemRemoved?.Invoke(item);
        ScheduleSave();
    }

    public Task PauseAllAsync() =>
        Task.WhenAll(Items.Where(i => i.IsRunning || i.Status == DownloadStatus.Queued).Select(i => i.PauseAsync()));

    /// <summary>Queue everything that is paused or failed, except downloads that wait for a start time of their own.
    /// Returns how many that were.</summary>
    public int ResumeAll()
    {
        var now = Now;
        var items = Items.Where(i => i.Status is DownloadStatus.Paused or DownloadStatus.Error && !(i.StartAt > now)).ToList();
        foreach (var item in items) item.Queue();
        Pump();
        return items.Count;
    }

    /// <summary>Give a download a time to start by itself (local time), or take it away (null).</summary>
    public async Task SetStartAtAsync(DownloadItem item, DateTime? at)
    {
        if (item.Status == DownloadStatus.Completed) return;
        // A download that runs, waits for a slot or has failed becomes a paused one that waits for its time.
        if (at is not null && (item.IsRunning || item.Status is DownloadStatus.Queued or DownloadStatus.Error)) await item.PauseAsync();
        if (item.Status == DownloadStatus.Completed) return; // it finished while being paused
        item.SetStartAt(at);
        ScheduleSave();
        ItemChanged?.Invoke(item);
    }

    /// <summary>The overall limit in force: the schedule's during its hours, unless one was chosen by hand since they began.</summary>
    public long SpeedLimit
    {
        get { lock (_gate) return _scheduledLimit is long scheduled && !_limitChosen ? scheduled : Settings.GlobalSpeedLimit; }
    }

    /// <summary>True while the limit in force is the schedule's.</summary>
    public bool LimitIsScheduled
    {
        get { lock (_gate) return _scheduledLimit is not null && !_limitChosen; }
    }

    /// <summary>Called by the scheduler on every tick: the limit of the hour, or null when no rule covers it.</summary>
    public void SetScheduledLimit(long? bytesPerSecond)
    {
        lock (_gate)
        {
            if (_scheduledLimit == bytesPerSecond) return;
            _scheduledLimit = bytesPerSecond;
            _limitChosen = false; // a new hour of the schedule: its limit applies again
        }
        ApplyLimit();
    }

    /// <summary>A limit chosen by hand (menu, tray): it applies at once, also during the schedule's hours, until the schedule changes.</summary>
    public void ChooseSpeedLimit(long bytesPerSecond)
    {
        lock (_gate)
        {
            Settings.GlobalSpeedLimit = _manualLimit = Math.Max(0, bytesPerSecond);
            _limitChosen = _scheduledLimit is not null;
        }
        ApplyLimit();
    }

    private void ApplyLimit()
    {
        var rate = SpeedLimit;
        if ((long)_global.Rate == rate) return; // setting it empties the bucket: only when it really changes
        _global.Rate = rate;
        foreach (var item in Items) item.LookAtNetworks(); // a metered network is not used under a limit, the schedule's included
    }

    public void ApplySettings()
    {
        lock (_gate)
        {
            // The limit was edited in Options: that is a choice by hand too.
            if (Settings.GlobalSpeedLimit != _manualLimit)
            {
                _manualLimit = Settings.GlobalSpeedLimit;
                _limitChosen = _scheduledLimit is not null;
            }
        }
        ApplyLimit();
        Http.PreferIPv4 = Settings.PreferIPv4;
        NetLinks.Enabled = Settings.UseOtherNetworks;
        NetLinks.Chosen = [.. Settings.OtherNetworks ?? []];
        NetLinks.UseMetered = Settings.UseMeteredNetworks;
        foreach (var item in Items) item.LookAtNetworks();
        MarkOfTheWeb.Enabled = Settings.MarkDownloads && !MarkOfTheWeb.HeldOff;
        ChecksumFiles.Enabled = Settings.FindChecksums && !ChecksumFiles.HeldOff;
        Pump();
        RefreshKeepAwake();
    }

    /// <summary>Hold the keep-awake request while a download is busy, and release it when none is.</summary>
    public void RefreshKeepAwake()
    {
        // Decide and apply in one step: a "busy" read on a progress tick must not land after the "idle" one
        // from the Completed event on another thread, or the PC stays awake with nothing running.
        lock (_awakeGate)
        {
            var (onBattery, saver) = KeepAwake.Power();
            bool closing;
            lock (_gate) closing = _closing;
            KeepAwake.Set(KeepAwake.Wanted(Settings.KeepAwake, !closing && Items.Any(i => i.KeepsAwake), onBattery, saver));
        }
    }

    /// <summary>Keep a download to the network Windows chooses, or let it use the others again. Saved with the download.</summary>
    public void SetOneNetwork(DownloadItem item, bool only)
    {
        if (item.OneNetwork == only) return;
        item.SetOneNetwork(only);
        ScheduleSave();
        ItemDetailsChanged?.Invoke(item); // not a status change: the scheduler has nothing to decide
    }

    /// <summary>Download a finished file once more, from its address, with what it should hash to. With
    /// <paramref name="replace"/> the old file and its entry go first, so the new one takes the same name.</summary>
    public async Task<DownloadItem> DownloadAgainAsync(DownloadItem item, bool replace)
    {
        var request = new AddRequest(item.Url, item.FileName ?? item.SuggestedName, item.Folder, item.Connections, item.Headers.ToDictionary(),
            Checksum: item.ExpectedFrom == ChecksumFrom.You ? item.Expected?.ToString() : null);
        if (replace) await RemoveAsync(item, deleteFile: true);
        return Add(request);
    }

    /// <summary>Pause what is running, start nothing new, and save the list. Queued downloads stay queued.</summary>
    public async Task ShutdownAsync()
    {
        foreach (var item in Items) item.StopChecking(); // a check asked for by hand ends with the app
        lock (_gate) _closing = true;                                  // Pump() starts nothing from here on
        SpinWait.SpinUntil(() => { lock (_gate) return !_pumping; }); // a Pump already running finishes its starts first
        await Task.WhenAll(Items.Where(i => i.IsRunning).Select(i => i.PauseAsync()));
        _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
        // The last save. Another program may hold the list for a moment: try for a while before giving up.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!Flush() && clock.Elapsed < Json.Patience) await Task.Delay(Json.Step);
        KeepAwake.Set(false);
    }

    /// <summary>Save the list now. False when it couldn't be saved: it is tried again after two seconds.</summary>
    public bool Flush()
    {
        try
        {
            lock (_flushGate)
            {
                var records = Items.Select(i => i.ToRecord()).ToList();
                if (Unread)
                {
                    KeepApart(records);
                    return true;
                }
                Json.WriteAtomic(ListPath, records);
                foreach (var path in _merged) TryDelete(path); // their downloads are in the list now
                _merged.Clear();
            }
            return true;
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "Saving the download list");
            lock (_gate)
            {
                if (!_closing) _saveTimer.Change(2000, Timeout.Infinite);
            }
            return false;
        }
    }

    /// <summary>The list has never been read, so it isn't written: what this session has goes to a file of its own. The caller holds _flushGate.</summary>
    private void KeepApart(List<DownloadRecord> records)
    {
        if (records.Count > 0) Json.WriteAtomic(_unsaved ??= Json.Free(ListPath, "unsaved", Now), records);
        else if (_unsaved is { } empty) TryDelete(empty); // what was added is removed again
    }

    private void ScheduleSave() => _saveTimer.Change(500, Timeout.Infinite);

    private void Track(DownloadItem item, int? at = null)
    {
        lock (_gate) _items.Insert(at ?? _items.Count, item);
        item.StatusChanged += OnStatusChanged;
        item.DetailsChanged += i =>
        {
            ScheduleSave();
            Pump(); // a download that is only being checked no longer takes a place
            ItemDetailsChanged?.Invoke(i);
        };
        item.Progress += i =>
        {
            ItemProgress?.Invoke(i);
            RefreshKeepAwake(); // once a second per running download: notices the 5 minutes passing and battery saver
        };
    }

    private void OnStatusChanged(DownloadItem item)
    {
        ScheduleSave();
        Pump();
        RefreshKeepAwake(); // after Pump: the download it just started counts
        ItemChanged?.Invoke(item);
        if (item.Status == DownloadStatus.Completed) ItemCompleted?.Invoke(item);
    }

    /// <summary>Start queued downloads, oldest first, while slots are free. Safe to call from any thread.</summary>
    private void Pump()
    {
        lock (_gate)
        {
            if (_closing) return;
            if (_pumping)
            {
                _pumpAgain = true;
                return;
            }
            _pumping = true;
            _pumpAgain = false;
        }
        while (true)
        {
            var items = Items;
            // Count transferring downloads plus ones just started but not yet connecting.
            var running = items.Count(i => (i.IsActive && !i.Verifying) || (i.Status == DownloadStatus.Queued && i.IsRunning));
            foreach (var item in items)
            {
                if (running >= Settings.MaxConcurrent) break;
                if (item.Status != DownloadStatus.Queued || item.IsRunning) continue;
                running++;
                _ = item.StartAsync();
            }
            lock (_gate)
            {
                if (_closing || !_pumpAgain)
                {
                    _pumping = false;
                    return;
                }
                _pumpAgain = false;
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }
}
