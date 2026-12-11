using Dsm.Engine;

namespace Dsm.Platform;

/// <summary>Free space where a download is saved, and what running downloads still need there.</summary>
public static class DiskSpace
{
    public const long SystemDriveReserve = 200L * 1024 * 1024; // never fill the drive Windows runs from
    public const long OtherDriveReserve = 10L * 1024 * 1024;
    public const long Fat32MaxFile = 4L * 1024 * 1024 * 1024 - 1;

    /// <summary>Tests: the free bytes "reported" for a folder. A null result means unknown.</summary>
    internal static Func<string, long?>? FreeOverride;

    private static readonly object Gate = new();
    private static readonly object AdmitGate = new();
    private static readonly List<Reservation> Reservations = [];

    /// <summary>Bytes this Windows account may still write in <paramref name="folder"/> (quotas included); null when Windows can't say.
    /// The folder need not exist yet: the nearest existing parent is asked. Works for network paths and mounted folders.</summary>
    public static long? Free(string folder)
    {
        if (FreeOverride is { } fake) return fake(folder);
        try
        {
            for (var dir = Path.GetFullPath(folder); dir is not null; dir = Path.GetDirectoryName(dir))
            {
                if (!Directory.Exists(dir)) continue;
                var root = dir.EndsWith('\\') ? dir : dir + "\\"; // a network path needs the trailing backslash
                return Native.GetDiskFreeSpaceEx(root, out var free, out var total, out _) && total > 0
                    ? (long)Math.Min(free, long.MaxValue)
                    : null;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            // An invalid path: nobody can tell.
        }
        return null;
    }

    /// <summary>"C:\", "\\server\share\" ...: the volume a folder is on, as a key. Falls back to the path's root.</summary>
    public static string Volume(string folder)
    {
        string full;
        try { full = Path.GetFullPath(folder); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { full = folder; }
        var buffer = new char[1024];
        if (Native.GetVolumePathName(full, buffer, (uint)buffer.Length))
        {
            var end = Array.IndexOf(buffer, '\0');
            var path = new string(buffer, 0, end < 0 ? buffer.Length : end);
            if (path.Length > 0) return path.EndsWith('\\') ? path : path + "\\";
        }
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root)) root = full;
        return root.EndsWith('\\') ? root : root + "\\";
    }

    /// <summary>"NTFS", "FAT32", "exFAT", "ReFS"; null when unknown.</summary>
    public static string? FileSystem(string folder)
    {
        var name = new char[64];
        if (!Native.GetVolumeInformation(Volume(folder), null, 0, out _, out _, out _, name, (uint)name.Length)) return null;
        var end = Array.IndexOf(name, '\0');
        var text = new string(name, 0, end < 0 ? name.Length : end);
        return text.Length == 0 ? null : text;
    }

    /// <summary>The margin kept free on the volume a folder is on.</summary>
    public static long Reserve(string folder) => ReserveOn(Volume(folder));

    private static long ReserveOn(string volume) =>
        string.Equals(volume, Volume(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase) ? SystemDriveReserve : OtherDriveReserve;

    /// <summary>A running download announces what it still has to write, because a sparse .part takes no space until it is written.</summary>
    public static IDisposable Announce(string folder, object owner, Func<long> remaining) => AnnounceOn(Volume(folder), owner, remaining);

    private static IDisposable AnnounceOn(string volume, object owner, Func<long> remaining)
    {
        var reservation = new Reservation(volume, owner, remaining);
        lock (Gate) Reservations.Add(reservation);
        return reservation;
    }

    /// <summary>What other running downloads still have to write on the same volume.</summary>
    public static long Promised(string folder, object except) => PromisedOn(Volume(folder), except);

    private static long PromisedOn(string volume, object except)
    {
        Reservation[] others;
        lock (Gate)
        {
            others = [.. Reservations.Where(r => !ReferenceEquals(r.Owner, except)
                && string.Equals(r.Volume, volume, StringComparison.OrdinalIgnoreCase))];
        }
        long total = 0;
        foreach (var r in others) total += Math.Max(0, r.Remaining()); // outside the lock: it reads another download
        return total;
    }

    /// <summary>Pure: a file this large can't be stored on this file system.</summary>
    internal static bool TooLargeFor(string? fileSystem, long? size) =>
        size > Fat32MaxFile && string.Equals(fileSystem, "FAT32", StringComparison.OrdinalIgnoreCase);

    /// <summary>Pure: the decision, from what Windows and the other downloads said. Null when the file fits, or nobody can tell.</summary>
    internal static string? Explain(string volume, string? fileSystem, long? free, long? size, long needed, long promised, long reserve)
    {
        if (TooLargeFor(fileSystem, size))
            return $"This file is {Text(size!.Value)}, and the drive {volume} is formatted as FAT32, which can't hold files larger than 4 GB. Choose a folder on another drive.";
        if (needed <= 0 && size is not null) return null;   // nothing more to write: the .part is fully allocated already
        if (free is not long room) return null;             // unknown: go on, a failing write still stops the download cleanly
        room -= promised + reserve;
        if (needed <= room) return null;
        return size is null
            ? $"The drive {volume} is almost full. Free up space, then start the download again."
            : $"Not enough free space on {volume}: this download needs {Text(needed)} and {Text(Math.Max(0, room))} is available. Free up space, then resume.";
    }

    /// <summary>The check and the promise in one step, so two downloads that start together can't both count
    /// on the same space. Throws <see cref="StorageError"/> with the sentence when the file doesn't fit.</summary>
    public static IDisposable Admit(string folder, long? size, long needed, object owner, Func<long> remaining)
    {
        // Ask Windows before taking the lock: a network drive that doesn't answer must not hold up every other start.
        var volume = Volume(folder);
        var fileSystem = size > Fat32MaxFile ? FileSystem(folder) : null;
        var free = Free(folder);
        var reserve = ReserveOn(volume);
        lock (AdmitGate)
        {
            if (Explain(volume, fileSystem, free, size, needed, PromisedOn(volume, owner), reserve) is { } problem) throw new StorageError(problem);
            return AnnounceOn(volume, owner, remaining);
        }
    }

    /// <summary>A write to the .part failed. Says why in plain words.</summary>
    public static StorageError WriteFailed(Exception ex, string folder) => new((ex.HResult & 0xFFFF) switch
    {
        112 or 39 => $"The drive {Volume(folder)} is full. Free up space, then resume.", // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL
        1295 or 1816 => $"Your storage quota on {Volume(folder)} is used up. Free up space, then resume.",
        _ => $"Couldn't write to {Volume(folder)}: {ex.Message}",
    }, ex);

    private static string Text(long bytes) => Dsm.Ui.Format.Bytes(bytes);

    private sealed class Reservation(string volume, object owner, Func<long> remaining) : IDisposable
    {
        public string Volume { get; } = volume;
        public object Owner { get; } = owner;
        public Func<long> Remaining { get; } = remaining;

        public void Dispose()
        {
            lock (Gate) Reservations.Remove(this);
        }
    }
}
