using System.Diagnostics;
using System.Runtime.InteropServices;
using Dsm.Engine;

namespace Dsm.Platform;

/// <summary>Sleep, hibernate and shut down, and the questions asked before any of them: can this PC do it, is someone else
/// signed in, how full is the battery. A copy with a test data folder only pretends, and every test replaces the calls with
/// <see cref="Apply"/>, so nothing but the app the user runs can turn the PC off.</summary>
public static class PowerActions
{
    /// <summary>On battery below this, the PC hibernates where it was asked to sleep: sleep runs on the battery, hibernate doesn't.</summary>
    public const int LowBattery = 20;

    /// <summary>Tests: what the PC "can do", who else "is signed in", and the "battery".</summary>
    internal static Func<(bool Sleep, bool Hibernate)>? CanOverride;
    internal static Func<int>? OtherUsersOverride;
    internal static Func<(bool OnBattery, int Percent)>? BatteryOverride;

    /// <summary>What to do, or why not, and a remark when it differs from what was asked for.</summary>
    public sealed record Verdict(WhenDone Action, string? Refused = null, string? Note = null);

    /// <summary>Tests: called instead of Windows; returns success. The test runner sets it before the first test.</summary>
    internal static Func<WhenDone, bool>? Apply;

    /// <summary>A copy with a test data folder (DSM_DATA_DIR) never sleeps or shuts down the PC: it says where it would have.</summary>
    public static bool Simulated => Apply is null && !AppPaths.RealPower;

    /// <summary>(a sleep a program can start, hibernate). A PC with Modern Standby has no such sleep: S1 to S3 don't exist there.</summary>
    public static (bool Sleep, bool Hibernate) Can()
    {
        if (CanOverride is { } fake) return fake();
        return Native.GetPwrCapabilities(out var c)
            ? ((c.SystemS1 | c.SystemS2 | c.SystemS3) != 0, c.SystemS4 != 0 && c.HiberFilePresent != 0)
            : (false, false);
    }

    /// <summary>How many other people are signed in (active or disconnected sessions with a user). 0 when Windows won't say.</summary>
    public static int OtherUsers()
    {
        if (OtherUsersOverride is { } fake) return fake();
        if (!Native.ProcessIdToSessionId((uint)Environment.ProcessId, out var mine)) return 0;
        if (!Native.WTSEnumerateSessions(0, 0, 1, out var sessions, out var count)) return 0;
        try
        {
            var others = 0;
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<Native.WTS_SESSION_INFO>(sessions + i * Marshal.SizeOf<Native.WTS_SESSION_INFO>());
                if (info.SessionId == mine || info.State is not (0 or 4)) continue;
                // A session whose user can't be read counts as someone: better a PC left on than another person's work lost.
                var named = Native.WTSQuerySessionInformation(0, info.SessionId, 5 /* WTSUserName */, out var buffer, out var bytes);
                if (!named || bytes > 2) others++;
                if (named) Native.WTSFreeMemory(buffer);
            }
            return others;
        }
        finally
        {
            Native.WTSFreeMemory(sessions);
        }
    }

    /// <summary>(on battery, percent left); percent is 100 when unknown.</summary>
    public static (bool OnBattery, int Percent) Battery()
    {
        if (BatteryOverride is { } fake) return fake();
        return Native.GetSystemPowerStatus(out var status)
            ? (status.ACLineStatus == 0, status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : 100)
            : (false, 100);
    }

    /// <summary>May the action happen now, and as what?</summary>
    public static Verdict Check(WhenDone wanted)
    {
        if (wanted is WhenDone.Nothing or WhenDone.ExitApp) return new Verdict(wanted);
        var (sleep, hibernate) = Can();
        var (onBattery, percent) = Battery();
        return Decide(wanted, sleep, hibernate, OtherUsers(), onBattery, percent);
    }

    /// <summary>Pure. Nothing is ever forced: with someone else signed in nothing happens.</summary>
    internal static Verdict Decide(WhenDone wanted, bool canSleep, bool canHibernate, int otherUsers, bool onBattery, int percent)
    {
        if (wanted is WhenDone.Nothing or WhenDone.ExitApp) return new Verdict(wanted);
        var doing = wanted switch { WhenDone.Sleep => "put to sleep", WhenDone.Hibernate => "hibernated", _ => "shut down" };
        if (otherUsers > 0) return new Verdict(WhenDone.Nothing, $"Someone else is signed in to this PC, so it was not {doing}.");
        if (wanted == WhenDone.Sleep && !canSleep)
            return new Verdict(WhenDone.Nothing, "This PC has no sleep that a program can start. It goes to standby by itself when it is left alone.");
        if (wanted == WhenDone.Hibernate && !canHibernate) return new Verdict(WhenDone.Nothing, "Hibernate is turned off on this PC.");
        if (wanted == WhenDone.Sleep && onBattery && percent < LowBattery && canHibernate)
            return new Verdict(WhenDone.Hibernate, Note: $"The battery is at {percent}%, so the PC hibernates instead of sleeping.");
        return new Verdict(wanted);
    }

    /// <summary>Do it. False when Windows refuses. Sleep and hibernate return when the PC is awake again, so call this off the UI thread.</summary>
    public static bool Do(WhenDone action)
    {
        if (Apply is { } fake) return fake(action);
        if (Simulated) return true;
        if (action is not (WhenDone.Sleep or WhenDone.Hibernate or WhenDone.ShutDown)) return false;
        EnableShutdownPrivilege();
        if (action != WhenDone.ShutDown) return Native.SetSuspendState(action == WhenDone.Hibernate, false, false);
        // No force flag: a program with unsaved work makes Windows ask, and the PC stays on until someone answers.
        var result = Native.InitiateShutdown(null, null, 0, Native.ShutdownPowerOff | Native.ShutdownHybrid, Native.ReasonPlannedByApp);
        if (result != 0) ErrorLog.Write(null, $"Shut down: Windows refused ({result})");
        return result == 0;
    }

    /// <summary>Every user holds the right to shut the PC down; a program has to switch it on in its own token first.</summary>
    private static void EnableShutdownPrivilege()
    {
        using var self = Process.GetCurrentProcess();
        if (!Native.OpenProcessToken(self.Handle, 0x0020 | 0x0008, out var token)) return; // TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY
        using (token)
        {
            if (!Native.LookupPrivilegeValue(null, "SeShutdownPrivilege", out var luid)) return;
            var state = new Native.TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = 0x2 }; // SE_PRIVILEGE_ENABLED
            Native.AdjustTokenPrivileges(token, false, in state, 0, 0, 0);
        }
    }
}
