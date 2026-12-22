using Dsm.Platform;

namespace Dsm.Engine;

/// <summary>
/// Carries out the schedule: starts and pauses the queue at its times, starts single downloads at theirs, and applies the
/// speed limit of the hour, and says when the action after the last download is due.
/// It has no timer of its own. Call <see cref="Tick"/> about once a second, always from the same thread (the app: the UI
/// thread, which also owns the settings). Each call reads the clock and compares it with what was already dealt with, so
/// a PC that slept, a clock that was changed and a tick that came late are all the same case: "what is due now?".
/// </summary>
public sealed class Scheduler : IDisposable
{
    /// <summary>The PC is woken this long before a start, so the network is up when the start comes.</summary>
    internal static readonly TimeSpan WakeLead = TimeSpan.FromSeconds(30);

    /// <summary>A clock that went back by more than this was wrong, or the PC travelled: what was dealt with "later than now" is forgotten.
    /// Less than this is a daylight-saving hour or a correction, and nothing runs twice because of it (cron's rule).</summary>
    internal static readonly TimeSpan ClockJump = TimeSpan.FromHours(3);

    private readonly DownloadQueue _queue;
    private readonly Action _save;
    private string? _shape;      // the schedule's times and days at the last tick; null: take them as they are
    private bool _ticked;        // false until the first tick
    private bool _lookedBack;    // false until the run that a restart cut short was looked at, which needs the list
    private bool _waited;        // a start came while the list couldn't be read
    private Run? _run;           // set while downloads the schedule started are under way
    private long? _limitTold;    // the scheduled limit that was last announced (-1: none)
    private int _endedLast;      // 1 when the latest change of any download was "finished" or "failed" by itself
    private WhenDone _armed;

    private sealed record Run(DateTime? Until);

    /// <summary>A scheduler for <paramref name="queue"/>. It listens for downloads that end, and does nothing else until the first <see cref="Tick"/>.</summary>
    /// <param name="save">Called after a tick that changed the schedule's notes (what was dealt with), at most once per tick.</param>
    public Scheduler(DownloadQueue queue, Action? save = null)
    {
        _queue = queue;
        _save = save ?? (() => { });
        _queue.ItemChanged += OnItemChanged;
    }

    /// <summary>What the schedule did, in a sentence. <c>notice</c>: worth a notification when no window of the app is in front.</summary>
    public event Action<string, bool>? Said;

    /// <summary>The action after the downloads is due, and why. The listener checks whether it may happen, and counts down.</summary>
    public event Action<WhenDone, string>? ActionDue;

    /// <summary>"When downloads finish", chosen for this once in the menu. Not saved; back to Nothing once it was due.</summary>
    public WhenDone Armed
    {
        get => _armed;
        set
        {
            _armed = value;
            Volatile.Write(ref _endedLast, 0); // downloads that ended before the choice was made don't count
        }
    }

    /// <summary>True while downloads the schedule started are under way.</summary>
    public bool Running => _run is not null;

    /// <summary>When Windows was last asked to wake the PC (UTC), or null. For Options and tests.</summary>
    public DateTime? WakeAtUtc { get; private set; }

    private DateTime Now => _queue.Now;

    public void Tick()
    {
        var s = _queue.Settings.Schedule;
        var now = Now;
        if (_queue.Settings.Unread)
        {
            // The schedule can't be read yet. It waits, as if the app started later. What was added keeps its own start time.
            StartAtTheirTimes(now);
            AfterTheLast();
            return;
        }
        // Without the downloads there is nothing to start: a start isn't noted as done and a run not as ended until the list is
        // there. A stop, the limit of the hour and the wake timer don't need it.
        var held = _queue.Unread;
        var changed = false;
        // An edited schedule counts from now: nothing that was due before the edit runs because of the edit.
        var shape = $"{s.StartEnabled} {s.StartTime} {s.StopEnabled} {s.StopTime} {s.Days} {s.OnceOn}";
        var first = !_ticked;
        _ticked = true;
        if (_shape is not null && shape != _shape)
        {
            s.LastStart = s.LastStop = now;
            _run = null;
            s.RunOpen = _waited = false;
            changed = true;
        }
        _shape = shape;

        // The clock went back a long way: what was "dealt with" lies in the future now and would hold the schedule up until then.
        if (s.LastStart - now > ClockJump) (s.LastStart, changed) = (now, true);
        if (s.LastStop - now > ClockJump) (s.LastStop, changed) = (now, true);

        var noted = s.LastStart; // the start that was dealt with before this tick: the one an unfinished run began with
        var stop = Schedule.StopDue(s, now) is { } stopAt && !(s.LastStop >= stopAt) ? stopAt : (DateTime?)null;
        var start = Schedule.StartDue(s, now) is { } startAt && !(s.LastStart >= startAt) ? startAt : (DateTime?)null;

        StartAtTheirTimes(now);

        var starting = false;
        if (held)
        {
            _waited |= start is not null;
        }
        else if (start is { } due)
        {
            s.LastStart = due;
            changed = true;
            var until = Schedule.StopFor(s, due);
            // In time: before its stop; or, with no stop, a one-time start whenever it is found, a weekly one within the limit.
            starting = until is { } end ? now < end : s.OnceOn is not null || now - due <= TimeSpan.FromMinutes(Math.Max(1, s.LateStartMinutes));
            if (starting)
            {
                Volatile.Write(ref _endedLast, 0);
                var count = _queue.ResumeAll();
                // Downloads that were running already are the schedule's from here on, like the ones it started.
                var busy = count > 0 || Busy();
                _run = busy ? new Run(until) : null;
                var what = count == 1 ? "1 download" : count > 1 ? $"{count} downloads" : "the downloads were already running";
                Say(busy ? $"Scheduled start: {what}{(until is { } e ? $", until {Schedule.Describe(e, now)}" : "")}." : "Scheduled start: there was nothing to download.", true);
            }
            else
            {
                Say($"The scheduled start at {Schedule.Describe(due, now)} was missed: {(_waited ? "the download list couldn't be read" : "the PC was asleep or off, or the app wasn't running")}.", false);
            }
            _waited = false;
        }

        // A run that a restart of Windows or a crash cut short continues when the app is back, while its time lasts.
        // (Exiting the app ends a run: see EndRun. The downloads came back paused, as every interrupted download does.)
        if (!_lookedBack && !held && s.RunOpen && _run is null && noted is { } began)
        {
            var until = Schedule.StopFor(s, began);
            if (until is { } end ? now < end : now - began < TimeSpan.FromHours(24))
            {
                Volatile.Write(ref _endedLast, 0);
                var count = _queue.ResumeAll();
                if (count > 0 || Busy())
                {
                    _run = new Run(until);
                    Say($"The scheduled downloads continue{(until is { } e ? $", until {Schedule.Describe(e, now)}" : "")}.", true);
                }
            }
        }

        _lookedBack |= !held;

        if (stop is { } over)
        {
            s.LastStop = over;
            changed = true;
            // Nothing to stop: on the first tick (nothing ran before the app started), and when a later start has just begun, or
            // will when the list is there.
            var moot = first || ((starting || held) && start > over);
            if (!moot && Busy())
            {
                var action = Following();
                _armed = WhenDone.Nothing;
                Say("Scheduled stop: the downloads are paused.", true);
                _ = StopAsync(action);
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

        AfterTheLast();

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

        // Ask Windows to wake the PC for the next start, when that was asked for: the schedule's, or a download's own.
        DateTime? wake = null;
        if (s.Wake)
        {
            var next = Schedule.NextStart(s, now);
            foreach (var item in _queue.Items)
                if (item.StartAt is { } at && at > now && (next is null || at < next)) next = at;
            if (next is { } local) wake = Schedule.ToUtc(local, _queue.Clock.LocalTimeZone) - WakeLead;
        }
        WakeAtUtc = WakeTimer.Request(wake, _queue.Clock.GetUtcNow().UtcDateTime);

        // Saved, so that a run survives a restart of Windows.
        if (!held && s.RunOpen != (_run is not null)) (s.RunOpen, changed) = (_run is not null, true);
        if (changed) _save();
    }

    /// <summary>Downloads with a start time of their own. "Not before": one found late (the PC slept, the app wasn't running) starts now.</summary>
    private void StartAtTheirTimes(DateTime now)
    {
        var started = _queue.Items.Where(i => i.StartAt <= now).ToList();
        foreach (var item in started) _queue.Resume(item);
        if (started.Count > 0) Say(started.Count == 1 ? $"Started {started[0].DisplayName} at its start time." : $"Started {started.Count} downloads at their start time.", true);
    }

    /// <summary>The last download ended by itself and nothing is left running or waiting for a slot.</summary>
    private void AfterTheLast()
    {
        if (Volatile.Read(ref _endedLast) != 1 || Busy()) return;
        Volatile.Write(ref _endedLast, 0);
        var action = Following();
        _armed = WhenDone.Nothing;
        _run = null;
        if (action != WhenDone.Nothing) Due(action, "All downloads have finished.");
    }

    /// <summary>The app is exiting because the user said so: what is running is no longer "the schedule's", and the next
    /// start of the app continues nothing by itself.</summary>
    public void EndRun()
    {
        _run = null;
        if (!_queue.Settings.Schedule.RunOpen) return;
        _queue.Settings.Schedule.RunOpen = false;
        _save();
    }

    /// <summary>Something is running or waits for a slot.</summary>
    private bool Busy() => _queue.Items.Any(i => i.IsRunning || i.Status == DownloadStatus.Queued);

    /// <summary>What follows the downloads now: the choice in the menu, else the schedule's own for a run it started.</summary>
    private WhenDone Following() =>
        _armed != WhenDone.Nothing ? _armed : _run is not null ? _queue.Settings.Schedule.WhenDone : WhenDone.Nothing;

    private async Task StopAsync(WhenDone action)
    {
        try
        {
            await _queue.PauseAllAsync();
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "Scheduled stop");
        }
        if (action != WhenDone.Nothing) Due(action, "The scheduled time is over and the downloads are paused.");
    }

    /// <summary>A listener's problem must not stop the schedule in the middle of a tick, before its notes are saved.</summary>
    private void Say(string text, bool notice)
    {
        try { Said?.Invoke(text, notice); }
        catch (Exception ex) { ErrorLog.Write(ex, "Schedule notice"); }
    }

    private void Due(WhenDone action, string why)
    {
        try { ActionDue?.Invoke(action, why); }
        catch (Exception ex) { ErrorLog.Write(ex, "After the downloads"); }
    }

    /// <summary>Raised on background threads. Only the kind of the latest change is kept: a pause, a start or a new download
    /// overwrites "ended", so the action never follows a pause by hand, and "ended" waits until the queue is idle.</summary>
    private void OnItemChanged(DownloadItem item) =>
        Volatile.Write(ref _endedLast, item.Status is DownloadStatus.Completed or DownloadStatus.Error ? 1 : 0);

    /// <summary>What the schedule will do next, for the status bar: "Next start tomorrow 01:00", "Scheduled downloads run until
    /// 07:00, then hibernate", "".</summary>
    public string Status()
    {
        var s = _queue.Settings.Schedule;
        var now = Now;
        var parts = new List<string>();
        if (_run is { } run) parts.Add(run.Until is { } until ? $"Scheduled downloads run until {Schedule.Describe(until, now)}" : "Scheduled downloads are running");
        else if (Schedule.NextStart(s, now) is { } next) parts.Add($"Next start {Schedule.Describe(next, now)}");
        else if (Schedule.NextStop(s, now) is { } stop) parts.Add($"Pauses at {Schedule.Describe(stop, now)}");
        if (Following() is var action && action != WhenDone.Nothing) parts.Add($"then {Name(action)}");
        return string.Join(", ", parts);
    }

    /// <summary>"shut down", "hibernate", "sleep", "exit the app".</summary>
    public static string Name(WhenDone action) => action switch
    {
        WhenDone.ExitApp => "exit the app",
        WhenDone.Sleep => "sleep",
        WhenDone.Hibernate => "hibernate",
        WhenDone.ShutDown => "shut down",
        _ => "do nothing",
    };

    /// <summary>Takes the wake timer back: a PC must not wake for an app that isn't running.</summary>
    public void Dispose()
    {
        _queue.ItemChanged -= OnItemChanged;
        WakeAtUtc = WakeTimer.Request(null, _queue.Clock.GetUtcNow().UtcDateTime);
    }
}
