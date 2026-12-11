using System.Net;
using System.Net.NetworkInformation;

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
}
