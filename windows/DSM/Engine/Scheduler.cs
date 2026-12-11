using Dsm.Platform;

namespace Dsm.Engine;

/// <summary>
/// Carries out the schedule: starts and pauses the queue at its times, starts single downloads at theirs, and applies the
/// speed limit of the hour.
/// It has no timer of its own. Call <see cref="Tick"/> about once a second, always from the same thread (the app: the UI
/// thread, which also owns the settings). Each call reads the clock and compares it with what was already dealt with, so
/// a PC that slept, a clock that was changed and a tick that came late are all the same case: "what is due now?".
/// </summary>
public sealed class Scheduler
{
    /// <summary>A clock that went back by more than this was wrong, or the PC travelled: what was dealt with "later than now" is forgotten.
    /// Less than this is a daylight-saving hour or a correction, and nothing runs twice because of it (cron's rule).</summary>
    internal static readonly TimeSpan ClockJump = TimeSpan.FromHours(3);

    private readonly DownloadQueue _queue;
    private readonly Action _save;
    private string? _shape;      // the schedule's times and days at the last tick; null: take them as they are
    private bool _ticked;        // false until the first tick
    private Run? _run;           // set while downloads the schedule started are under way
    private long? _limitTold;    // the scheduled limit that was last announced (-1: none)

    private sealed record Run(DateTime? Until);

    /// <param name="save">Called after a tick that changed the schedule's notes (what was dealt with), at most once per tick.</param>
    public Scheduler(DownloadQueue queue, Action? save = null)
    {
        _queue = queue;
        _save = save ?? (() => { });
    }

    /// <summary>What the schedule did, in a sentence. <c>notice</c>: worth a notification when no window of the app is in front.</summary>
    public event Action<string, bool>? Said;

    /// <summary>True while downloads the schedule started are under way.</summary>
    public bool Running => _run is not null;

    private DateTime Now => _queue.Now;

    public void Tick()
    {
        var s = _queue.Settings.Schedule;
        var now = Now;
        var changed = false;
        // An edited schedule counts from now: nothing that was due before the edit runs because of the edit.
        var shape = $"{s.StartEnabled} {s.StartTime} {s.StopEnabled} {s.StopTime} {s.Days} {s.OnceOn}";
        var first = !_ticked;
        _ticked = true;
        if (_shape is not null && shape != _shape)
        {
            s.LastStart = s.LastStop = now;
            _run = null;
            changed = true;
        }
        _shape = shape;

        // The clock went back a long way: what was "dealt with" lies in the future now and would hold the schedule up until then.
        if (s.LastStart - now > ClockJump) (s.LastStart, changed) = (now, true);
        if (s.LastStop - now > ClockJump) (s.LastStop, changed) = (now, true);

        var stop = Schedule.StopDue(s, now) is { } stopAt && !(s.LastStop >= stopAt) ? stopAt : (DateTime?)null;
        var start = Schedule.StartDue(s, now) is { } startAt && !(s.LastStart >= startAt) ? startAt : (DateTime?)null;

        // Downloads with a start time of their own. "Not before": one found late (the PC slept, the app wasn't running) starts now.
        var started = _queue.Items.Where(i => i.StartAt <= now).ToList();
        foreach (var item in started) _queue.Resume(item);
        if (started.Count > 0) Say(started.Count == 1 ? $"Started {started[0].DisplayName} at its start time." : $"Started {started.Count} downloads at their start time.", true);

        var starting = false;
        if (start is { } due)
        {
            s.LastStart = due;
            changed = true;
            var until = Schedule.StopFor(s, due);
            // In time: before its stop; or, with no stop, a one-time start whenever it is found, a weekly one within the limit.
            starting = until is { } end ? now < end : s.OnceOn is not null || now - due <= TimeSpan.FromMinutes(Math.Max(1, s.LateStartMinutes));
            if (starting)
            {
                var count = _queue.ResumeAll();
                // Downloads that were running already are the schedule's from here on, like the ones it started.
                var busy = count > 0 || Busy();
                _run = busy ? new Run(until) : null;
                var what = count == 1 ? "1 download" : count > 1 ? $"{count} downloads" : "the downloads were already running";
                Say(busy ? $"Scheduled start: {what}{(until is { } e ? $", until {Schedule.Describe(e, now)}" : "")}." : "Scheduled start: there was nothing to download.", true);
            }
            else
            {
                Say($"The scheduled start at {Schedule.Describe(due, now)} was missed: the PC was asleep or off, or the app wasn't running.", false);
            }
        }

        if (stop is { } over)
        {
            s.LastStop = over;
            changed = true;
            // Nothing to stop: on the first tick (nothing ran before the app started), and when a later start has just begun.
            var moot = first || (starting && start > over);
            if (!moot && Busy())
            {
                Say("Scheduled stop: the downloads are paused.", true);
                _ = StopAsync();
            }
            if (!moot) _run = null;
        }

        // The speed limit of the hour. Every tick, so nothing depends on catching the moment a rule begins or ends.
        var rule = Schedule.LimitAt(s.Limits, now);
        _queue.SetScheduledLimit(rule?.BytesPerSecond);
        var told = rule?.BytesPerSecond ?? -1;
        if (_limitTold is { } before && before != told)
            Say(rule is null ? "The scheduled speed limit has ended." : rule.BytesPerSecond == 0 ? "Scheduled: no speed limit now." : $"Scheduled speed limit: {Dsm.Ui.Format.Limit(rule.BytesPerSecond)}.", false);
        _limitTold = told;

        // A one-time schedule that is over unchecks itself.
        if (s.OnceOn is { } day)
        {
            var onceStart = s.StartEnabled ? day.ToDateTime(s.StartTime) : (DateTime?)null;
            var onceStop = !s.StopEnabled ? null : onceStart is { } from ? Schedule.StopFor(s, from) : day.ToDateTime(s.StopTime);
            if ((onceStart is null || s.LastStart >= onceStart) && (onceStop is null || s.LastStop >= onceStop))
            {
                s.StartEnabled = s.StopEnabled = false;
                s.OnceOn = null;
                _shape = null; // not an edit by the user: the next tick takes the new shape as it is
                changed = true;
            }
        }

        if (changed) _save();
    }

    /// <summary>Something is running or waits for a slot.</summary>
    private bool Busy() => _queue.Items.Any(i => i.IsRunning || i.Status == DownloadStatus.Queued);

    private async Task StopAsync()
    {
        try
        {
            await _queue.PauseAllAsync();
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "Scheduled stop");
        }
    }

    /// <summary>A listener's problem must not stop the schedule in the middle of a tick, before its notes are saved.</summary>
    private void Say(string text, bool notice)
    {
        try { Said?.Invoke(text, notice); }
        catch (Exception ex) { ErrorLog.Write(ex, "Schedule notice"); }
    }

    /// <summary>What the schedule will do next, for the status bar: "Next start tomorrow 01:00", "Scheduled downloads run until 07:00", "".</summary>
    public string Status()
    {
        var s = _queue.Settings.Schedule;
        var now = Now;
        if (_run is { } run) return run.Until is { } until ? $"Scheduled downloads run until {Schedule.Describe(until, now)}" : "Scheduled downloads are running";
        if (Schedule.NextStart(s, now) is { } next) return $"Next start {Schedule.Describe(next, now)}";
        if (Schedule.NextStop(s, now) is { } stop) return $"Pauses at {Schedule.Describe(stop, now)}";
        return "";
    }
}
