namespace FinalDPI.Core.Dns;

/// <summary>DNS configuration of one network adapter, keyed by its stable interface GUID.</summary>
/// <param name="InterfaceId">Stable adapter identity (interface GUID string).</param>
/// <param name="InterfaceIndex">Current interface index (may change across reboots; refreshed on read).</param>
/// <param name="V4">Statically configured IPv4 DNS servers, in order. Empty when <paramref name="V4Dhcp"/>.</param>
/// <param name="V6">Statically configured IPv6 DNS servers, in order. Empty when <paramref name="V6Dhcp"/>.</param>
public sealed record AdapterDnsSnapshot(
    string InterfaceId,
    int InterfaceIndex,
    string Alias,
    IReadOnlyList<string> V4,
    bool V4Dhcp,
    IReadOnlyList<string> V6,
    bool V6Dhcp)
{
    /// <summary>True when the adapter points only at loopback resolvers (e.g. a local DnsCrypt-Proxy).</summary>
    public bool IsLoopbackOnly =>
        (V4.Count > 0 || V6.Count > 0) &&
        V4.All(a => a.StartsWith("127.", StringComparison.Ordinal)) &&
        V6.All(a => a is "::1");
}
