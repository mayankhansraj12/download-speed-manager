using Dsm.Platform;

namespace Dsm.Engine;

/// <summary>What an extra network of a download is doing. Joining: being checked. Resting: it failed and is tried again
/// later. Refused: the server doesn't give this file over it; not tried again in this run. Gone: Windows no longer has it.</summary>
public enum LaneState { Joining, Active, Resting, Refused, Gone }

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
    /// <summary>Bytes written over metered networks since the app started, by every download together.</summary>
    public static long MeteredBytes => Interlocked.Read(ref _meteredBytes);
    private static long _meteredBytes;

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
    private long _ownBytes;                      // guarded by _sync: written over the own route in this run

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
        // The own route keeps at least one connection, as always.
        if (ActiveOn(null) < Math.Max(_limit, 1)) return true;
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

    /// <summary>The speed a new connection on this lane can expect: what its own connections manage, when that is known.</summary>
    private double HelperSpeed(Lane? lane) => lane is { ConnSpeed: > 0 } ? Math.Max(lane.ConnSpeed, MinHelperSpeed) : HelperSpeed();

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
            if (refused)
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
            foreach (var seg in _active)
            {
                if (!ReferenceEquals(seg.Lane, lane)) continue;
                if (seg.Attempt is { } attempt) release.Add(attempt);
                if (seg.Wake is { } wake) release.Add(wake);
            }
            reschedule = _reschedule;
        }
        foreach (var cts in release) TryCancel(cts);
        reschedule?.Invoke();
    }

    /// <summary>Count bytes written over an extra network. Caller holds _sync.</summary>
    private static void Count(Lane lane, int bytes)
    {
        lane.WindowBytes += bytes;
        lane.Bytes += bytes;
        lane.Failures = 0;
        if (lane.Link.Metered) Interlocked.Add(ref _meteredBytes, bytes);
    }
}
