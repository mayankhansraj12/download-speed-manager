using Dsm.Engine;

namespace Dsm.Tests;

/// <summary>A clock the tests set by hand: nothing waits for real time to pass. Times are given as the wall clock of
/// <see cref="LocalTimeZone"/> shows them (UTC by default, so no test depends on the zone of the PC it runs on).</summary>
internal sealed class ManualClock(DateTime local, TimeZoneInfo? zone = null) : TimeProvider
{
    private readonly TimeZoneInfo _zone = zone ?? TimeZoneInfo.Utc;
    private DateTimeOffset _utc = new(Schedule.ToUtc(local, zone ?? TimeZoneInfo.Utc), TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _utc;

    public override TimeZoneInfo LocalTimeZone => _zone;

    /// <summary>The wall clock now.</summary>
    public DateTime Local => GetLocalNow().DateTime;

    /// <summary>Set the wall clock. A time the zone skips becomes the moment of the jump; a time it has twice, the first.</summary>
    public void Set(DateTime local) => _utc = new(Schedule.ToUtc(local, _zone), TimeSpan.Zero);

    /// <summary>Let real time pass (which is not always the same as the wall clock moving on: see daylight saving).</summary>
    public void Advance(TimeSpan by) => _utc += by;
}
