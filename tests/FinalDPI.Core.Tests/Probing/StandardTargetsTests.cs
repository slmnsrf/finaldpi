using FinalDPI.Core.Probing;

namespace FinalDPI.Core.Tests.Probing;

public class StandardTargetsTests
{
    private static readonly SinkholeSet Sinkholes = SinkholeSet.FromValues(["195.175.254.2"]);

    [Fact]
    public void PopularSites_AreTheSevenFromThePlan()
        => Assert.Equal(
            ["www.google.com", "www.youtube.com", "www.reddit.com", "www.linkedin.com", "www.instagram.com", "x.com", "www.turkiye.gov.tr"],
            StandardTargets.PopularHosts);

    [Fact]
    public void Build_HasDiscordRobloxPopularAndDnsEntries()
    {
        var entries = StandardTargets.Build(Sinkholes);
        string[] Targets(TargetGroup g, ProbeKind k) => entries.Where(e => e.Group == g && e.Kind == k).Select(e => e.Probe.Target).ToArray();

        Assert.Equal(["discord.com", "cdn.discordapp.com", GatewayProbe.DefaultTarget], Targets(TargetGroup.Discord, ProbeKind.Reachability));
        Assert.Equal(["dns:discord.com", "dns:cdn.discordapp.com", "dns:gateway.discord.gg"], Targets(TargetGroup.Discord, ProbeKind.Dns));
        Assert.Equal(["www.roblox.com"], Targets(TargetGroup.Roblox, ProbeKind.Reachability));
        Assert.Equal(["dns:www.roblox.com"], Targets(TargetGroup.Roblox, ProbeKind.Dns));
        Assert.Equal(StandardTargets.PopularHosts, Targets(TargetGroup.Popular, ProbeKind.Reachability));
        Assert.Empty(Targets(TargetGroup.User, ProbeKind.Reachability));
    }

    [Fact]
    public void Build_UserHosts_OnlyWhenGiven()
    {
        var entries = StandardTargets.Build(Sinkholes, ["example.org"]);
        Assert.Contains(entries, e => e.Group == TargetGroup.User && e.Probe.Target == "example.org");
    }

    [Fact]
    public void Build_SuiteWithRobloxDisabled_HasNoRobloxProbes()
    {
        var suite = new ProbeSuite(StandardTargets.Build(Sinkholes), new HashSet<TargetGroup> { TargetGroup.Discord });
        Assert.DoesNotContain(suite.Active, e => e.Group == TargetGroup.Roblox);
        Assert.Contains(suite.Active, e => e.Group == TargetGroup.Popular);
    }

    [Fact]
    public void Health_IsGatewayPlusOnePopular()
    {
        var h = StandardTargets.Health();
        Assert.Equal(GatewayProbe.DefaultTarget, h.Gateway.Target);
        Assert.Equal("www.google.com", h.Popular.Target);
    }
}
