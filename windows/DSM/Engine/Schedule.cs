namespace Dsm.Engine;

/// <summary>What to do when the downloads have finished.</summary>
public enum WhenDone { Nothing, ExitApp, Sleep, Hibernate, ShutDown }

/// <summary>
/// The arithmetic of the schedule. Every time here is local time as the wall clock shows it (no offset, no zone), so a
/// daylight-saving change needs no rule of its own: a time the clock skips is due as soon as the clock is past it, and a
/// time the clock shows twice is one time.
/// </summary>
public static class Schedule
{
    /// <summary>A wall-clock time as UTC. A time the clock skips is the moment the clock jumps; a time it shows twice is the first.</summary>
    public static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        var skipped = 0;
        while (zone.IsInvalidTime(local) && skipped < 180)
        {
            local = local.AddMinutes(-1);
            skipped++;
        }
        if (skipped > 0) return TimeZoneInfo.ConvertTimeToUtc(local, zone).AddMinutes(1);
        return zone.IsAmbiguousTime(local) ? DateTime.SpecifyKind(local - zone.GetAmbiguousTimeOffsets(local).Max(), DateTimeKind.Utc)
            : TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }
}
