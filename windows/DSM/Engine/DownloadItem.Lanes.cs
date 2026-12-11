using System.Net;
using System.Net.Sockets;
using Dsm.Platform;
using Microsoft.Win32.SafeHandles;

namespace Dsm.Engine;

/// <summary>What an extra network of a download is doing. Joining: being checked. Resting: it failed and is tried again
/// later. Refused: the server doesn't give this file over it; not tried again in this run. Gone: Windows no longer has it.</summary>
public enum LaneState { Joining, Active, Resting, Refused, Gone }

/// <summary>One network of a running download, for the windows. Own: the route Windows chooses, which every download has.</summary>
public readonly record struct LaneInfo(string Name, bool Own, bool Metered, LaneState State, string? Reason, int Connections, double Speed, long Bytes);

/// <summary>An extra network of one run: its own connection limit, speeds, redirect target and validators.</summary>
internal sealed class Lane(NetLink link, int cap)
{
    public NetLink Link { get; } = link;
    public LaneState State = LaneState.Joining;
    public int Cap = cap;          // the most connections it may run
    public int Limit;              // what the server allows right now; a 429 lowers it, as for the download's own connections
    public long LastCappedAt;
    public int Failures;           // connections in a row that ended without writing a byte
    public int Rests;
    public long RestUntil;
    public string? Reason;
    public Uri? FinalUrl;          // where the download's address leads over this network; may differ from the own route's
    public string? ETag, LastModified, Validator;
    public double Speed, ConnSpeed;
    public long WindowBytes, Bytes;
    public long BytesAtJoin;       // Bytes when it last passed its check
    public bool Held;              // this lane keeps its network's client alive (Http.Hold)
}

public sealed partial class DownloadItem
{
    /// <summary>All the connections of one download, over every network together.</summary>
    internal const int MaxConnectionsInAll = 64;

    /// <summary>Extra networks are used when at least this much is still to come: below it the check costs more than it saves.</summary>
    internal static long LaneMinBytes = 16 * 1024 * 1024;

    /// <summary>Bytes written over metered networks since the app started, by every download together.</summary>
    public static long MeteredBytes => Interlocked.Read(ref _meteredBytes);
    private static long _meteredBytes;

    /// <summary>Tests: something went wrong in the code that looks after extra networks. Never set in a healthy run.</summary>
    internal static Exception? LaneFault;

    private static void NoteLaneFault(Exception ex) => LaneFault ??= ex; // the first one is the one to read

    /// <summary>An extra network is used when the own route alone would still need at least this long. A slow network is
    /// found out by the takeover of slow tails, which needs two or three seconds to notice it: on a download that is nearly
    /// done, that is a loss.</summary>
    internal static double LaneMinSeconds = 10;

    // Fields, so tests can shorten them; the app never changes them.
    internal int LaneFailures = 3;               // connections in a row without a byte before a network is rested
    internal long LaneRestMs = 30_000;           // first rest, doubled each time
    internal long LaneRestCapMs = 300_000;
    internal TimeSpan LaneJoinTimeout = TimeSpan.FromSeconds(20);
    internal int LaneSampleBytes = 16 * 1024;
    internal int LaneSamplesSame = 2;            // samples compared when both routes' validators agree
    internal int LaneSamplesNone = 8;            // ... when they have nothing in common to compare
    internal long LaneSampleWaitMs = 10_000;     // how long a check waits for the own route to put its first bytes on disk

    private readonly List<Lane> _lanes = [];     // guarded by _sync: the extra networks of this run, in the order they came
    private Action<Lane>? _join;                 // guarded by _sync: set while the segmented transfer runs
    private Action? _replan;                     // guarded by _sync: set while the segmented transfer runs
    private long _ownBytes;                      // guarded by _sync: written over the own route in this run
    private string? _lanesWhy;                   // guarded by _sync: why no extra network is used, when one was wanted
    private string? _ownName;                    // guarded by _sync: the adapter Windows' own route uses, when that is known

    /// <summary>This download uses the route Windows chooses and nothing else, whatever Options says.</summary>
    public bool OneNetwork { get; private set; }

    public void SetOneNetwork(bool only)
    {
        lock (_sync) OneNetwork = only;
        LookAtNetworks();
    }

    /// <summary>Options or a speed limit changed: a running download looks at its networks again.</summary>
    public void LookAtNetworks()
    {
        Action? replan;
        lock (_sync) replan = _replan;
        replan?.Invoke();
    }

    /// <summary>What the own route is called while Windows' choice of adapter is not known.</summary>
    public const string OwnRouteName = "Windows' own route";

    /// <summary>How many networks carry this download right now: the own route and every extra one in use.</summary>
    public int Networks
    {
        get
        {
            lock (_sync)
            {
                var count = 1;
                foreach (var lane in _lanes) if (lane.State == LaneState.Active) count++;
                return count;
            }
        }
    }

    /// <summary>Why no extra network is used although Options asks for it; null when one is, or none was wanted.</summary>
    public string? NetworksNote { get { lock (_sync) return _lanesWhy; } }

    /// <summary>The networks of this run: the own route first, then every extra one with what became of it.</summary>
    public LaneInfo[] SnapshotLanes()
    {
        lock (_sync)
        {
            var others = 0.0;
            foreach (var lane in _lanes) if (lane.State == LaneState.Active) others += lane.Speed;
            var list = new List<LaneInfo> { new(_ownName ?? OwnRouteName, true, false, LaneState.Active, null, ActiveOn(null), Math.Max(0, Speed - others), _ownBytes) };
            foreach (var lane in _lanes)
                list.Add(new LaneInfo(lane.Link.Name, false, lane.Link.Metered, lane.State, lane.Reason, ActiveOn(lane), lane.Speed, lane.Bytes));
            return [.. list];
        }
    }

    /// <summary>Connections working over <paramref name="lane"/> (null: the own route). Caller holds _sync.</summary>
    private int ActiveOn(Lane? lane)
    {
        var count = 0;
        foreach (var seg in _active) if (ReferenceEquals(seg.Lane, lane)) count++;
        return count;
    }

    /// <summary>Where the next connection goes: the own route while it has room, then the extra network with the most
    /// room. False when all are full. Caller holds _sync.</summary>
    private bool TryPlace(out Lane? lane)
    {
        lane = null;
        // The own route keeps at least one connection, as always, unless an extra network is at work: then it may rest
        // altogether after trouble (HandBack), and is tried again with one connection every RecoverMs (Tick).
        if (ActiveOn(null) < Math.Max(_limit, AnyLaneActive() ? 0 : 1)) return true;
        var most = 0;
        foreach (var candidate in _lanes)
        {
            if (candidate.State != LaneState.Active) continue;
            var room = candidate.Limit - ActiveOn(candidate);
            if (room > most)
            {
                most = room;
                lane = candidate;
            }
        }
        return lane is not null;
    }

    /// <summary>An extra network is checked and in use. Caller holds _sync.</summary>
    private bool AnyLaneActive()
    {
        foreach (var lane in _lanes) if (lane.State == LaneState.Active) return true;
        return false;
    }

    /// <summary>The network may be back: the lanes that rest are checked again now. Caller holds _sync.</summary>
    private void WakeLanes()
    {
        foreach (var lane in _lanes)
        {
            if (lane.State != LaneState.Resting) continue;
            lane.RestUntil = 0;
            lane.Rests = 0;
        }
    }

    /// <summary>The speed a new connection on this lane can expect: what its own connections manage, when that is known.</summary>
    private double HelperSpeed(Lane? lane) => lane is { ConnSpeed: > 0 } ? Math.Max(lane.ConnSpeed, MinHelperSpeed) : HelperSpeed();

    /// <summary>Look at the networks: close the lanes whose network is no longer offered, and check the new ones. Runs on a pool thread; the transfer never waits for it.</summary>
    private void PlanLanes(CancellationToken token) => _ = Task.Run(async () =>
    {
        try
        {
            long left;
            bool one, any;
            Uri url;
            Action<Lane>? join;
            lock (_sync)
            {
                left = (Size ?? 0) - Received;
                one = OneNetwork;
                url = FinalUrl ?? new Uri(Url);
                join = _join;
                any = _lanes.Exists(l => l.State != LaneState.Gone);
            }
            if (join is null) return; // the transfer ended meanwhile
            // With little left a new network is not worth its check. One that is in use already stays in use.
            var add = left >= LaneMinBytes;
            IReadOnlyList<NetLink> links = [];
            string? why = one ? "this download was told to use one network" : null, own = null;
            if (!one && (add || any) && (NetLinks.Enabled || NetLinks.Override is not null))
            {
                IPAddress? server = null;
                if (NetLinks.Override is null)
                {
                    try
                    {
                        var all = IPAddress.TryParse(url.Host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(url.Host, token);
                        server = all.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                    }
                    catch (SocketException) { /* no name, no extra network: the own route reports it */ }
                }
                (links, why, own) = NetLinks.ExtraFor(url, server, _limiter.Rate > 0 || _global is { Rate: > 0 });
            }
            var close = new List<Lane>();
            var start = new List<Lane>();
            lock (_sync)
            {
                _lanesWhy = why;
                _ownName = own;
                WakeLanes(); // something about the networks changed: a lane that rests is worth another look
                foreach (var lane in _lanes)
                    if (lane.State != LaneState.Gone && !links.Any(l => l.Key == lane.Link.Key)) close.Add(lane);
                var cap = Math.Max(1, Math.Min(Connections, (MaxConnectionsInAll - Connections) / Math.Max(1, links.Count)));
                foreach (var link in links)
                {
                    if (_lanes.Find(l => l.Link.Key == link.Key && l.State != LaneState.Gone) is { } known)
                    {
                        known.Cap = cap; // one network more or fewer: the 64 are shared out again
                        known.Limit = Math.Min(known.Limit, cap);
                        continue;
                    }
                    if (!add) continue;
                    var lane = new Lane(link, cap) { Held = true };
                    Http.Hold(link); // here, under the lock: the end of the run lets go of exactly the lanes it finds
                    _lanes.Add(lane);
                    start.Add(lane);
                }
            }
            foreach (var lane in close) Close(lane, LaneState.Gone, why ?? "it is no longer available");
            foreach (var lane in start) join(lane);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { /* paused or cancelled */ }
        catch (Exception ex)
        {
            NoteLaneFault(ex);
            ErrorLog.Write(ex, "Networks of a download"); // the download itself is not touched
        }
    });

    /// <summary>The check before an extra network carries a byte of this file: the same address, asked over that network,
    /// must give the same file by the rules a new address has to pass (size, ranges, validators, bytes already on disk).</summary>
    private async Task JoinAsync(Lane lane, SafeFileHandle file, Action schedule, CancellationToken token)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(LaneJoinTimeout);
            var info = await Http.ProbeAsync(new Uri(Url), Headers, limit.Token, via: lane.Link);
            long size;
            string? etag, lastModified;
            lock (_sync) (size, etag, lastModified) = (Size!.Value, ETag, LastModified);
            if (IsWebPageReply(info) && !IsWebPageName(DisplayName))
            {
                Close(lane, LaneState.Refused, "it answers with a web page instead of the file (it may need a sign-in)");
                return;
            }
            if (!info.Resumable || info.Size != size)
            {
                Close(lane, LaneState.Refused, "the server gives a different file over it");
                return;
            }
            var match = Http.CompareValidators(etag, lastModified, info.ETag, info.LastModified);
            if (match == ValidatorMatch.Differ)
            {
                Close(lane, LaneState.Refused, "the server gives another version of the file over it");
                return;
            }
            // Bytes the own route already wrote, read again over this network. Waits for the first of them.
            var wanted = match == ValidatorMatch.Same ? LaneSamplesSame : LaneSamplesNone;
            var waited = System.Diagnostics.Stopwatch.StartNew();
            List<Segments.Sample> plan;
            while (true)
            {
                plan = Segments.SamplePlan(SnapshotSegments(), wanted, LaneSampleBytes);
                if (plan.Count == wanted && plan.All(s => s.Length == LaneSampleBytes)) break; // every sample, whole: nothing less is a check
                if (waited.ElapsedMilliseconds > LaneSampleWaitMs)
                {
                    Close(lane, LaneState.Resting, "nothing was on disk yet to compare with");
                    return;
                }
                await Task.Delay(100, token);
            }
            var ifRange = info.ETag is { } tag && !tag.StartsWith("W/", StringComparison.Ordinal) ? tag : info.LastModified;
            foreach (var sample in plan)
            {
                var local = new byte[sample.Length];
                for (var done = 0; done < local.Length;)
                {
                    var read = await RandomAccess.ReadAsync(file, local.AsMemory(done), sample.Start + done, token);
                    if (read == 0) throw new IOException("The part file is shorter than its progress says.");
                    done += read;
                }
                // The download's own address, not the redirect target: the sign-in stays with the site it was given for.
                var remote = await Http.ReadRangeAsync(new Uri(Url), Headers, sample.Start, sample.Length, size, ifRange,
                    info.ETag, info.LastModified, limit.Token, via: lane.Link);
                if (!remote.AsSpan().SequenceEqual(local))
                {
                    Close(lane, LaneState.Refused, "the server sends other bytes over it");
                    return;
                }
            }
            // Worth it only when enough of the download is left, by the own route's speed. That speed is measured once a second.
            for (var tries = 0; LaneMinSeconds > 0 && tries < 15 && Speed <= 0; tries++) await Task.Delay(100, token);
            double speed;
            long left;
            lock (_sync) (speed, left) = (Speed, size - Received);
            if (speed > 0 && left / speed < LaneMinSeconds)
            {
                Close(lane, LaneState.Resting, "the download is nearly done");
                return;
            }
            lock (_sync)
            {
                if (lane.State != LaneState.Joining) return; // closed while it was checked
                lane.FinalUrl = info.FinalUri;
                lane.ETag = info.ETag;
                lane.LastModified = info.LastModified;
                lane.Validator = ifRange;
                lane.Limit = lane.Cap;
                lane.Failures = 0;
                lane.BytesAtJoin = lane.Bytes;
                lane.Reason = null;
                lane.State = LaneState.Active;
            }
            schedule();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Paused, cancelled or finished.
        }
        catch (ObjectDisposedException) when (token.IsCancellationRequested)
        {
            // The part file was closed: the transfer ended.
        }
        catch (Exception ex) when (ex is HttpStatusError { Retryable: false } or RangeReplyError)
        {
            Close(lane, LaneState.Refused, ex is HttpStatusError status
                ? $"the server refuses this download over it (HTTP {status.Status})"
                : "the server gives a different file over it");
        }
        catch (Exception ex) when (Http.IsTransport(ex) || ex is HttpStatusError)
        {
            Close(lane, LaneState.Resting, Http.Describe(ex));
        }
        catch (Exception ex)
        {
            NoteLaneFault(ex);
            ErrorLog.Write(ex, "Checking a network");
            Close(lane, LaneState.Refused, "it couldn't be checked");
        }
    }

    /// <summary>A connection over an extra network ended badly. Never the file's trouble: nothing is counted against
    /// the range, the download doesn't wait and can't fail for it. True: the range goes back to the pool.
    /// False: connect again over the same network at once.</summary>
    private bool GuestTrouble(Lane lane, Segment seg, Exception ex, bool stalled, bool recycled, long before)
    {
        LaneState? close = null;
        string? reason = null;
        lock (_sync)
        {
            if (lane.State != LaneState.Active) return true; // closed while this connection ran
            if (recycled) return false;                      // replaced after a wake or a network change
            var mine = ActiveOn(lane);
            if (ex is HttpStatusError { Status: 429 or 503 } && mine > 1)
            {
                lane.Limit = mine - 1; // the server caps connections per client address: this network's cap, nobody else's
                lane.LastCappedAt = Environment.TickCount64;
                return true;
            }
            var wrote = seg.Received > before;
            if (stalled && wrote) return false; // went quiet after delivering: a new connection, as on the own route
            lane.Failures = wrote ? 1 : lane.Failures + 1;
            var refused = ex is RangeReplyError or HttpStatusError { Retryable: false };
            if (ex is HttpStatusError gone && refused && lane.Bytes > lane.BytesAtJoin)
            {
                // It delivered, and is refused now: its redirect target may have run out. The next check asks the
                // download's own address again; a network refused straight after a check is not checked a third time.
                close = LaneState.Resting;
                reason = $"the server stopped accepting it (HTTP {gone.Status})";
            }
            else if (refused)
            {
                close = LaneState.Refused;
                reason = ex is HttpStatusError status ? $"the server refuses this download over it (HTTP {status.Status})"
                    : "the server gives a different file over it";
            }
            else if (Http.FindNetLinkError(ex) is not null || lane.Failures >= LaneFailures)
            {
                close = LaneState.Resting;
                reason = stalled ? "it stopped delivering" : Http.Describe(ex);
            }
        }
        if (close is { } state) Close(lane, state, reason!);
        return true;
    }

    /// <summary>Stop using a network: end its connections, whose ranges go back to the pool for the others.</summary>
    private void Close(Lane lane, LaneState state, string reason)
    {
        var release = new List<CancellationTokenSource>();
        Action? reschedule;
        lock (_sync)
        {
            if (lane.State is LaneState.Refused or LaneState.Gone) return; // final for this run
            lane.State = state;
            lane.Reason = reason;
            lane.Speed = 0;
            lane.ConnSpeed = 0;
            if (state == LaneState.Resting)
            {
                lane.Rests++;
                lane.RestUntil = Environment.TickCount64 + Math.Min(LaneRestCapMs, LaneRestMs << Math.Min(lane.Rests - 1, 10));
            }
            foreach (var seg in _active)
            {
                if (!ReferenceEquals(seg.Lane, lane)) continue;
                if (seg.Attempt is { } attempt) release.Add(attempt);
                if (seg.Wake is { } wake) release.Add(wake);
            }
            reschedule = _reschedule;
        }
        foreach (var cts in release) TryCancel(cts);
        if (state == LaneState.Gone) LetGo([lane]);
        reschedule?.Invoke();
    }

    /// <summary>These lanes no longer need their networks' clients. Also called for every lane when the transfer ends.</summary>
    private void LetGo(IReadOnlyList<Lane> lanes)
    {
        var free = new List<NetLink>();
        lock (_sync)
        {
            foreach (var lane in lanes)
            {
                if (!lane.Held) continue;
                lane.Held = false;
                free.Add(lane.Link);
            }
        }
        foreach (var link in free) Http.Release(link);
    }

    /// <summary>Count bytes written over an extra network. Caller holds _sync.</summary>
    private static void Count(Lane lane, int bytes)
    {
        lane.WindowBytes += bytes;
        lane.Bytes += bytes;
        lane.Failures = 0;
        if (lane.Link.Metered) Interlocked.Add(ref _meteredBytes, bytes);
    }

    /// <summary>Once a second, inside <see cref="Tick"/> and its lock: each lane's speeds, its limit after a 429,
    /// and the lanes whose rest is over.</summary>
    private void TickLanes(long now, double seconds, List<Lane> rejoin)
    {
        foreach (var lane in _lanes)
        {
            if (lane.State == LaneState.Resting && now >= lane.RestUntil)
            {
                lane.State = LaneState.Joining;
                rejoin.Add(lane);
                continue;
            }
            if (lane.State != LaneState.Active) continue;
            var instant = lane.WindowBytes / seconds;
            lane.WindowBytes = 0;
            lane.Speed = lane.Speed > 0 ? lane.Speed * 0.7 + instant * 0.3 : instant;
            var measured = new List<double>();
            foreach (var seg in _active)
                if (ReferenceEquals(seg.Lane, lane) && seg.Speed is double speed) measured.Add(speed);
            if (measured.Count >= 1)
            {
                measured.Sort();
                var median = measured[measured.Count / 2];
                lane.ConnSpeed = lane.ConnSpeed > 0 ? lane.ConnSpeed * 0.8 + median * 0.2 : median;
            }
            if (lane.Limit < lane.Cap && now - lane.LastCappedAt > RecoverMs)
            {
                lane.Limit++; // does the server take one more connection from this address now?
                lane.LastCappedAt = now;
            }
        }
    }
}
