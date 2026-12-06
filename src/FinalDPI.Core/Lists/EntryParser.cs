using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace FinalDPI.Core.Lists;

/// <summary>
/// Normalises and validates user-typed or file-sourced list entries (spec §9).
/// Accepts URLs (<c>https://Discord.com/app</c>), wildcards (<c>*.foo.com</c>), <c>^exact</c> hosts,
/// <c>host:port</c>, IPv4/IPv6 addresses (with optional port, IPv6 in brackets) and CIDR networks.
/// Rejects anything that would cover too much (<c>com</c>, <c>localhost</c>, networks wider than
/// /8 for IPv4 or /16 for IPv6). Internationalised names are converted to punycode; the Turkish
/// dotted capital <c>İ</c> is lower-cased to <c>i</c> (not <c>i̇</c>) so <c>ŞİRKET.com.tr</c> means
/// <c>şirket.com.tr</c>.
/// </summary>
public static class EntryParser
{
    /// <summary>Minimum accepted IPv4 prefix length.</summary>
    public const int MinIPv4Prefix = 8;

    /// <summary>Minimum accepted IPv6 prefix length.</summary>
    public const int MinIPv6Prefix = 16;

    private const int MaxHostLength = 253;
    private const int MaxLabelLength = 63;
    private const int MaxInputLength = 2048;

    private static readonly IdnMapping Idn = new() { UseStd3AsciiRules = true, AllowUnassigned = false };

    /// <summary>Parses one entry.</summary>
    public static ParseResult Parse(string input) => Parse(input, allowTopLevelDomain: false);

    /// <summary>
    /// Parses one entry; <paramref name="allowTopLevelDomain"/> accepts a single label (<c>porn</c>) as a
    /// <see cref="EntryKind.Domain"/>. Only for curated data files such as OISD, never for user input.
    /// </summary>
    internal static ParseResult Parse(string input, bool allowTopLevelDomain)
    {
        ArgumentNullException.ThrowIfNull(input);
        var (entry, error) = ParseCore(input, allowTopLevelDomain);
        return new ParseResult(entry, input, error);
    }

    /// <summary>
    /// Parses a pasted block, one entry per line (LF or CRLF). Blank lines and lines starting with
    /// <c>#</c> are skipped; an entry whose canonical value already appeared earlier in the block is
    /// dropped. Results keep input order; rejected lines are all reported.
    /// </summary>
    public static IReadOnlyList<ParseResult> ParseMany(string block)
    {
        ArgumentNullException.ThrowIfNull(block);
        var results = new List<ParseResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawLine in block.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] == '#')
            {
                continue;
            }

            var r = Parse(line);
            if (r.Entry is not null && !seen.Add(r.Entry.Value))
            {
                continue;
            }

            results.Add(r);
        }

        return results;
    }

    private static (Entry? Entry, ParseError? Error) ParseCore(string input, bool allowTopLevelDomain)
    {
        var s = input.Trim();
        if (s.Length == 0)
        {
            return (null, ParseError.Empty);
        }

        if (s.Length > MaxInputLength)
        {
            return (null, ParseError.TooLong);
        }

        var exact = false;
        if (s[0] == '^')
        {
            exact = true;
            s = s[1..];
        }

        // Scheme: "https://", "http://", "wss://" ...
        var schemeEnd = s.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd >= 0)
        {
            if (!IsScheme(s.AsSpan(0, schemeEnd)))
            {
                return (null, ParseError.NotADomainOrIp);
            }

            s = s[(schemeEnd + 3)..];
        }

        // CIDR before path stripping, because both use '/'.
        var slash = s.IndexOf('/', StringComparison.Ordinal);
        if (slash > 0 && TryParseStrictIp(s[..slash], out var netAddress))
        {
            return ParseCidr(netAddress, s[(slash + 1)..]);
        }

        // Path, query, fragment.
        var cut = s.IndexOfAny(['/', '?', '#']);
        if (cut >= 0)
        {
            s = s[..cut];
        }

        // user:pass@
        var at = s.LastIndexOf('@');
        if (at >= 0)
        {
            s = s[(at + 1)..];
        }

        if (s.Length == 0)
        {
            return (null, ParseError.NotADomainOrIp);
        }

        // [v6]:port
        if (s[0] == '[')
        {
            var close = s.IndexOf(']', StringComparison.Ordinal);
            if (close < 0 || !IsEmptyOrPort(s.AsSpan(close + 1)) || !TryParseStrictIp(s[1..close], out var v6) || v6.AddressFamily != AddressFamily.InterNetworkV6)
            {
                return (null, ParseError.NotADomainOrIp);
            }

            return (IpEntry(v6), null);
        }

        var colons = s.Count(c => c == ':');
        if (colons >= 2)
        {
            return TryParseStrictIp(s, out var bareV6)
                ? (IpEntry(bareV6), null)
                : (null, ParseError.NotADomainOrIp);
        }

        if (colons == 1)
        {
            var colon = s.IndexOf(':', StringComparison.Ordinal);
            if (!IsEmptyOrPort(s.AsSpan(colon)))
            {
                return (null, ParseError.NotADomainOrIp);
            }

            s = s[..colon];
        }

        if (TryParseStrictIp(s, out var v4))
        {
            return (IpEntry(v4), null);
        }

        return ParseHost(s, exact, allowTopLevelDomain);
    }

    private static (Entry? Entry, ParseError? Error) ParseCidr(IPAddress address, string prefixText)
    {
        var maxPrefix = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (prefixText.Length is 0 or > 3 || !prefixText.All(char.IsAsciiDigit))
        {
            return (null, ParseError.NotADomainOrIp);
        }

        var prefix = int.Parse(prefixText, CultureInfo.InvariantCulture);
        if (prefix > maxPrefix)
        {
            return (null, ParseError.NotADomainOrIp);
        }

        var minPrefix = address.AddressFamily == AddressFamily.InterNetwork ? MinIPv4Prefix : MinIPv6Prefix;
        if (prefix < minPrefix)
        {
            return (null, ParseError.TooBroad);
        }

        var bytes = address.GetAddressBytes();
        for (var bit = prefix; bit < bytes.Length * 8; bit++)
        {
            bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
        }

        var network = new IPAddress(bytes);
        return (new Entry(EntryKind.Cidr, $"{network}/{prefix.ToString(CultureInfo.InvariantCulture)}"), null);
    }

    private static (Entry? Entry, ParseError? Error) ParseHost(string host, bool exact, bool allowTopLevelDomain)
    {
        if (host.StartsWith("*.", StringComparison.Ordinal))
        {
            if (exact)
            {
                return (null, ParseError.NotADomainOrIp);
            }

            host = host[2..];
        }
        else if (host.StartsWith('.') && !exact)
        {
            host = host[1..]; // ".foo.com" (adblock style) = foo.com and subdomains
        }

        if (host.EndsWith('.'))
        {
            host = host[..^1];
        }

        if (host.Length == 0)
        {
            return (null, ParseError.NotADomainOrIp);
        }

        // Turkish dotted capital I: lower-case to plain 'i' (invariant lowering keeps it or yields "i̇").
        host = host.Replace('İ', 'i').ToLowerInvariant();

        if (host.Length > MaxHostLength)
        {
            return (null, ParseError.TooLong);
        }

        var isAscii = true;
        foreach (var c in host)
        {
            if (c > 0x7F)
            {
                isAscii = false;
                break;
            }
        }

        if (!isAscii)
        {
            if (!TryIdn(host, toAscii: true, out var ascii))
            {
                return (null, ParseError.NotADomainOrIp);
            }

            host = ascii;
        }

        var labels = host.Split('.');
        foreach (var label in labels)
        {
            if (label.Length > MaxLabelLength)
            {
                return (null, ParseError.TooLong);
            }
        }

        if (host.Length > MaxHostLength)
        {
            return (null, ParseError.TooLong);
        }

        foreach (var label in labels)
        {
            if (!IsValidLabel(label))
            {
                return (null, ParseError.NotADomainOrIp);
            }

            if (label.StartsWith("xn--", StringComparison.Ordinal) && !TryIdn(label, toAscii: false, out _))
            {
                return (null, ParseError.NotADomainOrIp);
            }
        }

        if (labels[^1] == "localhost")
        {
            return (null, ParseError.Localhost);
        }

        if (labels.Length == 1 && !allowTopLevelDomain)
        {
            return (null, ParseError.BareTopLevelDomain);
        }

        if (labels[^1].All(char.IsAsciiDigit))
        {
            return (null, ParseError.NotADomainOrIp); // "1.2.3", "256.1.1.1": broken IPs, not hosts
        }

        return exact
            ? (new Entry(EntryKind.ExactDomain, "^" + host), null)
            : (new Entry(EntryKind.Domain, host), null);
    }

    private static bool IsValidLabel(string label)
    {
        if (label.Length == 0 || label[0] == '-' || label[^1] == '-')
        {
            return false;
        }

        foreach (var c in label)
        {
            if (!(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryIdn(string value, bool toAscii, out string result)
    {
        try
        {
            result = toAscii ? Idn.GetAscii(value) : Idn.GetUnicode(value);
            return true;
        }
        catch (ArgumentException)
        {
            result = string.Empty;
            return false;
        }
    }

    private static bool IsScheme(ReadOnlySpan<char> scheme)
    {
        if (scheme.Length == 0 || !char.IsAsciiLetter(scheme[0]))
        {
            return false;
        }

        foreach (var c in scheme)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Empty, or ":" followed by a port number 0–65535.</summary>
    private static bool IsEmptyOrPort(ReadOnlySpan<char> rest)
    {
        if (rest.Length == 0)
        {
            return true;
        }

        if (rest[0] != ':' || rest.Length is < 2 or > 6)
        {
            return false;
        }

        foreach (var c in rest[1..])
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return int.Parse(rest[1..], CultureInfo.InvariantCulture) <= 65535;
    }

    /// <summary>
    /// Dotted-quad IPv4 (four decimal parts 0–255) or IPv6 containing ':' and no zone id.
    /// Rejects the loose forms <see cref="IPAddress.TryParse(string, out IPAddress)"/> accepts ("1", "1.2").
    /// IPv4-mapped IPv6 addresses are returned as IPv4.
    /// </summary>
    private static bool TryParseStrictIp(string s, out IPAddress address)
    {
        address = IPAddress.None;
        if (s.Contains(':', StringComparison.Ordinal))
        {
            if (s.Contains('%', StringComparison.Ordinal) || !IPAddress.TryParse(s, out var v6) || v6.AddressFamily != AddressFamily.InterNetworkV6)
            {
                return false;
            }

            address = v6.IsIPv4MappedToIPv6 ? v6.MapToIPv4() : v6;
            return true;
        }

        var parts = s.Split('.');
        if (parts.Length != 4)
        {
            return false;
        }

        var bytes = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            var p = parts[i];
            if (p.Length is 0 or > 3 || !p.All(char.IsAsciiDigit))
            {
                return false;
            }

            var v = int.Parse(p, CultureInfo.InvariantCulture);
            if (v > 255)
            {
                return false;
            }

            bytes[i] = (byte)v;
        }

        address = new IPAddress(bytes);
        return true;
    }

    private static Entry IpEntry(IPAddress ip) => new(EntryKind.IpAddress, ip.ToString());
}
