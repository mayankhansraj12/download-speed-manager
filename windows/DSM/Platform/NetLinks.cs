using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Dsm.Platform;

public enum LinkKind { Ethernet, WiFi, Mobile, Phone, Bluetooth, Vpn, Virtual, Other }

/// <summary>What the list in Options says about a network, and whether a download may use it besides Windows' own route.</summary>
public enum LinkUse { Usable, OwnRoute, Down, NoAddress, NoGateway, NoInternet, Metered, Vpn, Virtual, SameRouter }

/// <summary>A network a connection can be pinned to: an adapter, its index and the address to bind.</summary>
public sealed record NetLink(string Id, string Name, int Index, IPAddress V4, bool Metered = false)
{
    /// <summary>A new address is a new network as far as connections go: its pool starts empty.</summary>
    public string Key => $"{Id}|{V4}";
}

/// <summary>What Windows says about one adapter. Plain data, so the rules can be tested without adapters.</summary>
public sealed record Adapter(string Id, string Name, string Description, NetworkInterfaceType Type, bool Up, int Index,
    IPAddress? V4, IPAddress? Gateway, int? Connectivity = null, uint? Cost = null, string? GatewayMac = null);

/// <summary>An adapter as the list in Options shows it.</summary>
public sealed record LinkView(Adapter Adapter, LinkKind Kind, bool Metered, LinkUse Use, string Reason)
{
    public NetLink? Link => Adapter.V4 is { } v4 ? new NetLink(Adapter.Id, Adapter.Name, Adapter.Index, v4, Metered) : null;
}

/// <summary>The networks of this PC, and which of them a download may use besides the one Windows chooses.
/// Reads only: nothing here changes an adapter, a route or a setting.</summary>
public static class NetLinks
{
    private const int InternetV4 = 0x40;              // NLM_CONNECTIVITY_IPV4_INTERNET
    private const uint CostUnrestricted = 0x1;        // NLM_CONNECTION_COST_UNRESTRICTED
    private const uint CostFlags = 0x10000 | 0x40000 | 0x80000; // over the limit, roaming, approaching the limit
    private static readonly string[] VpnWords = ["vpn", "wireguard", "wintun", "tap-windows", "openvpn", "tailscale", "zerotier", "anyconnect", "fortinet", "globalprotect"];
    private static readonly string[] VirtualWords = ["hyper-v", "virtualbox", "vmware", "virtual", "vethernet", "loopback", "npcap"];
    private static readonly string[] PhoneWords = ["remote ndis", "rndis", "mobile device ethernet", "usb tethering"];

    /// <summary>Settings, set by the queue (as <c>Http.PreferIPv4</c> is).</summary>
    public static bool Enabled { get; set; }
    public static IReadOnlyCollection<string> Chosen { get; set; } = [];
    public static bool UseMetered { get; set; }

    /// <summary>Tests: the extra networks of a download, instead of asking Windows.</summary>
    internal static Func<Uri, IReadOnlyList<NetLink>>? Override;

    /// <summary>Tests: the adapters, instead of asking Windows.</summary>
    internal static Func<IReadOnlyList<Adapter>>? Adapters;

    /// <summary>Tests: the local address Windows would use to reach a server, instead of asking the route table.</summary>
    internal static Func<IPAddress, IPAddress?>? Route;

    /// <summary>An address nobody has (TEST-NET-1): the route to it is the route to the internet in general.</summary>
    public static readonly IPAddress Anywhere = IPAddress.Parse("192.0.2.1");

    public static LinkKind KindOf(Adapter a)
    {
        var text = (a.Description + " " + a.Name).ToLowerInvariant();
        if (a.Type is NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel || VpnWords.Any(text.Contains)) return LinkKind.Vpn;
        if (PhoneWords.Any(text.Contains)) return LinkKind.Phone;
        if (text.Contains("bluetooth")) return LinkKind.Bluetooth;
        if (VirtualWords.Any(text.Contains)) return LinkKind.Virtual;
        return a.Type switch
        {
            NetworkInterfaceType.Wireless80211 => LinkKind.WiFi,
            NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 => LinkKind.Mobile,
            NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT => LinkKind.Ethernet,
            _ => LinkKind.Other,
        };
    }

    /// <summary>Metered: Windows says so, or it is a phone or a mobile modem, which Windows does not reliably mark.</summary>
    public static bool IsMetered(Adapter a, LinkKind kind) =>
        kind is LinkKind.Mobile or LinkKind.Phone or LinkKind.Bluetooth
        || a.Cost is uint cost && ((cost & 0xFFFF) != CostUnrestricted || (cost & CostFlags) != 0);

    /// <summary>Pure. What each adapter is good for. <paramref name="ownRoute"/>: the local address Windows uses for the
    /// download's server (or for the internet in general); the adapter that has it is the one every download uses already.</summary>
    public static IReadOnlyList<LinkView> Describe(IReadOnlyList<Adapter> adapters, IPAddress? ownRoute)
    {
        var own = ownRoute is null ? null : adapters.FirstOrDefault(a => ownRoute.Equals(a.V4));
        var views = new List<LinkView>();
        foreach (var a in adapters)
        {
            var kind = KindOf(a);
            var metered = IsMetered(a, kind);
            var (use, reason) =
                ReferenceEquals(a, own) ? (LinkUse.OwnRoute, "Windows sends downloads this way already")
                : !a.Up ? (LinkUse.Down, "not connected")
                : a.V4 is null || a.Index <= 0 ? (LinkUse.NoAddress, "no address")
                : kind == LinkKind.Vpn ? (LinkUse.Vpn, "a VPN: Windows decides what goes through it")
                : kind == LinkKind.Virtual ? (LinkUse.Virtual, "a virtual network of this PC")
                : a.Gateway is null ? (LinkUse.NoGateway, "no way to the internet")
                : a.Connectivity is int flags && (flags & InternetV4) == 0 ? (LinkUse.NoInternet, "no internet access (it may need a sign-in)")
                : own is not null && a.Gateway.Equals(own.Gateway) && a.GatewayMac is not null && a.GatewayMac == own.GatewayMac
                    ? (LinkUse.SameRouter, $"same router as {own.Name}: no extra speed")
                : metered ? (LinkUse.Metered, kind is LinkKind.Phone or LinkKind.Mobile or LinkKind.Bluetooth ? "metered (mobile data)" : "metered")
                : (LinkUse.Usable, "internet access");
            views.Add(new LinkView(a, kind, metered, use, reason));
        }
        return views;
    }

    /// <summary>Pure. The networks to pin connections to, or none and the reason.
    /// None while Windows' own route is not one of the plain adapters: with a VPN on, nothing may go around it.</summary>
    public static (IReadOnlyList<NetLink> Links, string? Why) Extra(IReadOnlyList<LinkView> views, IReadOnlyCollection<string> chosen,
        bool useMetered, bool limited)
    {
        var own = views.FirstOrDefault(v => v.Use == LinkUse.OwnRoute);
        if (own is null) return ([], "Windows' own route couldn't be told");
        if (own.Kind is LinkKind.Vpn or LinkKind.Virtual) return ([], $"{own.Adapter.Name} is a VPN: other networks would go around it");
        var links = new List<NetLink>();
        foreach (var v in views)
        {
            if (!chosen.Contains(v.Adapter.Id)) continue;
            var ok = v.Use is LinkUse.Usable or LinkUse.SameRouter                 // ticked by hand: the user decides about the same router
                || (v.Use == LinkUse.Metered && useMetered && !limited);           // paid data is not spent on going faster than the limit
            if (ok && v.Link is { } link) links.Add(link);
        }
        return (links, links.Count == 0 ? "no other network is ready" : null);
    }

    /// <summary>The local address Windows would use to reach <paramref name="server"/>. Nothing is sent: a UDP socket
    /// that is "connected" only asks the route table.</summary>
    public static IPAddress? RouteTo(IPAddress server)
    {
        if (Route is { } fake) return fake(server);
        try
        {
            using var socket = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(new IPEndPoint(server, 9));
            return (socket.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (SocketException)
        {
            return null; // no route at all
        }
    }

    /// <summary>The extra networks for a download from <paramref name="url"/>, whose server is at <paramref name="server"/>.</summary>
    public static (IReadOnlyList<NetLink> Links, string? Why, string? Own) ExtraFor(Uri url, IPAddress? server, bool limited)
    {
        if (Override is { } fake) return (fake(url), null, null);
        if (!Enabled || Chosen.Count == 0) return ([], null, null);
        if (server is null || server.AddressFamily != AddressFamily.InterNetwork) return ([], "the server is reached over IPv6", null);
        if (IPAddress.IsLoopback(server)) return ([], "the server is this PC", null);
        try
        {
            if (HttpClient.DefaultProxy.GetProxy(url) is { } proxy && proxy != url && !HttpClient.DefaultProxy.IsBypassed(url))
                return ([], "downloads go through a proxy", null);
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException) { /* no proxy to ask */ }
        var views = Describe(Read(), RouteTo(server));
        var (links, why) = Extra(views, Chosen, UseMetered, limited);
        return (links, why, views.FirstOrDefault(v => v.Use == LinkUse.OwnRoute)?.Adapter.Name);
    }

    /// <summary>Every adapter with what Windows knows about it. Slow (tens of milliseconds, an ARP question per gateway the
    /// first time): not for the UI thread. <paramref name="keep"/>: adapters to list also when they are not connected.</summary>
    public static IReadOnlyList<Adapter> Read(IReadOnlyCollection<string>? keep = null)
    {
        if (Adapters is { } fake) return fake();
        keep ??= Chosen;
        var nlm = ReadConnections();
        var list = new List<Adapter>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var ip = nic.GetIPProperties();
                int index;
                try { index = ip.GetIPv4Properties()?.Index ?? 0; }
                catch (NetworkInformationException) { index = 0; } // no IPv4 on this adapter
                var v4 = ip.UnicastAddresses.Select(u => u.Address)
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes() is not [169, 254, ..]);
                // Shown: what is connected and has an address, and what the user ticked earlier (a phone that isn't plugged in
                // now). Not shown: the rest of what Windows lists, most of it filter drivers ("…-QoS Packet Scheduler-0000")
                // and tunnels that are not in use.
                if ((v4 is null || nic.OperationalStatus != OperationalStatus.Up) && !keep.Contains(nic.Id)) continue;
                var gateway = ip.GatewayAddresses.Select(g => g.Address)
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
                nlm.TryGetValue(Id(nic.Id), out var known);
                list.Add(new Adapter(nic.Id, nic.Name, nic.Description, nic.NetworkInterfaceType, nic.OperationalStatus == OperationalStatus.Up,
                    index, v4, gateway, known.Seen ? known.Connectivity : null, known.Seen ? known.Cost : null,
                    v4 is not null && gateway is not null ? MacOf(gateway, v4) : null));
            }
            catch (NetworkInformationException)
            {
                // An adapter that went away while it was read.
            }
        }
        return list;

        static Guid Id(string text) => Guid.TryParse(text, out var id) ? id : Guid.Empty;
    }

    private static readonly Dictionary<string, string?> Macs = []; // "gateway|source": asked once per session

    /// <summary>The gateway's hardware address, asked from the adapter that has <paramref name="source"/>. Null when it doesn't answer.</summary>
    private static string? MacOf(IPAddress gateway, IPAddress source)
    {
        var key = $"{gateway}|{source}";
        lock (Macs) if (Macs.TryGetValue(key, out var cached)) return cached;
        string? mac = null;
        try
        {
            var bytes = new byte[6];
            var length = (uint)bytes.Length;
#pragma warning disable CS0618 // Address: the 32-bit form is what SendARP takes
            if (SendARP((uint)gateway.Address, (uint)source.Address, bytes, ref length) == 0 && length > 0)
                mac = Convert.ToHexString(bytes, 0, (int)length);
#pragma warning restore CS0618
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { /* no answer */ }
        lock (Macs) Macs[key] = mac;
        return mac;
    }

    /// <summary>Per adapter: NLM_CONNECTIVITY flags and NLM_CONNECTION_COST. Empty when the Network List Manager can't be asked.
    /// Only adapters with an identified network are listed.</summary>
    private static Dictionary<Guid, (bool Seen, int Connectivity, uint? Cost)> ReadConnections()
    {
        var found = new Dictionary<Guid, (bool, int, uint?)>();
        INetworkListManager? manager = null;
        IEnumNetworkConnections? all = null;
        try
        {
            manager = (INetworkListManager)new NetworkListManagerCoClass();
            all = manager.GetNetworkConnections();
            while (all.Next(1, out var connection, out var fetched) == 0 && fetched == 1 && connection is not null)
            {
                try
                {
                    uint? cost = null;
                    try
                    {
                        ((INetworkConnectionCost)connection).GetCost(out var value);
                        cost = value;
                    }
                    catch (Exception ex) when (ex is InvalidCastException or COMException) { /* cost not known */ }
                    found[connection.GetAdapterId()] = (true, connection.GetConnectivity(), cost);
                }
                finally
                {
                    Marshal.ReleaseComObject(connection);
                }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException)
        {
            // Can't ask: every adapter reads as "not known", and the gateway decides.
        }
        finally
        {
            if (all is not null) Marshal.ReleaseComObject(all);
            if (manager is not null) Marshal.ReleaseComObject(manager);
        }
        return found;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destination, uint source, byte[] mac, ref uint length);

    // netlistmgr.h. InterfaceIsDual: the runtime supplies the IUnknown and IDispatch slots. Methods named _NotUsed only keep
    // the vtable order and must not be called.
    [ComImport]
    [Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkListManager
    {
        void GetNetworks_NotUsed();
        void GetNetwork_NotUsed();
        [return: MarshalAs(UnmanagedType.Interface)] IEnumNetworkConnections GetNetworkConnections();
    }

    [ComImport]
    [Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IEnumNetworkConnections
    {
        void NewEnum_NotUsed();
        [PreserveSig] int Next(uint count, [MarshalAs(UnmanagedType.Interface)] out INetworkConnection? connection, out uint fetched);
    }

    [ComImport]
    [Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkConnection
    {
        void GetNetwork_NotUsed();
        bool IsConnectedToInternet { [return: MarshalAs(UnmanagedType.VariantBool)] get; }
        bool IsConnected { [return: MarshalAs(UnmanagedType.VariantBool)] get; }
        int GetConnectivity();
        Guid GetConnectionId();
        Guid GetAdapterId();
    }

    [ComImport]
    [Guid("DCB0000A-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INetworkConnectionCost
    {
        void GetCost(out uint cost);
    }

    [ComImport]
    [Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B")]
    private class NetworkListManagerCoClass
    {
    }
}
