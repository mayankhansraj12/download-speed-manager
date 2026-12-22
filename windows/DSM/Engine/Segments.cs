namespace Dsm.Engine;

/// <summary>An inclusive byte range [Start, End] of the file and how much of it is written.</summary>
public sealed class Segment
{
    public long Start { get; set; }
    public long End { get; set; }
    public long Received { get; set; }

    // Runtime state while a connection works on the segment (guarded by the download's lock).
    internal double? Speed;
    internal long WindowBytes;
    internal long Inflight;
    internal long ActiveSince;
    internal long LastDataAt;
    internal long LastReadAt; // bytes arrived from the socket, even if the speed limit still holds them back
    internal long AttemptStart;
    internal CancellationTokenSource? Attempt;
    internal CancellationTokenSource? Wake;
    internal bool Stalled;
    internal bool Recycled; // replaced after a network change or a wake: not a failure
    internal int Failures; // attempts in a row that wrote nothing; stays with the range when it goes back to the pool
    internal Lane? Lane;   // the extra network this connection uses; null: the route Windows chooses

    public long Length => End - Start + 1;
    public long Remaining => Math.Max(0, Length - Received);
    public bool IsDone => Remaining == 0;
}

/// <summary>Plain segment data for the resume file and the UI.</summary>
public sealed record SegmentState(long Start, long End, long Received);

public static class Segments
{
    public const long MinSegment = 1024 * 1024; // smallest initial slice worth its own connection
    public const long MinPiece = 32 * 1024;     // smallest tail worth handing to another connection

    public sealed record Split(Segment Piece, Segment Source);

    /// <summary>Divide <paramref name="size"/> bytes into at most <paramref name="connections"/> equal segments.</summary>
    public static List<Segment> Plan(long size, int connections, long minSegment = MinSegment)
    {
        var segments = new List<Segment>();
        if (size <= 0) return segments;
        var count = (int)Math.Max(1, Math.Min(connections, Math.Max(1, size / minSegment)));
        var size1 = size / count;
        long start = 0;
        for (var i = 0; i < count; i++)
        {
            var end = i == count - 1 ? size - 1 : start + size1 - 1;
            segments.Add(new Segment { Start = start, End = end });
            start = end + 1;
        }
        return segments;
    }

    /// <summary>
    /// Speed-aware dynamic segmentation for an idle connection: pick the segment expected
    /// to finish last and move its tail to a new connection, cut where both are expected to
    /// finish together (keep / slow = startup + (free - keep) / helper). A stalled
    /// connection keeps nothing; an average one keeps about half. Returns null when a new
    /// connection would not finish meaningfully sooner.
    /// </summary>
    public static Split? SplitForHelper(IEnumerable<Segment> candidates, double helperSpeed,
        double startupSeconds = 0.4, long minPiece = MinPiece)
    {
        var fast = Math.Max(helperSpeed, 1);
        Segment? source = null;
        double latest = 0;
        foreach (var s in candidates)
        {
            var free = s.Remaining - s.Inflight;
            if (free < 2 * minPiece) continue;
            var eta = free / Math.Max(s.Speed ?? fast, 1);
            if (eta > latest)
            {
                source = s;
                latest = eta;
            }
        }
        if (source is null) return null;

        var freeBytes = source.Remaining - source.Inflight;
        var slow = Math.Max(source.Speed ?? fast, 0);
        var keep = slow > 0 ? (long)Math.Round(slow * (startupSeconds * fast + freeBytes) / (slow + fast)) : 0;
        keep = Math.Clamp(keep, 0, freeBytes - minPiece);
        var alone = slow > 0 ? freeBytes / slow : double.PositiveInfinity;
        var together = startupSeconds + (freeBytes - keep) / fast;
        if (together >= alone * 0.8) return null;

        var cut = source.Start + source.Received + source.Inflight + keep;
        var piece = new Segment { Start = cut, End = source.End };
        source.End = cut - 1;
        return new Split(piece, source);
    }

    /// <summary>Insert keeping the list ordered by start offset.</summary>
    public static void Insert(List<Segment> segments, Segment piece)
    {
        var index = segments.FindIndex(s => s.Start > piece.Start);
        if (index < 0) segments.Add(piece);
        else segments.Insert(index, piece);
    }

    /// <summary>A piece of the part on disk to compare with another address.</summary>
    public readonly record struct Sample(long Start, int Length);

    /// <summary>Which bytes of the part on disk to compare with a new address: the head of the file, the ends of the three
    /// longest downloaded runs (where new data will be appended), then random places. Every sample lies inside downloaded bytes.</summary>
    public static List<Sample> SamplePlan(IEnumerable<SegmentState> segments, int count, int length = 16 * 1024, Func<long, long>? random = null)
    {
        random ??= Random.Shared.NextInt64;
        // Runs of downloaded bytes, [Start, End): a finished segment joins the run of the one after it.
        var runs = new List<(long Start, long End)>();
        foreach (var s in segments.OrderBy(s => s.Start))
        {
            var got = Math.Clamp(s.Received, 0, s.End - s.Start + 1);
            if (got == 0) continue;
            if (runs.Count > 0 && runs[^1].End == s.Start) runs[^1] = (runs[^1].Start, s.Start + got);
            else runs.Add((s.Start, s.Start + got));
        }
        var total = runs.Sum(r => r.End - r.Start);
        var picks = new List<Sample>();
        if (total == 0 || count <= 0) return picks;
        bool Overlaps(long start, int len) => picks.Any(p => start < p.Start + p.Length && p.Start < start + len);
        void Add(long start, int len)
        {
            if (picks.Count < count && !picks.Contains(new Sample(start, len))) picks.Add(new Sample(start, len));
        }
        if (runs[0].Start == 0) Add(0, (int)Math.Min(length, runs[0].End));
        foreach (var r in runs.OrderByDescending(r => r.End - r.Start).Take(3))
        {
            var len = (int)Math.Min(length, r.End - r.Start);
            Add(r.End - len, len);
        }
        for (var tries = 0; picks.Count < count && tries < count * 8; tries++)
        {
            var at = random(total); // the at-th downloaded byte…
            var run = runs[0];
            foreach (var r in runs)
            {
                run = r;
                if (at < r.End - r.Start) break; // …is in this run
                at -= r.End - r.Start;
            }
            var len = (int)Math.Min(length, run.End - run.Start);
            var start = Math.Min(run.Start + at, run.End - len); // clamped inside its run
            if (!Overlaps(start, len)) Add(start, len); // a byte compared twice says nothing new
        }
        return picks;
    }

    /// <summary>The smallest piece of a sparse file that Windows can tell was written.</summary>
    private const long Unit = 64 * 1024;

    /// <summary>What a sparse part really holds: a "received" range with a place in it that was never written belongs to other
    /// data (1.9.1 could leave the progress of a part it had emptied), and is received only up to there. The last unit before
    /// that place may be half written, so it doesn't count either, and neither does the last unit of the other ranges.
    /// The same list when every received byte was written.</summary>
    /// <param name="written">The ranges that were written, in order, [Start, End).</param>
    /// <param name="isEmpty">Is a place really empty (start, length)? When it holds data after all, the file system's answer
    /// can't be used, and nothing is taken away.</param>
    public static List<SegmentState> OnlyWritten(List<SegmentState> segments, IReadOnlyList<(long Start, long End)> written, Func<long, int, bool> isEmpty)
    {
        var ends = new List<long>();
        var holes = false;
        foreach (var s in segments)
        {
            var (at, end) = (s.Start, s.Start + s.Received);
            var next = end; // where the written part after the hole begins
            foreach (var range in written)
            {
                if (range.End <= at) continue;
                if (range.Start > at)
                {
                    next = Math.Min(end, range.Start);
                    break;
                }
                at = range.End;
                if (at >= end) break;
            }
            if (at < end)
            {
                if (!isEmpty(at, (int)Math.Min(Unit, next - at))) return segments;
                holes = true;
            }
            ends.Add(Math.Min(at, end));
        }
        if (!holes) return segments;
        return [.. segments.Select((s, i) => s.Received == 0 ? s : s with { Received = Math.Max(0, (ends[i] - 1) / Unit * Unit - s.Start) })];
    }

    /// <summary>A range without a byte in it: a connection that had received nothing handed over all of it (<see cref="SplitForHelper"/>).
    /// It says nothing about the file. 1.9.1 saved such ranges.</summary>
    private static bool IsEmpty(SegmentState s) => s.End == s.Start - 1;

    /// <summary>1.9.1 could hand over the end of a range just after it was written. The range then says that it received more than its
    /// length, by at most one write. Those bytes are in the file, and the range after it counts them itself.</summary>
    private const long OneWrite = 64 * 1024;

    /// <summary>The ranges that have a length, with no more received than that: what is saved, shown and continued.</summary>
    public static List<SegmentState> Tidy(IEnumerable<SegmentState> segments) =>
        [.. segments.Where(s => !IsEmpty(s)).Select(s => s.Received > s.End - s.Start + 1 ? s with { Received = s.End - s.Start + 1 } : s)];

    public static long ReceivedBytes(IEnumerable<Segment> segments) =>
        segments.Sum(s => Math.Min(s.Received, s.Length));

    /// <summary>Segments loaded from a resume file must tile [0, size) exactly. Empty ranges between them don't matter,
    /// and one may have received a little more than its length (<see cref="Tidy"/>).</summary>
    public static bool AreValid(IReadOnlyList<SegmentState>? segments, long size)
    {
        if (segments is null || segments.Count == 0) return false;
        long expected = 0;
        foreach (var s in segments.OrderBy(s => s.Start))
        {
            if (IsEmpty(s) && s.Start >= 0 && s.Start <= size && s.Received is >= 0 and <= OneWrite) continue; // its place in the order is a matter of chance: it starts where the next one does
            var length = s.End - s.Start + 1;
            if (s.Start != expected || s.End < s.Start || s.Received < 0 || s.Received > length + OneWrite) return false;
            expected = s.End + 1;
        }
        return expected == size;
    }
}
