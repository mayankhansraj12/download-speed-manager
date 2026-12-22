using System.Buffers;
using System.Runtime.ExceptionServices;
using Dsm.Platform;
using Microsoft.Win32.SafeHandles;

namespace Dsm.Engine;

public sealed partial class DownloadItem
{
    private async Task RunAsync(CancellationToken ct)
    {
        _lastTick = Environment.TickCount64;
        _lastTickUtc = default;
        _windowBytes = 0;
        _fatal = null;
        _diskError = null;
        _thin = false;
        _lastDiskCheck = 0;
        lock (_sync)
        {
            _finishing = false;
            _owned = false;
            _before = null;
            _netChangedAt = 0;
            _poke = new(TaskCreationOptions.RunContinuationsAsynchronously); // a nudge from an earlier run says nothing now
        }
        Mark = null;
        ForgetCheck();
        LastTryAt = DateTime.Now;
        using var timer = new System.Threading.Timer(_ => Tick(), null, 1000, 1000);
        NetworkWatch.Changed += OnNetworkChanged;
        try
        {
            await TransferAsync(ct);
        }
        finally
        {
            NetworkWatch.Changed -= OnNetworkChanged;
        }
    }

    private sealed record Before(long Received, long? Size, bool Resumable, string? ETag, string? LastModified);

    private Before? _before; // guarded by _sync: what the download showed before this run asked the server, until the run takes the part over

    /// <summary>The run failed before it touched the part: what is on disk is still the old progress, so show that again.</summary>
    private void PutBack()
    {
        lock (_sync)
        {
            if (_before is not { } old) return;
            Received = old.Received;
            // After a failed start over the server's new values would describe another file than the part that is still there.
            if (_startOver && FileName is not null) (Size, Resumable, ETag, LastModified) = (old.Size, old.Resumable, old.ETag, old.LastModified);
        }
    }

    private async Task TransferAsync(CancellationToken ct)
    {
        try
        {
            SetStatus(DownloadStatus.Connecting);
            await _saveLock.WaitAsync(ct); // a new address being written is read whole
            _saveLock.Release();
            bool startOver;
            lock (_sync) startOver = _startOver;
            // Asked before the server is: progress that can't be read, or is damaged, ends the run here.
            var found = FileName is null || startOver ? null : Trusted(await ReadProgressAsync(ct));
            var saved = found is not null && Got(found) > 0 ? new Expected(found.Size, found.ETag, found.LastModified) : null;
            var info = await ProbeWithPatienceAsync(saved, ct);
            FinalUrl = info.FinalUri;
            lock (_sync)
            {
                _before = new Before(Received, Size, Resumable, ETag, LastModified);
                if (saved is null && !startOver) _segments.Clear(); // nothing is on disk: what this object remembers belongs to nothing
                Size = info.Size;
                Resumable = info.Resumable && info.Size is not null;
                ETag = info.ETag;
                LastModified = info.LastModified;
            }
            _validator = ETag is { } etag && !etag.StartsWith("W/", StringComparison.Ordinal) ? etag : LastModified;
            Adopt(info.Digest, info.DigestSite is null ? ChecksumFrom.Server : ChecksumFrom.Site, info.DigestSite ?? info.FinalUri.Host);

            var name = FileName ?? SuggestedName ?? info.FileName;
            if (Folder.Length == 0)
            {
                Category = Categories.For(name);
                Folder = _folderFor?.Invoke(Category) ?? Native.DownloadsPath();
            }
            System.IO.Directory.CreateDirectory(Folder);

            List<Segment>? segments = null;
            var fresh = FileName is null;
            if (!fresh && !startOver) segments = Fit(Trusted(await ReadProgressAsync(ct))); // read again: the first request can have taken a day
            // Before a name is claimed or a byte of the body is requested: will it fit?
            var onDisk = segments is null ? 0 : Segments.ReceivedBytes(segments);
            var needed = Size is not long size ? 0
                : segments is not null && !IsThin(PartPath) ? 0 // resumed and fully allocated already (FAT32, exFAT)
                : size - onDisk;
            lock (_sync) Received = onDisk; // what the promise counts from until the transfer takes over
            _thin = needed > 0;             // until the .part file says otherwise (below)
            // The check and the promise in one step: two downloads starting together can't both take the same space.
            // Released when the run ends, whatever its result.
            using var promise = DiskSpace.Admit(Folder, Size, needed, this, () => _thin && Size is long s ? Math.Max(0, s - Received) : 0);
            if (fresh) FileName = ClaimName(Folder, Http.FitToFolder(Folder, name));
            if (segments is null)
            {
                await StartAtZeroAsync(ct);
            }
            _thin = !Resumable || IsThin(PartPath);

            using (var file = await OpenPartAsync(ct))
            {
                if (Resumable)
                {
                    segments ??= Segments.Plan(Size!.Value, Connections);
                    lock (_sync)
                    {
                        _segments.Clear();
                        _segments.AddRange(segments);
                        Received = Segments.ReceivedBytes(_segments);
                        _owned = true; // from here on the progress is this run's to save
                        _before = null;
                    }
                    SetStatus(DownloadStatus.Downloading);
                    await SaveStateAsync(force: true);
                    await RunSegmentedAsync(file, ct);
                }
                else
                {
                    lock (_sync) _segments.Clear();
                    SetStatus(DownloadStatus.Downloading);
                    await RunSingleAsync(file, ct);
                }
            }

            // The check below can take minutes. The sidecar says "everything is here" first, so a crash in the middle
            // costs a second check and not a second download.
            await SaveStateAsync(force: true);
            lock (_sync) _finishing = true;
            await _saveLock.WaitAsync(CancellationToken.None); // let an in-flight resume save finish
            _saveLock.Release();

            // Checksum: compared while the file still has its .part name, so nothing opens it by its real name before.
            await VerifyFinishedAsync(ct);

            // Mark of the Web: stamped before the final name exists, then checked by Windows under that name.
            var source = (FinalUrl ?? new Uri(Url)).AbsoluteUri;
            Headers.TryGetValue("referer", out var referrer);
            var stamp = MarkOfTheWeb.Stamp(PartPath, [Url, source, referrer, FirstAddress], source, referrer);
            await MoveIntoPlaceAsync(ct);

            Checking = true;
            var (blocked, result) = await MarkOfTheWeb.CheckAsync(TargetPath!, source, referrer, ct);
            Checking = false;
            if (blocked)
            {
                Mark = MarkResult.Blocked;
                throw new DownloadError(MarkOfTheWeb.Describe(result));
            }
            Mark = stamp is MarkResult.NotSupported or MarkResult.Failed && MarkOfTheWeb.Read(TargetPath!) is not null
                ? MarkResult.Marked // Windows managed what our own write could not
                : stamp;

            StampChecked(); // after the mark: writing it changes the file's time
            ForgetSecrets();
            CompletedAt = DateTime.Now;
            Speed = 0;
            SetStatus(DownloadStatus.Completed);
        }
        catch (Exception ex)
        {
            Checking = false;
            PutBack();
            var stopped = ct.IsCancellationRequested;
            if (!stopped)
            {
                Error = Http.Describe(ex);
                LinkExpired = IsLinkTrouble(ex);
            }
            if (!stopped && SecretsUnreadable && ex is HttpStatusError { Status: 401 or 403 })
                Error += ". The sign-in saved with this download can't be read on this PC or Windows account. Refresh the address from the browser to sign in again.";
            // Discard before the status event, so every listener and the saved list see the reset values.
            if (stopped && _cancelRequested) await DiscardAsync();
            else await SaveStateAsync(force: true);
            Speed = 0;
            SetStatus(stopped ? (_cancelRequested ? DownloadStatus.Cancelled : DownloadStatus.Paused) : DownloadStatus.Error);
        }
    }

    /// <summary>Keep up to <see cref="Connections"/> workers busy; hand tails to idle connections.</summary>
    private async Task RunSegmentedAsync(SafeFileHandle file, CancellationToken ct)
    {
        using var workers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            _limit = Connections;
            _connSpeed = 0;
            _changeCheck = null;
            _retarget = null;
            _gate = null;
            _receivedAtGateEnd = -1;
            _fruitlessWaits = 0;
            _lastProgressAt = Environment.TickCount64; // the quiet-limit clock starts with the transfer
            _lanes.Clear(); // every run finds its networks again: they may be others, and so may their redirect targets
            _ownBytes = 0;
            _lanesWhy = null;
            _ownName = null;
        }

        void Activate(Segment seg, Lane? lane) // caller holds _sync
        {
            seg.Lane = lane;
            seg.Speed = null;
            seg.WindowBytes = 0;
            seg.LastDataAt = 0;
            seg.LastReadAt = 0;
            seg.ActiveSince = Environment.TickCount64;
            _active.Add(seg);
        }

        void Schedule()
        {
            var launch = new List<Segment>();
            var release = new List<CancellationTokenSource>();
            bool idle;
            lock (_sync)
            {
                if (!workers.IsCancellationRequested && _gate is null) // nothing starts while the download waits
                {
                    foreach (var seg in _segments)
                    {
                        if (seg.IsDone || _active.Contains(seg)) continue;
                        if (!TryPlace(out var lane)) break;
                        Activate(seg, lane);
                        launch.Add(seg);
                    }
                    while (TryPlace(out var lane))
                    {
                        var split = Segments.SplitForHelper(_active, HelperSpeed(lane));
                        if (split is null) break;
                        Segments.Insert(_segments, split.Piece);
                        Activate(split.Piece, lane);
                        launch.Add(split.Piece);
                        if (split.Source.IsDone)
                        {
                            // A stalled or failing connection handed over everything: release it now.
                            if (split.Source.Attempt is { } attempt) release.Add(attempt);
                            if (split.Source.Wake is { } wake) release.Add(wake);
                        }
                    }
                }
                idle = _active.Count == 0 && _gate is null; // a waiting download has not finished
            }
            foreach (var cts in release) TryCancel(cts);
            foreach (var seg in launch) _ = Task.Run(() => RunWorker(seg));
            if (idle) finished.TrySetResult();
        }

        async Task RunWorker(Segment seg)
        {
            try
            {
                await WorkerAsync(seg, file, workers.Token);
            }
            catch (Exception ex) when (!workers.IsCancellationRequested)
            {
                Interlocked.CompareExchange(ref _fatal, ex, null);
                TryCancel(workers);
            }
            catch
            {
                // Paused, cancelled, or another worker failed first.
            }
            finally
            {
                lock (_sync) _active.Remove(seg);
                Schedule();
            }
        }

        // Stop every connection and wait for the network or the server, without spending anyone's retry budget.
        Action<WaitReason, Exception>? self = null;
        void ParkAll(WaitReason reason, Exception cause)
        {
            var release = new List<CancellationTokenSource>();
            CancellationToken token;
            bool giveUp;
            lock (_sync)
            {
                // A call from an earlier run, already waiting, the run is ending, or nothing is left running to stop.
                if (!ReferenceEquals(_park, self) || _gate is not null || workers.IsCancellationRequested || _active.Count == 0) return;
                token = workers.Token; // the run can't end while _park is this one: workers is not disposed yet
                // The server answered the last waits, yet nothing was written since: waiting again can't help.
                _fruitlessWaits = Received == _receivedAtGateEnd ? _fruitlessWaits + 1 : 0;
                giveUp = _fruitlessWaits >= FruitlessWaits;
                if (!giveUp)
                {
                    _gate = new object();
                    foreach (var seg in _active)
                    {
                        if (seg.Attempt is { } attempt) release.Add(attempt);
                        if (seg.Wake is { } wake) release.Add(wake);
                    }
                }
            }
            if (giveUp)
            {
                Interlocked.CompareExchange(ref _fatal, cause, null);
                TryCancel(workers);
                return;
            }
            foreach (var cts in release) TryCancel(cts);
            _ = Task.Run(() => GateAsync(reason, cause, token));
        }
        self = ParkAll;

        async Task GateAsync(WaitReason reason, Exception cause, CancellationToken token)
        {
            try
            {
                var info = await WaitUntilReachableAsync(reason, cause, new Expected(Size!.Value, ETag, LastModified), token);
                lock (_sync)
                {
                    if (info is not null) FinalUrl = info.FinalUri; // a redirect target may have expired while waiting
                    foreach (var seg in _segments) seg.Failures = 0; // a network that is back is a new start
                    var now = Environment.TickCount64;
                    _limit = Connections;
                    foreach (var lane in _lanes) lane.Limit = lane.Cap;
                    WakeLanes();
                    _lastCappedAt = now;
                    _lastProgressAt = now;
                    _changeCheck = null;
                    _retarget = null;
                    _receivedAtGateEnd = Received;
                    _gate = null;
                }
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested) Interlocked.CompareExchange(ref _fatal, ex, null);
                TryCancel(workers); // first: a Schedule() between these two lines must not start workers
                lock (_sync) _gate = null;
            }
            Schedule();
        }

        lock (_sync)
        {
            _reschedule = Schedule;
            _park = self;
            _abort = ex =>
            {
                Interlocked.CompareExchange(ref _fatal, ex, null);
                TryCancel(workers);
            };
            var token = workers.Token; // read here: the source is disposed when the run ends
            _join = lane => _ = Task.Run(() => JoinAsync(lane, file, Schedule, token));
            _replan = () => PlanLanes(token);
        }
        try
        {
            Schedule();
            PlanLanes(workers.Token); // the extra networks join while the own route is already downloading
            await finished.Task;
        }
        finally
        {
            lock (_sync)
            {
                _reschedule = null;
                _park = null;
                _abort = null;
                _join = null;
                _replan = null;
            }
            TryCancel(workers); // ends a check of a network that is still running; the part file closes after this
            Lane[] used;
            lock (_sync) used = [.. _lanes];
            LetGo(used);
        }

        if (_fatal is { } fatal) ExceptionDispatchInfo.Throw(fatal);
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (!_segments.All(s => s.IsDone)) throw new DownloadError("Stopped before every segment finished", retryable: true);
        }
    }

    /// <summary>
    /// One connection working through a segment. A connection that has trouble hands its range back to
    /// the pool while others are still writing; the file fails only when a connection is out of options
    /// and is either alone or nothing has been written for <see cref="QuietLimitMs"/>.
    /// </summary>
    private async Task WorkerAsync(Segment seg, SafeFileHandle file, CancellationToken ct)
    {
        while (true)
        {
            long before;
            Uri? target;
            Lane? lane;
            lock (_sync)
            {
                if (seg.IsDone || _gate is not null) return; // done, or the download waits: the range goes back to the pool
                lane = seg.Lane;
                if (lane is { State: not LaneState.Active }) return; // its network was closed: another one takes the range
                before = seg.Received;
                target = lane is null ? FinalUrl : lane.FinalUrl;
            }
            try
            {
                await FetchRangeAsync(seg, file, target, lane, ct);
                lock (_sync)
                {
                    if (seg.Received == before && !seg.IsDone)
                        throw new DownloadError("Server closed the connection without sending data", retryable: true);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (ex is StorageError) throw; // the disk, not the network: every connection would hit the same wall
                bool done, stalled, recycled, parked;
                lock (_sync)
                {
                    done = seg.IsDone;
                    stalled = seg.Stalled;
                    seg.Stalled = false;
                    recycled = seg.Recycled;
                    seg.Recycled = false;
                    parked = _gate is not null;
                }
                if (done) return;       // another connection took over the rest of this segment
                if (parked) return;     // the download is waiting: this range goes back to the pool and nothing is counted
                if (lane is not null)   // an extra network's trouble is its own: none of the rules below is asked
                {
                    if (GuestTrouble(lane, seg, ex, stalled, recycled, before)) return;
                    continue;
                }
                if (recycled) continue; // replaced after a network change or a wake: reconnect at once, nothing is counted

                if (stalled)
                {
                    // Recycled by the stall detector: reconnect right away. An attempt that received nothing
                    // counts, so a server that never sends data is given up on in the end.
                    int empty;
                    // Bytes read but held back by the speed limit are not silence: only a socket that gave nothing counts.
                    lock (_sync) empty = seg.Received == before && seg.LastReadAt < seg.AttemptStart ? ++seg.Failures : 0;
                    if (empty <= MaxRetries) continue;
                    if (OthersAreWriting()) { HandBack(); return; }
                    throw new DownloadError("The server stopped sending data");
                }

                var range = ex is RangeReplyError;
                if (range && await RemoteChangedAsync(ct))
                {
                    // Behind a sign-in page every reply looks like another file. Don't believe it while Windows says there is no internet.
                    if (NetworkWatch.State is NetState.Offline or NetState.NoInternet)
                    {
                        Park(WaitReason.Network, new DownloadError(SignInPage));
                        return;
                    }
                    throw new DownloadError(FileChanged);
                }

                if (ex is HttpStatusError { Status: 429 or 503 } && OwnConnections > 1)
                {
                    HandBack(); // the server caps connections per client; not a failure of this range
                    return;
                }

                // The redirect target refuses: its signature may have run out, and the download's own address may hand out a fresh one.
                if (ex is HttpStatusError && await FreshTargetAsync(target, ct)) continue;

                var transport = Http.IsTransport(ex);
                var reason = !transport ? WaitReason.None
                    : NetworkWatch.State is NetState.Offline or NetState.NoInternet || Http.IsNoRoute(ex) ? WaitReason.Network
                    : WaitReason.Server;
                if (reason == WaitReason.Network && QuietFor(NetQuietMs))
                {
                    Park(reason, ex); // no network: stop every connection and wait, without spending the retry budget
                    return;
                }

                int failures;
                lock (_sync) failures = ++seg.Failures;
                var refused = !range && !Http.IsRetryable(ex);
                var spent = failures > MaxRetries;
                if ((range || refused || spent) && OthersAreWriting())
                {
                    HandBack(); // the others carry on; this range is tried again when a connection is free
                    return;
                }
                if (spent && transport)
                {
                    Park(reason, ex); // where 1.2.1 failed the download: wait, for a bounded time, and continue by itself
                    return;
                }
                if (refused || spent) throw; // alone, or nothing written for QuietLimitMs: the download fails

                using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct); // a takeover or a network event can end the wait early
                lock (_sync)
                {
                    if (_gate is not null) return; // parked while this connection was deciding: nothing would wake it
                    seg.Wake = wake;
                }
                try { await Task.Delay(Backoff(failures), wake.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* woken by a takeover or a network event */ }
                finally { lock (_sync) seg.Wake = null; }
            }
        }
    }

    private async Task FetchRangeAsync(Segment seg, SafeFileHandle file, Uri? target, Lane? lane, CancellationToken ct)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct); // stall detector / takeover cancel this
        long from, to;
        bool parked;
        lock (_sync)
        {
            seg.Attempt = attempt;
            seg.AttemptStart = Environment.TickCount64;
            from = seg.Start + seg.Received;
            to = seg.End;
            parked = _gate is not null;
        }
        if (parked) attempt.Cancel(); // parked after the worker looked: the wait couldn't see this attempt yet
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            // The redirect target is asked directly: the sign-in stays with the site the download was added for.
            // An extra network sends the validator its own route gave it, and its reply is held against that one.
            var (response, finalUri) = await Http.GetAsync(target ?? new Uri(Url), Headers, from, to, lane is null ? _validator : lane.Validator,
                attempt.Token, credentialsFor: new Uri(Url), via: lane?.Link);
            using (response)
            {
                var code = (int)response.StatusCode;
                if (code >= 400 && code != 416) throw new HttpStatusError(code, finalUri.Host);
                // Nothing from a reply that doesn't fit is written.
                Http.CheckRange(response, from, Size!.Value, lane is null ? ETag : lane.ETag, lane is null ? LastModified : lane.LastModified);

                await using var stream = await response.Content.ReadAsStreamAsync(attempt.Token);
                while (true)
                {
                    var read = await stream.ReadAsync(buffer, attempt.Token);
                    if (read == 0) break;
                    lock (_sync) seg.LastReadAt = Environment.TickCount64;
                    await _limiter.TakeAsync(read, attempt.Token);
                    if (_global is not null) await _global.TakeAsync(read, attempt.Token);

                    long position;
                    int count;
                    lock (_sync)
                    {
                        position = seg.Start + seg.Received;
                        var room = seg.End - position + 1; // End shrinks when another connection takes the tail
                        if (room <= 0) break;
                        count = (int)Math.Min(read, room);
                        seg.Inflight = count;
                    }
                    try
                    {
                        if (WriteFault?.Invoke(this, position) is { } injected) throw injected;
                        await RandomAccess.WriteAsync(file, buffer.AsMemory(0, count), position, CancellationToken.None);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw DiskSpace.WriteFailed(ex, Folder); }
                    lock (_sync)
                    {
                        // Together: a split in between would hand over bytes that are written already, and they would count twice.
                        seg.Inflight = 0;
                        seg.Received += count;
                        seg.WindowBytes += count;
                        seg.LastDataAt = Environment.TickCount64;
                        seg.Failures = 0;
                        _lastProgressAt = seg.LastDataAt;
                        Received += count;
                        _windowBytes += count;
                        if (lane is null) _ownBytes += count;
                        else Count(lane, count);
                        if (seg.IsDone) break;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            lock (_sync)
            {
                seg.Inflight = 0; // a write that failed
                if (seg.Attempt == attempt) seg.Attempt = null;
            }
        }
    }

    /// <summary>Servers without range support: one connection, restarted from zero after a failure.</summary>
    private async Task RunSingleAsync(SafeFileHandle file, CancellationToken ct)
    {
        var seg = new Segment { Start = 0, End = long.MaxValue - 1 };
        lock (_sync)
        {
            _limit = 1;
            seg.ActiveSince = Environment.TickCount64;
            _active.Add(seg);
        }
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var failures = 0;
            var fruitless = 0;
            long furthest = 0;
            while (true)
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lock (_sync)
                {
                    seg.Attempt = attempt;
                    seg.AttemptStart = Environment.TickCount64;
                    seg.Received = 0;
                    seg.Stalled = false;
                    seg.Recycled = false;
                    Received = 0;
                }
                // One connection writes the file from its first byte to its last, in order: it is hashed on the way.
                var kinds = Wanted();
                using var hashing = new Disposer<System.Security.Cryptography.IncrementalHash>(
                    [.. kinds.Select(k => System.Security.Cryptography.IncrementalHash.CreateHash(Checksums.Hash(k)))]);
                try
                {
                    RandomAccess.SetLength(file, 0);
                    var (response, finalUri) = await Http.GetAsync(new Uri(Url), Headers, null, null, null, attempt.Token);
                    using (response)
                    {
                        if ((int)response.StatusCode >= 400) throw new HttpStatusError((int)response.StatusCode, finalUri.Host);
                        Adopt(Checksums.FromHeaders(response, whole: (int)response.StatusCode == 200), ChecksumFrom.Server, finalUri.Host);
                        // This transfer always starts at zero, so its own reply is the truth: adopt a size that changed since the probe.
                        if (response.Content.Headers.ContentLength is long length && length != Size) Size = length;
                        await using var stream = await response.Content.ReadAsStreamAsync(attempt.Token);
                        while (true)
                        {
                            var read = await stream.ReadAsync(buffer, attempt.Token);
                            if (read == 0) break;
                            await _limiter.TakeAsync(read, attempt.Token);
                            if (_global is not null) await _global.TakeAsync(read, attempt.Token);
                            if (Interlocked.Exchange(ref _diskError, null) is { } full) throw full; // outside the try below: it is an IOException itself
                            try
                            {
                                if (WriteFault?.Invoke(this, seg.Received) is { } injected) throw injected;
                                await RandomAccess.WriteAsync(file, buffer.AsMemory(0, read), seg.Received, CancellationToken.None);
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw DiskSpace.WriteFailed(ex, Folder); }
                            foreach (var hasher in hashing.Items) hasher.AppendData(buffer, 0, read);
                            lock (_sync)
                            {
                                seg.Received += read;
                                seg.WindowBytes += read;
                                seg.LastDataAt = Environment.TickCount64;
                                Received += read;
                                _windowBytes += read;
                            }
                        }
                    }
                    if (Size is long size && Received < size)
                        throw new DownloadError("Connection closed before the file finished", retryable: true);
                    Size = Received;
                    _inline = kinds.Zip(hashing.Items, (k, h) => (k, Hex: Convert.ToHexString(h.GetHashAndReset()).ToLowerInvariant()))
                        .ToDictionary(p => p.k, p => p.Hex);
                    return;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    if (ex is StorageError) throw; // the disk, not the network: never retried
                    bool recycled;
                    lock (_sync) recycled = seg.Recycled;
                    if (recycled) continue; // replaced after a wake or a network change: not a failure
                    if (!Http.IsRetryable(ex)) throw;
                    var transport = Http.IsTransport(ex);
                    var offline = transport && (NetworkWatch.State is NetState.Offline or NetState.NoInternet || Http.IsNoRoute(ex));
                    if (offline || (transport && failures + 1 > MaxRetries))
                    {
                        // Waits that end with the server answering, after which no attempt got further than before: give up.
                        long reached;
                        lock (_sync) reached = seg.Received;
                        if (reached > furthest)
                        {
                            furthest = reached;
                            fruitless = 0;
                        }
                        else if (++fruitless >= FruitlessWaits)
                        {
                            throw;
                        }
                        // Wait for the network or the server, then start again from zero. Null: the server answers
                        // with an HTTP error, which the next attempt reports.
                        lock (_sync)
                        {
                            if (seg.Attempt == attempt) seg.Attempt = null; // no connection is open while waiting
                        }
                        await WaitUntilReachableAsync(offline ? WaitReason.Network : WaitReason.Server, ex, null, ct);
                        failures = 0;
                        continue;
                    }
                    if (++failures > MaxRetries) throw;
                    await Task.Delay(Backoff(failures), ct);
                }
                finally
                {
                    lock (_sync)
                    {
                        if (seg.Attempt == attempt) seg.Attempt = null;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            lock (_sync) _active.Remove(seg);
        }
    }

    /// <summary>Another connection is working, and some connection wrote a byte within <see cref="QuietLimitMs"/>.</summary>
    private bool OthersAreWriting()
    {
        lock (_sync) return _active.Count > 1 && Environment.TickCount64 - _lastProgressAt <= QuietLimitMs;
    }

    private TimeSpan Backoff(int failures) =>
        TimeSpan.FromMilliseconds(Math.Min(RetryCap.TotalMilliseconds, RetryBase.TotalMilliseconds * Math.Pow(2, failures)));

    /// <summary>Open the part for the transfer. Others may read it, but not write. Tried again for a while: Properties, looking at the
    /// progress, can have it open for a moment too.</summary>
    private async Task<SafeFileHandle> OpenPartAsync(CancellationToken ct)
    {
        SafeFileHandle? file = null;
        if (await Json.TryPatientlyAsync(() =>
            {
                file = File.OpenHandle(PartPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);
                return Task.CompletedTask;
            }, Json.Patience, ct) is { } problem)
            throw new DownloadError($"{Json.Why(problem, "the part already downloaded")} Nothing was lost: resume to try again.");
        return file!;
    }

    /// <summary>Pre-size the empty .part as a sparse file when the size is known.
    /// Where sparse files don't exist (FAT32, exFAT) the whole length is allocated here, and a full drive shows at once.</summary>
    private static void PreparePartFile(FileStream stream, long? size, string folder)
    {
        if (size is > 0)
        {
            Native.TryMarkSparse(stream.SafeFileHandle);
            try { stream.SetLength(size.Value); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { throw DiskSpace.WriteFailed(ex, folder); }
        }
    }

    /// <summary>The file takes space only as it is written (sparse). False for a fully allocated file, or when unknown.</summary>
    private static bool IsThin(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.SparseFile); }
        catch { return false; }
    }

    /// <summary>Reserve "name.ext", then "name (1).ext", … by creating the .part file exclusively.</summary>
    private static string ClaimName(string folder, string name)
    {
        foreach (var candidate in Candidates(name))
        {
            var target = Path.Join(folder, candidate);
            if (File.Exists(target)) continue;
            try
            {
                using (new FileStream(target + ".part", FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            }
            catch (IOException) when (File.Exists(target + ".part"))
            {
                // Someone else holds this name; try the next one.
                continue;
            }
            try
            {
                Json.Remove(target + ".part.dsm"); // left behind by a part that is gone: it must never describe the new one
                return candidate;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(target + ".part"); // it can't be removed now: leave the name to it
            }
        }
        throw new DownloadError($"No free file name for {name}");
    }

    private static IEnumerable<string> Candidates(string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        yield return name;
        for (var i = 1; i < 1000; i++) yield return $"{stem} ({i}){ext}";
    }

    /// <summary>Give the finished part its real name, or the next free one when that was taken meanwhile. The download has the new
    /// name only once the file has it: until then the part and its progress are found under the old one.</summary>
    private async Task MoveIntoPlaceAsync(CancellationToken ct)
    {
        var (part, meta, name) = (PartPath, MetaPath, FileName!);
        if (await Json.TryPatientlyAsync(() =>
            {
                name = Candidates(FileName!).FirstOrDefault(IsFree) ?? throw new DownloadError($"No free file name for {FileName}");
                File.Move(part, Path.Join(Folder, name)); // never over another file: a name taken in this moment is another try
                return Task.CompletedTask;
            }, Json.Patience, ct) is { } problem)
            throw new DownloadError($"The finished file can't get its name{(Json.InUse(problem) ? " because another program is using it." : $": {Json.Reason(problem)}")} {(Resumable ? "Nothing was lost: resume to try again." : "Resume to download it again: the server can't continue a download.")}");
        FileName = name;
        TryDelete(meta);

        // A name with a part or a progress file belongs to another download, except this one's own.
        bool IsFree(string candidate)
        {
            var target = Path.Join(Folder, candidate);
            return !Path.Exists(target) && (candidate == FileName || (!Path.Exists(target + ".part") && !Path.Exists(target + ".part.dsm")));
        }
    }

    /// <summary>Disposes each of its items.</summary>
    private sealed class Disposer<T>(T[] items) : IDisposable where T : IDisposable
    {
        public T[] Items => items;

        public void Dispose()
        {
            foreach (var item in items) item.Dispose();
        }
    }
}
