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

    /// <summary>Count bytes written over an extra network. Caller holds _sync.</summary>
    private static void Count(Lane lane, int bytes)
    {
        lane.WindowBytes += bytes;
        lane.Bytes += bytes;
        lane.Failures = 0;
        if (lane.Link.Metered) Interlocked.Add(ref _meteredBytes, bytes);
    }
}
