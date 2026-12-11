using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Dsm.Platform;

/// <summary>What Windows reports about the network.</summary>
public enum NetState { Unknown, Online, NoInternet, Offline }

/// <summary>What Windows knows about the network. A hint for the engine, never a gate:
/// only a real request to a download's own server decides whether that download continues.</summary>
public static class NetworkWatch
{
    private const int InternetBits = 0x40 | 0x400; // NLM_CONNECTIVITY_IPV4_INTERNET | NLM_CONNECTIVITY_IPV6_INTERNET
    private const long CacheMs = 2000;             // how long one reading is used
    private const long NoAnswerCacheMs = 30_000;   // how long "Windows didn't answer" is used
    private const int AnswerWaitMs = 1000;         // a reading may take this long before it counts as "can't ask"
    private const int DebounceMs = 1500;
    private static readonly object Gate = new();       // the cached reading
    private static readonly object StartGate = new();  // Start / Stop and the debounce timer
    private static readonly Lazy<bool> ActiveProbing = new(ReadActiveProbing);
    private static NetState _state;
    private static long _readAt;
    private static long _keepMs;
    private static bool _known;                         // _state holds a reading
    private static Task<int?>? _reading;                // a reading that has not answered yet
    private static System.Threading.Timer? _debounce;
    private static bool _started;
    private static int _readings;
    private static int _generation;                     // raised by every network change: a reading from before it is not kept

    /// <summary>Tests: what Windows "reports".</summary>
    internal static Func<NetState>? Override;

    /// <summary>Tests: how many times the Network List Manager was asked.</summary>
    internal static int Readings => Volatile.Read(ref _readings);

    /// <summary>An adapter came or went, or an address changed. Raised once per burst, on a thread-pool thread.</summary>
    public static event Action? Changed;

    /// <summary>What Windows reports now. Asked at most once per 2 seconds for every caller together, and never
    /// waited on for more than a second: a network service that hangs reads as "can't ask" for 30 seconds.</summary>
    public static NetState State
    {
        get
        {
            if (Override is { } fake) return fake();
            Task<int?> reading;
            int generation;
            lock (Gate)
            {
                if (_known && Environment.TickCount64 - _readAt < _keepMs) return _state;
                generation = _generation;
                if (_reading is { } outstanding)
                {
                    reading = outstanding;
                }
                else
                {
                    reading = Task.Run(ReadConnectivity);
                    _reading = reading;
                    // Cleared when it answers, however late: never two readings at once. It may run right here, on
                    // this thread, if the reading already finished: hence the local above, never _reading.
                    var started = reading;
                    started.ContinueWith(_ => { lock (Gate) if (ReferenceEquals(_reading, started)) _reading = null; },
                        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
            var answered = reading.Wait(AnswerWaitMs); // outside the lock: other callers may read the cache meanwhile
            var state = Decide(answered ? reading.Result : null, ActiveProbing.Value, HasRoute);
            lock (Gate)
            {
                if (generation != _generation) return state; // the network changed meanwhile: answer, but don't keep it
                _state = state;
                _readAt = Environment.TickCount64;
                _keepMs = answered ? CacheMs : NoAnswerCacheMs;
                _known = true;
            }
            return state;
        }
    }

    /// <summary>Pure. connectivity: NLM_CONNECTIVITY flags, or null when the Network List Manager can't be asked.</summary>
    internal static NetState Decide(int? connectivity, bool activeProbing, Func<bool> hasRoute) =>
        connectivity is int flags && (flags & InternetBits) != 0 ? NetState.Online
        : connectivity is null || !activeProbing ? (hasRoute() ? NetState.Unknown : NetState.Offline) // Windows isn't testing for internet here: don't claim to know
        : connectivity == 0 ? NetState.Offline
        : NetState.NoInternet; // a network without internet access: a dead line, or a sign-in page

    /// <summary>Listen for adapter and address changes. Each burst of events raises <see cref="Changed"/> once, 1.5 s after the last one.</summary>
    public static void Start()
    {
        lock (StartGate)
        {
            if (_started) return;
            _started = true;
            _debounce = new System.Threading.Timer(_ => RaiseChanged(), null, Timeout.Infinite, Timeout.Infinite);
        }
        // Outside our lock: NetworkChange takes its own lock here and on the thread that raises the events.
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
    }

    public static void Stop()
    {
        lock (StartGate)
        {
            if (!_started) return;
            _started = false;
            _debounce?.Dispose(); // a raise already queued may still run once; listeners cope with that anyway
            _debounce = null;
        }
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
    }

    private static void OnAddressChanged(object? sender, EventArgs e) => Debounce();

    private static void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => Debounce();

    private static void Debounce()
    {
        try
        {
            lock (StartGate) _debounce?.Change(DebounceMs, Timeout.Infinite); // each event pushes the raise back
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, "Network change");
        }
    }

    /// <summary>Forget the cached state, then tell every listener. One that throws doesn't stop the rest.</summary>
    internal static void RaiseChanged()
    {
        lock (Gate)
        {
            _known = false;
            _generation++;
        }
        if (Changed is not { } handlers) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action>())
        {
            try { handler(); }
            catch (Exception ex) { ErrorLog.Write(ex, "Network change handler"); }
        }
    }

    /// <summary>NLM_CONNECTIVITY flags, or null when the Network List Manager can't be asked.
    /// A fresh object per reading: it is not agile, and this avoids every apartment question.</summary>
    private static int? ReadConnectivity()
    {
        Interlocked.Increment(ref _readings);
        INetworkListManager? manager = null;
        try
        {
            manager = (INetworkListManager)new NetworkListManagerCoClass();
            return (int)manager.GetConnectivity();
        }
        catch
        {
            return null;
        }
        finally
        {
            if (manager is not null) Marshal.ReleaseComObject(manager);
        }
    }

    /// <summary>False when Windows was told not to test for internet access; "no internet" then means nothing.</summary>
    private static bool ReadActiveProbing()
    {
        try
        {
            using (var nla = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\NlaSvc\Parameters\Internet"))
                if (nla?.GetValue("EnableActiveProbing") is int enabled && enabled == 0) return false;
            using (var policy = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\NetworkConnectivityStatusIndicator"))
                if (policy?.GetValue("NoActiveProbe") is int off && off == 1) return false;
            return true;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>Some adapter is up, has a gateway and an address that isn't self-assigned.</summary>
    private static bool HasRoute()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var ip = nic.GetIPProperties();
                if (!ip.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any))) continue;
                if (ip.UnicastAddresses.Any(u => Usable(u.Address))) return true;
            }
            return false;
        }
        catch
        {
            return true; // can't tell: don't claim to be offline
        }

        static bool Usable(IPAddress a) => a.AddressFamily switch
        {
            AddressFamily.InterNetwork => !IPAddress.IsLoopback(a) && a.GetAddressBytes() is not [169, 254, ..],
            AddressFamily.InterNetworkV6 => !IPAddress.IsLoopback(a) && !a.IsIPv6LinkLocal,
            _ => false,
        };
    }

    // netlistmgr.h. InterfaceIsDual: the runtime supplies the IUnknown and IDispatch slots.
    [Flags]
    private enum NlmConnectivity
    {
        Disconnected = 0,
        IPv4NoTraffic = 0x0001,
        IPv6NoTraffic = 0x0002,
        IPv4Subnet = 0x0010,
        IPv4LocalNetwork = 0x0020,
        IPv4Internet = 0x0040,
        IPv6Subnet = 0x0100,
        IPv6LocalNetwork = 0x0200,
        IPv6Internet = 0x0400,
    }

    /// <summary>The four leading methods only keep the vtable order (GetNetworks, GetNetwork, GetNetworkConnections,
    /// GetNetworkConnection) and must not be called. Their names must not start with "_VtblGap".</summary>
    [ComImport]
    [Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkListManager
    {
        void GetNetworks_NotUsed();
        void GetNetwork_NotUsed();
        void GetNetworkConnections_NotUsed();
        void GetNetworkConnection_NotUsed();

        bool IsConnectedToInternet { [return: MarshalAs(UnmanagedType.VariantBool)] get; }

        bool IsConnected { [return: MarshalAs(UnmanagedType.VariantBool)] get; }

        NlmConnectivity GetConnectivity();
    }

    [ComImport]
    [Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B")]
    private class NetworkListManagerCoClass
    {
    }
}
