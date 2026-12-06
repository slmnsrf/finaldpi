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

    // ---- Broken system DNS vs offline ----

    private static IpReachability Ip(params FakeProbe[] probes) => new(probes);

    [Fact]
    public async Task Gate_DnsFailuresButIpReachable_IsSystemDnsBroken()
    {
        var report = Popular(0, failure: ProbeFailures.DnsFailed);
        var ip = Ip(FakeProbe.Fail("ip:1.1.1.1", ProbeFailures.ConnectFailed), FakeProbe.Ok("ip:8.8.8.8"), FakeProbe.Fail("ip:9.9.9.9"));

        Assert.True(ConnectivityGate.Evaluate(report).MostlyDnsFailures);
        Assert.Equal(NetworkCondition.SystemDnsBroken, await ConnectivityGate.ClassifyAsync(report, ip, CancellationToken.None));
    }

    [Fact]
    public async Task Gate_DnsFailuresAndIpUnreachable_IsOffline()
    {
        var report = Popular(0, failure: ProbeFailures.DnsFailed);
        var ip = Ip(FakeProbe.Fail("ip:1.1.1.1", ProbeFailures.ConnectFailed), FakeProbe.Fail("ip:8.8.8.8", ProbeFailures.Timeout));

        Assert.Equal(NetworkCondition.Offline, await ConnectivityGate.ClassifyAsync(report, ip, CancellationToken.None));
    }

    [Theory]
    [InlineData(ProbeFailures.ConnectFailed)]
    [InlineData(ProbeFailures.TlsFailed)] // captive portal
    [InlineData(ProbeFailures.TlsReset)]
    public async Task Gate_NonDnsFailures_Offline_WithoutIpCheck(string failure)
    {
        var probe = FakeProbe.Ok("ip:1.1.1.1");

        var condition = await ConnectivityGate.ClassifyAsync(Popular(0, failure: failure), Ip(probe), CancellationToken.None);

        Assert.Equal(NetworkCondition.Offline, condition);
        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    public async Task Gate_Online_SkipsIpCheck_NoIpCheck_IsOffline()
    {
        var probe = FakeProbe.Ok("ip:1.1.1.1");
        Assert.Equal(NetworkCondition.Online, await ConnectivityGate.ClassifyAsync(Popular(3), Ip(probe), CancellationToken.None));
        Assert.Equal(0, probe.Calls);

        Assert.Equal(NetworkCondition.Offline, await ConnectivityGate.ClassifyAsync(Popular(0, failure: ProbeFailures.DnsFailed), null, CancellationToken.None));
    }

    [Fact]
    public void Gate_MostlyDns_NeedsMajorityOfFailures()
    {
        var results = Enumerable.Range(0, 7).Select(i => new SuiteResult(TargetGroup.Popular, ProbeKind.Reachability,
            new ProbeResult($"site{i}", false, null, i < 3 ? ProbeFailures.DnsFailed : ProbeFailures.ConnectFailed))).ToList();

        var gate = ConnectivityGate.Evaluate(new SuiteReport(results));

        Assert.Equal(3, gate.DnsFailures);
        Assert.False(gate.MostlyDnsFailures);
    }

    [Fact]
    public async Task IpTlsProbe_ConnectsToTheLiteral_WithSni()
    {
        var transport = new FakeIpTls();
        var probe = new IpTlsProbe(IpReachability.DefaultTargets[0], transport);

        var r = await probe.RunAsync(CancellationToken.None);

        Assert.True(r.Ok);
        Assert.Equal("ip:1.1.1.1", r.Target);
        Assert.Equal([("1.1.1.1", "one.one.one.one", 443)], transport.Calls);
        Assert.Equal(["one.one.one.one", "dns.google", "dns.quad9.net"], IpReachability.DefaultTargets.Select(t => t.Sni));
    }

    [Fact]
    public async Task IpTlsProbe_TransportFailure_Classified()
    {
        var transport = new FakeIpTls { Failure = ProbeFailures.TlsFailed };

        var r = await new IpTlsProbe(IpReachability.DefaultTargets[1], transport).RunAsync(CancellationToken.None);

        Assert.False(r.Ok);
        Assert.Equal(ProbeFailures.TlsFailed, r.Failure);
    }

    private sealed class FakeIpTls : IIpTlsTransport
    {
        public List<(string Address, string Sni, int Port)> Calls { get; } = [];

        public string? Failure { get; init; }

        public Task<TimeSpan> HandshakeAsync(System.Net.IPAddress address, string sni, int port, CancellationToken ct)
        {
            Calls.Add((address.ToString(), sni, port));
            return Failure is null
                ? Task.FromResult(TimeSpan.FromMilliseconds(12))
                : Task.FromException<TimeSpan>(new ProbeFailureException(Failure));
        }
    }
}
