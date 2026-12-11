namespace Dsm.Engine;

/// <summary>Days of the week as flags: bit n is <see cref="DayOfWeek"/> n (Sunday is 0).</summary>
[Flags]
public enum Days
{
    None = 0, Sunday = 1, Monday = 2, Tuesday = 4, Wednesday = 8, Thursday = 16, Friday = 32, Saturday = 64,
    Weekdays = 62, Weekend = 65, All = 127,
}

/// <summary>What to do when the downloads have finished.</summary>
public enum WhenDone { Nothing, ExitApp, Sleep, Hibernate, ShutDown }

/// <summary>A speed limit for part of the day. It replaces the overall limit during its hours.</summary>
public sealed class LimitRule
{
    public Days Days { get; set; } = Days.All;  // the days it begins on
    public TimeOnly From { get; set; } = new(9, 0);
    public TimeOnly To { get; set; } = new(18, 0); // at or before From: it runs past midnight. Equal to From: the whole day
    public long BytesPerSecond { get; set; }       // 0 = no limit during these hours
}

/// <summary>The schedule, as settings.json stores it.</summary>
public sealed class ScheduleSettings
{
    public bool StartEnabled { get; set; }
    public TimeOnly StartTime { get; set; } = new(1, 0);
    public bool StopEnabled { get; set; }
    public TimeOnly StopTime { get; set; } = new(7, 0);

    /// <summary>The days the start happens on (a stop follows its start, also past midnight). With no start: the days of the stop.</summary>
    public Days Days { get; set; } = Days.All;

    /// <summary>Set: once only, on this day, instead of <see cref="Days"/>. Cleared, with the two boxes, when it is over.</summary>
    public DateOnly? OnceOn { get; set; }

    /// <summary>After a run the schedule started.</summary>
    public WhenDone WhenDone { get; set; }

    /// <summary>Ask Windows to wake the PC from sleep shortly before a start.</summary>
    public bool Wake { get; set; }

    public List<LimitRule> Limits { get; set; } = [];

    /// <summary>No box in Options: on a weekly schedule without a stop time, a start found this much too late is skipped.</summary>
    public int LateStartMinutes { get; set; } = 60;

    /// <summary>The start and the stop that were dealt with last (local time, as on the wall clock). Written by the app.</summary>
    public DateTime? LastStart { get; set; }
    public DateTime? LastStop { get; set; }

    /// <summary>True while downloads the schedule started are under way. Written by the app; read when it starts, to
    /// continue a run that a restart of Windows cut short.</summary>
    public bool RunOpen { get; set; }
}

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
