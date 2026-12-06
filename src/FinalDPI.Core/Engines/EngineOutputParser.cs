using System.Globalization;
using System.Text.RegularExpressions;

namespace FinalDPI.Core.Engines;

/// <summary>Turns one engine stdout/stderr line into an <see cref="EngineEvent"/>, or null for anything else.</summary>
public static partial class EngineOutputParser
{
    public static EngineEvent? Parse(string line)
    {
        var s = line.TrimEnd('\r', '\n', ' ', '\t');
        if (s.Length == 0)
            return null;

        var m = ListsLoadedPattern().Match(s);
        if (m.Success
            && TryInt(m.Groups[1].Value, out var gen)
            && TryInt(m.Groups[2].Value, out var hosts)
            && TryInt(m.Groups[3].Value, out var ips))
            return new ListsLoaded(gen, hosts, ips);

        m = AutoHostPattern().Match(s);
        if (m.Success)
            return new AutoHost(m.Groups[1].Value.ToLowerInvariant());

        m = ZapretLoadedPattern().Match(s);
        if (m.Success && TryInt(m.Groups[1].Value, out var count))
            return new ListFileLoaded(m.Groups[3].Value, count, IsIpset: m.Groups[2].Value == "ip/subnets");

        return null;
    }

    private static bool TryInt(string s, out int value) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    [GeneratedRegex(@"^lists loaded: generation (\d{1,10}), (\d{1,10}) hosts, (\d{1,10}) ips$", RegexOptions.CultureInvariant)]
    private static partial Regex ListsLoadedPattern();

    // Host names only: letters, digits, hyphens, dots; must start with a letter or digit.
    [GeneratedRegex(@"^autohost ([A-Za-z0-9][A-Za-z0-9.-]{0,252})$", RegexOptions.CultureInvariant)]
    private static partial Regex AutoHostPattern();

    // nfq2/hostlist.c: "Loaded %d hosts from %s"; nfq2/ipset.c: "Loaded %d ip/subnets from %s".
    [GeneratedRegex(@"^Loaded (\d{1,10}) (hosts|ip/subnets) from (.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex ZapretLoadedPattern();
}
