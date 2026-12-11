using System.Diagnostics;
using Dsm.Engine;

namespace Dsm.Platform;

/// <summary>Sleep, hibernate and shut down. A copy with a test data folder only pretends, and every test replaces the
/// calls with <see cref="Apply"/>, so nothing but the app the user runs can turn the PC off.</summary>
public static class PowerActions
{
    /// <summary>Tests: called instead of Windows; returns success. The test runner sets it before the first test.</summary>
    internal static Func<WhenDone, bool>? Apply;

    /// <summary>A copy with a test data folder (DSM_DATA_DIR) never sleeps or shuts down the PC: it says where it would have.</summary>
    public static bool Simulated => Apply is null && !AppPaths.RealPower;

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
