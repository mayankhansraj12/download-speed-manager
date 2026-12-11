using System.Net;

namespace Dsm.Platform;

/// <summary>A network a connection can be pinned to: an adapter, its index and the address to bind.</summary>
public sealed record NetLink(string Id, string Name, int Index, IPAddress V4, bool Metered = false)
{
    /// <summary>A new address is a new network as far as connections go: its pool starts empty.</summary>
    public string Key => $"{Id}|{V4}";
}
