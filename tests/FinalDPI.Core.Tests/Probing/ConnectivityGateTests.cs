using FinalDPI.Core.Probing;

namespace FinalDPI.Core.Tests.Probing;

public class ConnectivityGateTests
{
    private static SuiteReport Popular(int okCount, int total = 7, string failure = ProbeFailures.Timeout)
        => new(Enumerable.Range(0, total).Select(i => new SuiteResult(TargetGroup.Popular, ProbeKind.Reachability,
            i < okCount
                ? new ProbeResult($"site{i}", true, TimeSpan.FromMilliseconds(20), null)
                : new ProbeResult($"site{i}", false, null, failure))).ToList());

    [Fact]
    public void Gate_TwoOfSevenOnline_IsOffline()
    {
        Assert.False(ConnectivityGate.IsOnline(Popular(2)));
        var r = ConnectivityGate.Evaluate(Popular(2));
        Assert.Equal(2, r.PopularOk);
        Assert.Equal(7, r.PopularTotal);
    }

    [Fact]
    public void Gate_ThreeOfSevenOnline_IsOnline() => Assert.True(ConnectivityGate.IsOnline(Popular(3)));

    [Fact]
    public void Gate_CaptivePortal_CertFailuresEverywhere_IsOffline()
        => Assert.False(ConnectivityGate.IsOnline(Popular(0, failure: ProbeFailures.TlsFailed)));

    [Fact]
    public void Gate_IgnoresDiscordAndDns_OnlyPopularCounts()
    {
        var results = new List<SuiteResult>
        {
            new(TargetGroup.Discord, ProbeKind.Reachability, new ProbeResult("discord.com", true, TimeSpan.FromMilliseconds(5), null)),
            new(TargetGroup.Discord, ProbeKind.Dns, new ProbeResult("dns:discord.com", true, TimeSpan.FromMilliseconds(5), null)),
            new(TargetGroup.Popular, ProbeKind.Dns, new ProbeResult("dns:www.google.com", true, TimeSpan.FromMilliseconds(5), null)),
            new(TargetGroup.Popular, ProbeKind.Reachability, new ProbeResult("www.google.com", true, TimeSpan.FromMilliseconds(5), null)),
            new(TargetGroup.Popular, ProbeKind.Reachability, new ProbeResult("x.com", true, TimeSpan.FromMilliseconds(5), null)),
        };

        Assert.False(ConnectivityGate.IsOnline(new SuiteReport(results)));
    }

    [Fact]
    public async Task Health_BothOk_Healthy()
    {
        var r = await new HealthProbe(FakeProbe.Ok("wss://gateway"), FakeProbe.Ok("www.google.com")).RunAsync(CancellationToken.None);
        Assert.Equal(HealthStatus.Healthy, r.Status);
    }

    [Fact]
    public async Task Health_DiscordDown_PopularOk_TargetFailing()
    {
        var r = await new HealthProbe(FakeProbe.Fail("wss://gateway"), FakeProbe.Ok("www.google.com")).RunAsync(CancellationToken.None);
        Assert.Equal(HealthStatus.TargetFailing, r.Status);
    }

    [Fact]
    public async Task Health_PopularDown_NetworkSuspect_NeedsFullGate()
    {
        var r = await new HealthProbe(FakeProbe.Fail("wss://gateway"), FakeProbe.Fail("www.google.com")).RunAsync(CancellationToken.None);
        Assert.Equal(HealthStatus.NetworkSuspect, r.Status);
        var r2 = await new HealthProbe(FakeProbe.Ok("wss://gateway"), FakeProbe.Fail("www.google.com")).RunAsync(CancellationToken.None);
        Assert.Equal(HealthStatus.NetworkSuspect, r2.Status);
    }
}
