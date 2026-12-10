using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Dsm.Platform;

/// <summary>What happened to the Mark of the Web on a finished download.</summary>
public enum MarkResult { Off, Marked, TrustedSource, PolicyOff, NotSupported, Failed, Blocked }

/// <summary>
/// Mark of the Web: the Zone.Identifier stream browsers give downloaded files. Windows reads it to decide
/// whether SmartScreen checks a program and whether Office opens a document in Protected View.
/// A finished file is stamped as name.ext.part, renamed, then checked by Windows under its real name.
/// </summary>
public static class MarkOfTheWeb
{
    private const int MaxUrl = 2083;       // a longer source makes IAttachmentExecute fail, and a failed Save deletes the file
    private const int MaxShellPath = 259;  // the attachment API refuses longer paths
    private const string Unknown = "about:internet";
    internal const int TimedOut = unchecked((int)0x800705B4);

    /// <summary>Options → Save to; on by default. The test runner turns it off.</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>Tests: settings can't turn the mark on, so ordinary test downloads never reach the Windows API.</summary>
    internal static bool HeldOff;

    // Seams for tests; the defaults ask Windows.
    internal static Func<string, int> ZoneOf = SystemZone;
    internal static Func<bool> PolicyAllows = SystemPolicyAllows;
    internal static Func<string, string, string?, int> Services = AttachmentServices;   // (path, source, referrer) => HRESULT
    internal static TimeSpan ServicesTimeout = TimeSpan.FromSeconds(60);

    /// <summary>An address safe to keep in the mark: http(s) only, no user name, query or fragment, ASCII.</summary>
    internal static string? CleanUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        var host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
        var text = $"{uri.Scheme}://{host}{(uri.IsDefaultPort ? "" : ":" + uri.Port)}{uri.AbsolutePath}";
        return text.Length <= MaxUrl && text.All(c => c is > ' ' and < (char)0x7F) ? text : null;
    }

    /// <summary>The stream's text, in the form Chromium writes: ASCII lines ended by CRLF.</summary>
    internal static byte[] Text(int zone, string hostUrl, string? referrerUrl) => Encoding.ASCII.GetBytes(
        $"[ZoneTransfer]\r\nZoneId={zone}\r\n{(referrerUrl is null ? "" : $"ReferrerUrl={referrerUrl}\r\n")}HostUrl={hostUrl}\r\n");

    /// <summary>Step 1, before the file gets its final name: write the mark ourselves.</summary>
    public static MarkResult Stamp(string path, IEnumerable<string?> sources, string? hostUrl, string? referrerUrl)
    {
        if (!Enabled) return MarkResult.Off;
        if (!PolicyAllows()) return MarkResult.PolicyOff;
        var zone = sources.Where(s => !string.IsNullOrEmpty(s)).Select(s => SafeZone(s!)).DefaultIfEmpty(3).Max();
        if (zone < 3) return MarkResult.TrustedSource;   // this PC, intranet, trusted sites: Windows leaves these unmarked
        try
        {
            using (var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (!Native.SupportsNamedStreams(file)) return MarkResult.NotSupported;
            }
            using var stream = new FileStream(path + ":Zone.Identifier", FileMode.Create, FileAccess.Write, FileShare.Read);
            stream.Write(Text(zone is 3 or 4 ? zone : 3, CleanUrl(hostUrl) ?? Unknown, CleanUrl(referrerUrl)));
            stream.Flush(flushToDisk: true);
            return MarkResult.Marked;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            ErrorLog.Write(ex, "Mark of the Web");
            return MarkResult.Failed;
        }
    }

    /// <summary>Step 2, under the final name: let Windows and the antivirus look at the file.</summary>
    public static async Task<(bool Blocked, int Result)> CheckAsync(string path, string? hostUrl, string? referrerUrl, CancellationToken ct = default)
    {
        if (!Enabled) return (false, 0);
        var full = Path.GetFullPath(path);
        var info = new FileInfo(full);
        if (!info.Exists || info.Length == 0 || full.Length > MaxShellPath) return (false, 0);   // the API can't take these safely
        var host = CleanUrl(hostUrl) ?? Unknown;
        var referrer = CleanUrl(referrerUrl);
        var services = Services;
        var call = OnStaThread(() => services(full, host, referrer));
        try
        {
            var result = await call.WaitAsync(ServicesTimeout, ct);
            return (!File.Exists(full), result);
        }
        catch (Exception)
        {
            return (false, TimedOut);   // too slow, not available, or the app is closing: the stamp from step 1 stands
        }
    }

    /// <summary>Why a finished file disappeared during the check.</summary>
    public static string Describe(int result) => result switch
    {
        unchecked((int)0x800C000E) => "A security policy on this PC blocked this file, and it was removed.",
        unchecked((int)0x80004005) => "Your antivirus reported a problem with this file and removed it.",
        _ => "Windows security removed this file after it was downloaded.",
    };

    /// <summary>The mark on a file, or null when it has none (tests, and telling "marked" from "not").</summary>
    public static string? Read(string path)
    {
        try { return File.ReadAllText(path + ":Zone.Identifier", Encoding.ASCII).TrimEnd('\0'); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    /// <summary>For Options: can the drive that holds this folder keep the mark? True when unsure.</summary>
    public static bool SupportedOn(string folder)
    {
        try { return Native.VolumeKeepsStreams(Path.GetPathRoot(Path.GetFullPath(folder))); }
        catch (Exception) { return true; }
    }

    private static int SafeZone(string url)
    {
        try { return ZoneOf(url); } catch { return 3; }
    }

    private static Task<T> OnStaThread<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { done.SetResult(work()); }
            catch (Exception ex) { done.SetException(ex); }
        }) { IsBackground = true, Name = "Attachment services" };
        thread.SetApartmentState(ApartmentState.STA);   // the attachment object only answers on a single-threaded apartment
        thread.Start();
        return done.Task;
    }

    private static bool SystemPolicyAllows()
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\Attachments");
            if (key?.GetValue("SaveZoneInformation") is int value && value == 1) return false;   // "Do not preserve zone information"
        }
        return true;
    }

    private static int SystemZone(string url)
    {
        var manager = (IInternetSecurityManager)new InternetSecurityManager();
        try { return manager.MapUrlToZone(url, out var zone, 0) == 0 ? (int)zone : 3; }
        finally { Marshal.ReleaseComObject(manager); }
    }

    /// <summary>This app's identity for Windows' "don't ask me again" choices. Never change it.</summary>
    private static readonly Guid ClientId = new("77891737-e78f-4bc5-9504-b09a7eb9cf97");

    /// <summary>IAttachmentExecute::Save. Returns its HRESULT, or the first failing setter's without calling Save.</summary>
    private static int AttachmentServices(string path, string hostUrl, string? referrerUrl)
    {
        var attachment = (IAttachmentExecute)new AttachmentServicesClass();
        try
        {
            int hr;
            if ((hr = attachment.SetClientGuid(ClientId)) < 0) return hr;
            if ((hr = attachment.SetLocalPath(path)) < 0) return hr;
            if ((hr = attachment.SetSource(hostUrl)) < 0) return hr;
            if (referrerUrl is not null && (hr = attachment.SetReferrer(referrerUrl)) < 0) return hr;
            return attachment.Save();   // never after a failing setter: a failed Save can delete the file
        }
        finally { Marshal.ReleaseComObject(attachment); }
    }

    // The method order is the vtable order, not the alphabetical order of the documentation.
    [ComImport, Guid("73db1241-1e85-4581-8e4f-a81e1d0f8c57"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAttachmentExecute
    {
        [PreserveSig] int SetClientTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        [PreserveSig] int SetClientGuid(in Guid guid);
        [PreserveSig] int SetLocalPath([MarshalAs(UnmanagedType.LPWStr)] string path);
        [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int SetSource([MarshalAs(UnmanagedType.LPWStr)] string source);
        [PreserveSig] int SetReferrer([MarshalAs(UnmanagedType.LPWStr)] string referrer);
        [PreserveSig] int CheckPolicy();
        [PreserveSig] int Prompt(nint hwnd, int prompt, out int action);
        [PreserveSig] int Save();
        // Execute, SaveWithUI and ClearClientState follow in the vtable; they are not used.
    }

    [ComImport, Guid("4125dd96-e03a-4103-8f70-e0597d803b9c"), ClassInterface(ClassInterfaceType.None)]
    private class AttachmentServicesClass;

    [ComImport, Guid("79eac9ee-baf9-11ce-8c82-00aa004ba90b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInternetSecurityManager
    {
        [PreserveSig] int SetSecuritySite(nint site);
        [PreserveSig] int GetSecuritySite(out nint site);
        [PreserveSig] int MapUrlToZone([MarshalAs(UnmanagedType.LPWStr)] string url, out uint zone, uint flags);
        // The remaining methods are not used.
    }

    [ComImport, Guid("7b8a2d94-0ac9-11d1-896c-00c04fb6bfc4"), ClassInterface(ClassInterfaceType.None)]
    private class InternetSecurityManager;
}
