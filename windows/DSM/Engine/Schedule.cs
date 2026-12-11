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
    public static bool On(Days days, DayOfWeek day) => (days & (Days)(1 << (int)day)) != 0;

    /// <summary>The most recent start at or before <paramref name="now"/>, or null (none in the last week, or no start).</summary>
    public static DateTime? StartDue(ScheduleSettings s, DateTime now) => s.StartEnabled ? Recent(s, s.StartTime, now) : null;

    /// <summary>The stop that belongs to a start: the first stop time after it.</summary>
    public static DateTime? StopFor(ScheduleSettings s, DateTime start)
    {
        if (!s.StopEnabled) return null;
        var sameDay = start.Date + s.StopTime.ToTimeSpan();
        return sameDay > start ? sameDay : sameDay.AddDays(1);
    }

    /// <summary>The most recent stop at or before <paramref name="now"/>, or null.</summary>
    public static DateTime? StopDue(ScheduleSettings s, DateTime now)
    {
        if (!s.StopEnabled) return null;
        if (!s.StartEnabled) return Recent(s, s.StopTime, now);
        // A stop follows its start by less than a day, so it is the stop of the latest start, or of the one before.
        var at = now;
        for (var i = 0; i < 2; i++)
        {
            if (Recent(s, s.StartTime, at) is not { } start) return null;
            if (StopFor(s, start) is { } stop && stop <= now) return stop;
            at = start.AddTicks(-1);
        }
        return null;
    }

    /// <summary>The next start after <paramref name="now"/>, or null.</summary>
    public static DateTime? NextStart(ScheduleSettings s, DateTime now) => s.StartEnabled ? Next(s, s.StartTime, now) : null;

    /// <summary>The next stop after <paramref name="now"/>, or null.</summary>
    public static DateTime? NextStop(ScheduleSettings s, DateTime now)
    {
        if (!s.StopEnabled) return null;
        if (!s.StartEnabled) return Next(s, s.StopTime, now);
        // The stop of a start that already happened, or of the next one.
        if (Recent(s, s.StartTime, now) is { } start && StopFor(s, start) is { } stop && stop > now) return stop;
        return Next(s, s.StartTime, now) is { } next ? StopFor(s, next) : null;
    }

    private static DateTime? Recent(ScheduleSettings s, TimeOnly time, DateTime now)
    {
        if (s.OnceOn is { } day) return day.ToDateTime(time) is var once && once <= now ? once : null;
        for (var back = 0; back <= 7; back++)
        {
            var date = now.Date.AddDays(-back);
            if (On(s.Days, date.DayOfWeek) && date + time.ToTimeSpan() is var at && at <= now) return at;
        }
        return null;
    }

    private static DateTime? Next(ScheduleSettings s, TimeOnly time, DateTime now)
    {
        if (s.OnceOn is { } day) return day.ToDateTime(time) is var once && once > now ? once : null;
        for (var ahead = 0; ahead <= 7; ahead++)
        {
            var date = now.Date.AddDays(ahead);
            if (On(s.Days, date.DayOfWeek) && date + time.ToTimeSpan() is var at && at > now) return at;
        }
        return null;
    }

    /// <summary>The day a time-only choice means: today if that time is still ahead, otherwise tomorrow.</summary>
    public static DateTime NextTime(TimeOnly time, DateTime now) =>
        now.Date + time.ToTimeSpan() is var today && today > now ? today : today.AddDays(1);

    /// <summary>The limit rule in force at <paramref name="now"/>: the first in the list that covers it, or null.</summary>
    public static LimitRule? LimitAt(IEnumerable<LimitRule> rules, DateTime now) => rules.FirstOrDefault(r => Covers(r, now));

    private static bool Covers(LimitRule rule, DateTime now)
    {
        var time = TimeOnly.FromDateTime(now);
        if (rule.From == rule.To) return On(rule.Days, now.DayOfWeek);
        if (rule.From < rule.To) return time >= rule.From && time < rule.To && On(rule.Days, now.DayOfWeek);
        // Past midnight: the hours before midnight belong to today, the hours after it to the day it began on.
        return (time >= rule.From && On(rule.Days, now.DayOfWeek)) || (time < rule.To && On(rule.Days, now.AddDays(-1).DayOfWeek));
    }

    /// <summary>When the limit in force at <paramref name="now"/> changes next, or null when it doesn't within a week.</summary>
    public static DateTime? LimitChange(IReadOnlyList<LimitRule> rules, DateTime now)
    {
        var current = LimitAt(rules, now)?.BytesPerSecond;
        DateTime? first = null;
        foreach (var rule in rules)
        {
            for (var day = 0; day <= 8; day++)
            {
                foreach (var edge in new[] { rule.From, rule.To, TimeOnly.MinValue }) // midnight: the day itself can end a rule
                {
                    var at = now.Date.AddDays(day) + edge.ToTimeSpan();
                    if (at > now && (first is null || at < first) && LimitAt(rules, at)?.BytesPerSecond != current) first = at;
                }
            }
        }
        return first;
    }

    /// <summary>"01:00", "tomorrow 01:00", "Sat 01:00", "Sat 19 Dec 01:00": a time, with as much of its day as is needed.</summary>
    public static string Describe(DateTime at, DateTime now)
    {
        var days = (at.Date - now.Date).Days;
        return days == 0 ? $"{at:t}" : days == 1 ? $"tomorrow {at:t}" : days is > 1 and < 7 ? $"{at:ddd} {at:t}" : $"{at:ddd} {at:d MMM} {at:t}";
    }

    /// <summary>"every day", "Monday to Friday", "Saturday and Sunday", "Mon, Wed, Fri".</summary>
    public static string Describe(Days days, DayOfWeek first = DayOfWeek.Monday) => days switch
    {
        Days.All => "every day",
        Days.Weekdays => "Monday to Friday",
        Days.Weekend => "Saturday and Sunday",
        Days.None => "no day",
        _ => string.Join(", ", Enumerable.Range(0, 7).Select(i => (DayOfWeek)(((int)first + i) % 7)).Where(d => On(days, d)).Select(d => d.ToString()[..3])),
    };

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
