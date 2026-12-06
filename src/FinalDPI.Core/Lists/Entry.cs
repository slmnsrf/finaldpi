using System.Net;
using System.Net.Sockets;

namespace FinalDPI.Core.Lists;

/// <summary>What kind of target a list entry names.</summary>
public enum EntryKind
{
    /// <summary>A domain and all its subdomains (<c>discord.com</c>).</summary>
    Domain,

    /// <summary>Exactly one host name, no subdomains (<c>^discord.com</c>, Zapret syntax).</summary>
    ExactDomain,

    /// <summary>A single IPv4 or IPv6 address.</summary>
    IpAddress,

    /// <summary>An IPv4 or IPv6 network in CIDR notation, normalised to its network address.</summary>
    Cidr,
}

/// <summary>
/// One validated list entry. <see cref="Value"/> is canonical: lower-case punycode domains
/// (<c>discord.com</c>), <c>^</c>-prefixed exact hosts (<c>^discord.com</c>), canonical IP text
/// (<c>1.2.3.4</c>, <c>2606:4700::1111</c>) and normalised networks (<c>10.0.0.0/8</c>).
/// Create entries with <see cref="EntryParser"/>; the record does not re-validate.
/// </summary>
public sealed record Entry(EntryKind Kind, string Value)
{
    /// <summary>True for <see cref="EntryKind.Domain"/> and <see cref="EntryKind.ExactDomain"/>.</summary>
    public bool IsHost => Kind is EntryKind.Domain or EntryKind.ExactDomain;

    /// <summary>True for <see cref="EntryKind.IpAddress"/> and <see cref="EntryKind.Cidr"/>.</summary>
    public bool IsIp => Kind is EntryKind.IpAddress or EntryKind.Cidr;

    /// <summary>For host entries: the host name without the <c>^</c> marker. Otherwise <see cref="Value"/>.</summary>
    public string HostName => Kind == EntryKind.ExactDomain ? Value[1..] : Value;

    /// <summary>
    /// True when every connection matched by <paramref name="other"/> is also matched by this entry:
    /// a domain covers itself, its exact form and its subdomains; an exact host covers only itself;
    /// a network covers addresses and narrower networks inside it. Hosts never cover IPs and vice versa.
    /// </summary>
    public bool Covers(Entry other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (IsHost != other.IsHost)
        {
            return false;
        }

        if (IsHost)
        {
            return Kind == EntryKind.ExactDomain
                ? other.Kind == EntryKind.ExactDomain && other.Value == Value
                : IsSameOrSubdomain(other.HostName, Value);
        }

        var (outerAddress, outerPrefix) = ToNetwork(this);
        var (innerAddress, innerPrefix) = ToNetwork(other);
        if (outerAddress.AddressFamily != innerAddress.AddressFamily || outerPrefix > innerPrefix)
        {
            return false;
        }

        return new IPNetwork(outerAddress, outerPrefix).Contains(innerAddress);
    }

    /// <summary>True when <paramref name="host"/> equals <paramref name="domain"/> or is one of its subdomains.</summary>
    internal static bool IsSameOrSubdomain(string host, string domain) =>
        host.Length == domain.Length
            ? string.Equals(host, domain, StringComparison.Ordinal)
            : host.Length > domain.Length
              && host[host.Length - domain.Length - 1] == '.'
              && host.EndsWith(domain, StringComparison.Ordinal);

    private static (IPAddress Address, int Prefix) ToNetwork(Entry e)
    {
        if (e.Kind == EntryKind.IpAddress)
        {
            var ip = IPAddress.Parse(e.Value);
            return (ip, ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
        }

        var slash = e.Value.IndexOf('/', StringComparison.Ordinal);
        return (IPAddress.Parse(e.Value.AsSpan(0, slash)), int.Parse(e.Value.AsSpan(slash + 1), System.Globalization.CultureInfo.InvariantCulture));
    }
}
