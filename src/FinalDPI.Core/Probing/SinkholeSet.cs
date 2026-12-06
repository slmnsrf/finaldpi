using System.Net;
using System.Text.Json;

namespace FinalDPI.Core.Probing;

public enum SinkholeKind
{
    /// <summary>A known (Turkish) block-page / censorship answer.</summary>
    BlockPage,

    /// <summary>An address no public site resolves to (unspecified, loopback, private, CGNAT, link-local, ULA).</summary>
    Bogon,
}

public sealed record SinkholeEntry(string Value, SinkholeKind Kind, string? Note);

/// <summary>
/// Addresses that count as DNS redirection evidence (<see cref="ProbeFailures.Poisoned"/>).
/// Loaded from <c>data/presets/sinkholes.json</c>; entries are single IPs or CIDR networks, v4 or v6.
/// IPv4-mapped IPv6 answers are matched as IPv4.
/// </summary>
public sealed class SinkholeSet
{
    private readonly List<(IPNetwork Network, SinkholeEntry Entry)> _networks;

    private SinkholeSet(List<(IPNetwork, SinkholeEntry)> networks)
    {
        _networks = networks;
        Entries = networks.Select(n => n.Item2).ToList();
    }

    public IReadOnlyList<SinkholeEntry> Entries { get; }

    public static SinkholeSet Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>Parses <c>{ "entries": [ { "value", "kind": "block_page"|"bogon", "note"? } ] }</c>. Throws <see cref="FormatException"/> on bad data.</summary>
    public static SinkholeSet Parse(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            throw new FormatException("sinkholes: invalid JSON", ex);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("entries", out var entries)
                || entries.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException("sinkholes: missing 'entries' array");
            }

            var list = new List<(IPNetwork, SinkholeEntry)>();
            foreach (var e in entries.EnumerateArray())
            {
                var value = GetString(e, "value") ?? throw new FormatException("sinkholes: entry without 'value'");
                var kind = GetString(e, "kind") switch
                {
                    "block_page" => SinkholeKind.BlockPage,
                    "bogon" => SinkholeKind.Bogon,
                    var k => throw new FormatException($"sinkholes: unknown kind '{k}' for {value}"),
                };
                var entry = new SinkholeEntry(value, kind, GetString(e, "note"));
                list.Add((ParseNetwork(value), entry));
            }

            return new SinkholeSet(list);
        }
    }

    /// <summary>Builds a set from bare values (all treated as <see cref="SinkholeKind.Bogon"/> unless the value is a single IP, which counts as a block page).</summary>
    public static SinkholeSet FromValues(IEnumerable<string> values)
        => new(values.Select(v => (ParseNetwork(v), new SinkholeEntry(v, v.Contains('/') ? SinkholeKind.Bogon : SinkholeKind.BlockPage, null))).ToList());

    public bool Contains(IPAddress address) => Match(address) is not null;

    public SinkholeEntry? Match(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        foreach (var (network, entry) in _networks)
        {
            if (network.BaseAddress.AddressFamily == address.AddressFamily && network.Contains(address))
            {
                return entry;
            }
        }

        return null;
    }

    private static string? GetString(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static IPNetwork ParseNetwork(string value)
    {
        if (!value.Contains('/'))
        {
            if (!IPAddress.TryParse(value, out var ip))
            {
                throw new FormatException($"sinkholes: '{value}' is not an IP address");
            }

            return new IPNetwork(ip, ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128);
        }

        // Keep data canonical: reject host bits after the prefix (e.g. 10.0.0.1/8), which IPNetwork may silently mask.
        var slash = value.IndexOf('/');
        return IPNetwork.TryParse(value, out var net)
               && IPAddress.TryParse(value.AsSpan(0, slash), out var written)
               && written.Equals(net.BaseAddress)
            ? net
            : throw new FormatException($"sinkholes: '{value}' is not a canonical CIDR network");
    }
}
