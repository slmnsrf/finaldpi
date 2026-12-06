using FinalDPI.Core.Probing;

namespace FinalDPI.Core.Tests.Probing;

/// <summary>Real-network smoke tests; skipped by default (see <see cref="NetworkFactAttribute"/>).</summary>
[Trait("Category", "Network")]
public class NetworkProbeTests
{
    [NetworkFact]
    public async Task Tls_Google_Ok()
    {
        var r = await new TlsProbe("www.google.com").RunAsync(CancellationToken.None);
        Assert.True(r.Ok, $"{r.Failure} {r.Detail}");
        Assert.NotNull(r.Latency);
    }

    [NetworkFact]
    public async Task Tls_WrongHostCert_Fails()
    {
        // wrong.host.badssl.com serves a certificate for another name.
        var r = await new TlsProbe("wrong.host.badssl.com").RunAsync(CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Equal(ProbeFailures.TlsFailed, r.Failure);
    }

    [NetworkFact]
    public async Task Dns_Google_NotPoisoned()
    {
        var r = await new DnsProbe("www.google.com", SinkholeSet.Load(Path.Combine(SinkholeSetTests.RepoRoot(), "data", "presets", "sinkholes.json")))
            .RunAsync(CancellationToken.None);
        Assert.True(r.Ok, $"{r.Failure} {r.Detail}");
    }

    [NetworkFact]
    public async Task Gateway_Discord_ReportsResult()
    {
        // Discord may be blocked on the test network; only assert that the probe classifies, never throws.
        var r = await new GatewayProbe().RunAsync(CancellationToken.None);
        Assert.True(r.Ok || r.Failure is not null);
    }
}
