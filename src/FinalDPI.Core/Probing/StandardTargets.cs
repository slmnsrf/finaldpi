namespace FinalDPI.Core.Probing;

/// <summary>The fixed probe targets from the plan's Global Constraints and spec §10.</summary>
public static class StandardTargets
{
    public static readonly IReadOnlyList<string> PopularHosts =
    [
        "www.google.com", "www.youtube.com", "www.reddit.com", "www.linkedin.com", "www.instagram.com", "x.com", "www.turkiye.gov.tr",
    ];

    public static readonly IReadOnlyList<string> DiscordHttpsHosts = ["discord.com", "cdn.discordapp.com"];

    /// <summary>Hosts whose DNS answers are checked for the Discord group (HTTPS hosts + gateway).</summary>
    public static readonly IReadOnlyList<string> DiscordDnsHosts = ["discord.com", "cdn.discordapp.com", "gateway.discord.gg"];

    /// <summary>Reported in the UI as "Roblox website reachable"; joining a game is not claimed.</summary>
    public static readonly IReadOnlyList<string> RobloxHttpsHosts = ["www.roblox.com"];

    /// <summary>The popular site used by the cheap health trigger.</summary>
    public const string HealthPopularHost = "www.google.com";

    /// <summary>All standard probes. Filter by enabled groups with <see cref="ProbeSuite"/>. User hosts are for Full mode.</summary>
    public static IReadOnlyList<ProbeEntry> Build(SinkholeSet sinkholes, IEnumerable<string>? userHosts = null)
    {
        ArgumentNullException.ThrowIfNull(sinkholes);
        var list = new List<ProbeEntry>();
        list.AddRange(DiscordHttpsHosts.Select(h => new ProbeEntry(TargetGroup.Discord, ProbeKind.Reachability, new TlsProbe(h))));
        list.Add(new ProbeEntry(TargetGroup.Discord, ProbeKind.Reachability, new GatewayProbe()));
        list.AddRange(DiscordDnsHosts.Select(h => new ProbeEntry(TargetGroup.Discord, ProbeKind.Dns, new DnsProbe(h, sinkholes))));
        list.AddRange(RobloxHttpsHosts.Select(h => new ProbeEntry(TargetGroup.Roblox, ProbeKind.Reachability, new TlsProbe(h))));
        list.AddRange(RobloxHttpsHosts.Select(h => new ProbeEntry(TargetGroup.Roblox, ProbeKind.Dns, new DnsProbe(h, sinkholes))));
        list.AddRange(PopularHosts.Select(h => new ProbeEntry(TargetGroup.Popular, ProbeKind.Reachability, new TlsProbe(h))));
        if (userHosts is not null)
        {
            var taken = list.Select(e => e.Probe.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            list.AddRange(userHosts
                .Where(h => taken.Add(h))
                .Select(h => new ProbeEntry(TargetGroup.User, ProbeKind.Reachability, new TlsProbe(h))));
        }

        return list;
    }

    /// <summary>Cheap health trigger: Discord gateway + one popular site (amendment A12).</summary>
    public static HealthProbe Health() => new(new GatewayProbe(), new TlsProbe(HealthPopularHost));
}
