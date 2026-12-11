using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Dsm.Platform;

/// <summary>Asks Windows to wake the PC from sleep or hibernate at a time. One timer for the whole app; it goes when the app
/// exits. Windows decides: the power plan can forbid it ("Allow wake timers"), and a PC that is shut down is never woken.</summary>
public static class WakeTimer
{
    private static readonly object Gate = new();
    private static SafeWaitHandle? _timer;
    private static DateTime? _armed;
    private static DateTime? _refused; // the time Windows said no to: not asked again until the wish changes

    /// <summary>Tests: called instead of Windows with the time (UTC) to arm, or null to disarm; returns success.</summary>
    internal static Func<DateTime?, bool>? Apply;

    /// <summary>Tests: "on battery".</summary>
    internal static Func<bool>? OnBattery;

    /// <summary>The time (UTC) the PC is woken at, or null.</summary>
    public static DateTime? Armed { get { lock (Gate) return _armed; } }

    /// <summary>Arm for <paramref name="utc"/>, or disarm: for null, for a time that has passed, and on battery (a laptop in
    /// a bag must not wake up). Windows is only asked when the wish changes. Returns what is armed now.</summary>
    public static DateTime? Request(DateTime? utc, DateTime utcNow)
    {
        if (utc is { } at && (at <= utcNow || (OnBattery ?? (() => KeepAwake.Power().OnBattery))())) utc = null;
        lock (Gate)
        {
            if (utc != _refused) _refused = null;
            if (utc == _armed || (utc is not null && utc == _refused)) return _armed;
            // A copy with a test data folder arms nothing: it only notes the time, so Options and the tests can show it.
            if ((Apply ?? (AppPaths.RealPower ? System : _ => true))(utc))
            {
                _armed = utc;
            }
            else
            {
                _armed = null;
                _refused = utc;
                ErrorLog.Write(null, "Wake timer: Windows refused, or this PC can't be woken by a timer");
            }
            return _armed;
        }
    }

    /// <summary>Tests: forget what was armed or refused (the class is static).</summary>
    internal static void Reset()
    {
        lock (Gate) _armed = _refused = null;
    }

    /// <summary>The real timer. Only <see cref="Request"/> calls it, and never in a copy with a test data folder.</summary>
    private static bool System(DateTime? utc)
    {
        if (utc is not { } at)
        {
            return _timer is null || Native.CancelWaitableTimer(_timer);
        }
        if (_timer is null)
        {
            var timer = Native.CreateWaitableTimerEx(0, 0, 0, 0x1F0003); // TIMER_ALL_ACCESS
            if (timer.IsInvalid)
            {
                timer.Dispose();
                return false;
            }
            _timer = timer;
        }
        var due = DateTime.SpecifyKind(at, DateTimeKind.Utc).ToFileTimeUtc(); // absolute: it follows the clock if the clock is changed
        Marshal.SetLastPInvokeError(0);
        return Native.SetWaitableTimer(_timer, in due, 0, 0, 0, resume: true) && Marshal.GetLastPInvokeError() != 50; // ERROR_NOT_SUPPORTED: can't be woken
    }
}
