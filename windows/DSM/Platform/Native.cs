using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Dsm.Platform;

internal static partial class Native
{
    private const uint FsctlSetSparse = 0x000900C4;
    private const uint FsctlQueryAllocatedRanges = 0x000940CF;
    private const int ErrorMoreData = 234;
    private const uint FileNamedStreams = 0x00040000;
    private static readonly Guid DownloadsFolder = new("374DE290-123F-4565-9164-39C4925E467B");

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint code, nint inBuffer, uint inSize,
        nint outBuffer, uint outSize, out uint returned, nint overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformationByHandleW(SafeFileHandle file, nint name, uint nameSize, out uint serial,
        out uint maxComponent, out uint flags, nint fileSystem, uint fileSystemSize);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformationW(string root, nint name, uint nameSize, out uint serial,
        out uint maxComponent, out uint flags, nint fileSystem, uint fileSystemSize);

    // Power requests (KeepAwake): "system required" only, never the display.
    internal const uint PowerRequestContextVersion = 0;
    internal const uint PowerRequestContextSimpleString = 0x1;
    internal const int SystemExecutionState = 16; // CallNtPowerInformation: read by the one test that uses the real request

    [StructLayout(LayoutKind.Sequential)]
    internal struct REASON_CONTEXT // the union, laid out as its larger member
    {
        public uint Version;
        public uint Flags;
        public nint SimpleReasonString;
        public uint LocalizedReasonId;
        public uint ReasonStringCount;
        public nint ReasonStrings;
    }

    internal enum POWER_REQUEST_TYPE
    {
        PowerRequestDisplayRequired = 0,
        PowerRequestSystemRequired = 1,
        PowerRequestAwayModeRequired = 2,
        PowerRequestExecutionRequired = 3,
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;     // 0 battery, 1 mains, 255 unknown
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag; // 1 = battery saver on
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial SafeFileHandle PowerCreateRequest(in REASON_CONTEXT context);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool PowerSetRequest(SafeFileHandle powerRequest, POWER_REQUEST_TYPE requestType);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool PowerClearRequest(SafeFileHandle powerRequest, POWER_REQUEST_TYPE requestType);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    [LibraryImport("powrprof.dll")]
    internal static partial uint CallNtPowerInformation(int informationLevel, nint inputBuffer, uint inputBufferLength,
        out uint outputBuffer, uint outputBufferLength);

    // Sleep, hibernate and shut down (PowerActions).
    internal const uint ShutdownPowerOff = 0x8;          // SHUTDOWN_POWEROFF
    internal const uint ShutdownHybrid = 0x200;          // SHUTDOWN_HYBRID: as Start > Shut down does it (fast startup, when it is on)
    internal const uint ReasonPlannedByApp = 0x80040001; // SHTDN_REASON_MAJOR_APPLICATION | MINOR_MAINTENANCE | FLAG_PLANNED

    /// <summary>Returns when the PC is awake again. bForce has no effect; wake events stay on.</summary>
    [LibraryImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal static partial bool SetSuspendState([MarshalAs(UnmanagedType.U1)] bool hibernate, [MarshalAs(UnmanagedType.U1)] bool force,
        [MarshalAs(UnmanagedType.U1)] bool wakeupEventsDisabled);

    /// <summary>Without SHUTDOWN_FORCE_OTHERS it fails with ERROR_SHUTDOWN_USERS_LOGGED_ON when someone else is signed in.</summary>
    [LibraryImport("advapi32.dll", EntryPoint = "InitiateShutdownW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint InitiateShutdown(string? machineName, string? message, uint gracePeriod, uint flags, uint reason);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool OpenProcessToken(nint process, uint access, out SafeFileHandle token);

    [LibraryImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool LookupPrivilegeValue(string? systemName, string name, out long luid);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public long Luid;
        public uint Attributes;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool AdjustTokenPrivileges(SafeFileHandle token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        in TOKEN_PRIVILEGES newState, uint bufferLength, nint previousState, nint returnLength);

    // What this PC can do (PowerActions): S1 to S3 is a sleep a program can start, S4 is hibernate.
    [StructLayout(LayoutKind.Sequential)]
    internal struct SYSTEM_POWER_CAPABILITIES
    {
        public byte PowerButtonPresent, SleepButtonPresent, LidPresent, SystemS1, SystemS2, SystemS3, SystemS4, SystemS5,
            HiberFilePresent, FullWake, VideoDimPresent, ApmPresent, UpsPresent, ThermalControl, ProcessorThrottle,
            ProcessorMinThrottle, ProcessorMaxThrottle, FastSystemS4, Hiberboot, WakeAlarmPresent, AoAc, DiskSpinDown,
            HiberFileType, AoAcConnectivitySupported;
        public unsafe fixed byte Spare3[6];
        public byte SystemBatteriesPresent, BatteriesAreShortTerm;
        public unsafe fixed uint BatteryScale[6]; // three BATTERY_REPORTING_SCALE: granularity and capacity
        public int AcOnLineWake, SoftLidWake, RtcWake, MinDeviceWakeState, DefaultLowLatencyWake;
    }

    [LibraryImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    internal static partial bool GetPwrCapabilities(out SYSTEM_POWER_CAPABILITIES capabilities);

    // Who else is signed in (PowerActions).
    [StructLayout(LayoutKind.Sequential)]
    internal struct WTS_SESSION_INFO
    {
        public uint SessionId;
        public nint WinStationName;
        public int State; // 0 active, 4 disconnected: a signed-in user either way
    }

    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool WTSEnumerateSessions(nint server, uint reserved, uint version, out nint sessions, out int count);

    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool WTSQuerySessionInformation(nint server, uint sessionId, int infoClass, out nint buffer, out uint bytes);

    [LibraryImport("wtsapi32.dll")]
    internal static partial void WTSFreeMemory(nint memory);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ProcessIdToSessionId(uint processId, out uint sessionId);

    // Whether the power plan allows wake timers (WakeTimer.Policy): only read, never changed.
    internal static readonly Guid SleepSettings = new("238C9FA8-0AAD-41ED-83F4-97BE242C8F20");   // GUID_SLEEP_SUBGROUP
    internal static readonly Guid AllowWakeTimers = new("BD3B718A-0680-4D9D-8AB2-E1D2B4AC806D"); // RTCWAKE: 0 no, 1 yes, 2 Windows' own timers only

    [LibraryImport("powrprof.dll")]
    internal static partial uint PowerGetActiveScheme(nint rootKey, out nint scheme);

    [LibraryImport("powrprof.dll")]
    internal static partial uint PowerReadACValueIndex(nint rootKey, in Guid scheme, in Guid subgroup, in Guid setting, out uint value);

    [LibraryImport("powrprof.dll")]
    internal static partial uint PowerReadDCValueIndex(nint rootKey, in Guid scheme, in Guid subgroup, in Guid setting, out uint value);

    [LibraryImport("kernel32.dll")]
    internal static partial nint LocalFree(nint memory);

    // The timer that wakes the PC for a scheduled start (WakeTimer).
    [LibraryImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", SetLastError = true)]
    internal static partial SafeWaitHandle CreateWaitableTimerEx(nint attributes, nint name, uint flags, uint access);

    /// <summary>resume: wake the PC when the timer is due. When the PC can't be woken the call still succeeds, with ERROR_NOT_SUPPORTED as the last error.</summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetWaitableTimer(SafeWaitHandle timer, in long dueTime, int period, nint routine, nint argument,
        [MarshalAs(UnmanagedType.Bool)] bool resume);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CancelWaitableTimer(SafeWaitHandle timer);

    // Free space and volumes (DiskSpace). GetVolumeInformation here returns the file system name; the declaration above answers stream support.
    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetDiskFreeSpaceEx(string directoryName, out ulong freeBytesAvailableToCaller,
        out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetVolumePathName(string fileName, [Out] char[] volumePathName, uint bufferLength);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetVolumeInformation(string rootPathName, [Out] char[]? volumeNameBuffer, uint volumeNameSize,
        out uint volumeSerialNumber, out uint maximumComponentLength, out uint fileSystemFlags,
        [Out] char[] fileSystemNameBuffer, uint fileSystemNameSize);

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool AddClipboardFormatListener(nint hwnd);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool RemoveClipboardFormatListener(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetForegroundWindow(nint hwnd);

    /// <summary>False while a modal dialog (one of the app's, or a task dialog) is open on the window.</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsWindowEnabled(nint hwnd);

    /// <summary>
    /// Mark a file sparse so out-of-order segment writes don't make NTFS zero-fill
    /// everything before them. Needs a synchronous handle; failures (FAT, exFAT) are harmless.
    /// </summary>
    public static void TryMarkSparse(SafeFileHandle handle)
    {
        try { DeviceIoControl(handle, FsctlSetSparse, 0, 0, 0, 0, out _, 0); } catch { /* not supported */ }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AllocatedRange // FILE_ALLOCATED_RANGE_BUFFER
    {
        public long Offset;
        public long Length;
    }

    /// <summary>The parts of a sparse file that were ever written, in order, [Start, End): zeros that were written count, in units
    /// of 64 KB. Null when the file system doesn't say. Needs a synchronous handle.</summary>
    public static unsafe List<(long Start, long End)>? WrittenRanges(SafeFileHandle file, long length)
    {
        var found = new List<(long Start, long End)>();
        var answer = new AllocatedRange[512];
        for (long from = 0; from < length;)
        {
            var ask = new AllocatedRange { Offset = from, Length = length - from };
            bool ok;
            uint bytes;
            fixed (AllocatedRange* into = answer)
                ok = DeviceIoControl(file, FsctlQueryAllocatedRanges, (nint)(&ask), (uint)sizeof(AllocatedRange),
                    (nint)into, (uint)(answer.Length * sizeof(AllocatedRange)), out bytes, 0);
            if (!ok && Marshal.GetLastPInvokeError() != ErrorMoreData) return null;
            var count = (int)(bytes / sizeof(AllocatedRange));
            for (var i = 0; i < count; i++) found.Add((answer[i].Offset, answer[i].Offset + answer[i].Length));
            if (ok) break;
            if (count == 0 || found[^1].End <= from) return null; // "there is more", and nothing new: no use asking on
            from = found[^1].End;
        }
        return found;
    }

    /// <summary>Is this path on a drive of this PC? False for a share, a network drive, and when Windows doesn't say.</summary>
    public static bool IsLocal(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return root is [_, ':', ..] && new DriveInfo(root).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return false; } // no answer
    }

    /// <summary>Can the volume this file is on hold alternate data streams (FAT32 and exFAT can't)? True when Windows won't say.</summary>
    public static bool SupportsNamedStreams(SafeFileHandle file) =>
        !GetVolumeInformationByHandleW(file, 0, 0, out _, out _, out var flags, 0, 0) || (flags & FileNamedStreams) != 0;

    /// <summary>The same question for a drive or share root ("D:\", "\\server\share\").</summary>
    public static bool VolumeKeepsStreams(string? root)
    {
        if (string.IsNullOrEmpty(root)) return true;
        if (!root.EndsWith('\\')) root += '\\';
        return !GetVolumeInformationW(root, 0, 0, out _, out _, out var flags, 0, 0) || (flags & FileNamedStreams) != 0;
    }

    /// <summary>The user's real Downloads folder (it can be redirected to another drive).</summary>
    public static string DownloadsPath()
    {
        try
        {
            if (SHGetKnownFolderPath(DownloadsFolder, 0, 0, out var ptr) == 0)
            {
                try { return Marshal.PtrToStringUni(ptr)!; }
                finally { Marshal.FreeCoTaskMem(ptr); }
            }
        }
        catch { /* fall through */ }
        return Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }
}
