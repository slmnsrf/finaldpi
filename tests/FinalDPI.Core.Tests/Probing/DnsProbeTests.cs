using System.Net;
using System.Net.Sockets;
using FinalDPI.Core.Probing;

namespace FinalDPI.Core.Tests.Probing;

public class DnsProbeTests
{
    private static readonly SinkholeSet Sinkholes = SinkholeSet.FromValues(
        ["195.175.254.2", "0.0.0.0/8", "127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "::1/128"]);

    private static DnsProbe Probe(Func<string, CancellationToken, Task<IPAddress[]>> resolve, TimeSpan? timeout = null)
        => new("discord.com", Sinkholes, resolve, timeout);

    private static Func<string, CancellationToken, Task<IPAddress[]>> Answers(params string[] ips)
        => (_, _) => Task.FromResult(ips.Select(IPAddress.Parse).ToArray());

    [Fact]
    public async Task DnsProbe_SinkholeIsPoisoned()
    {
        var r = await Probe(Answers("195.175.254.2")).RunAsync(CancellationToken.None);

        Assert.False(r.Ok);
        Assert.Equal(ProbeFailures.Poisoned, r.Failure);
        Assert.Equal("195.175.254.2", r.Detail);
        Assert.Equal("dns:discord.com", r.Target);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("10.1.2.3")]
    [InlineData("172.20.0.1")]
    [InlineData("192.168.1.1")]
    [InlineData("100.64.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:195.175.254.2")] // v4-mapped v6 is normalised
    public async Task DnsProbe_BogonAnswerIsPoisoned(string ip)
    {
        var r = await Probe(Answers("162.159.128.233", ip)).RunAsync(CancellationToken.None);
        Assert.Equal(ProbeFailures.Poisoned, r.Failure);
    }

    [Fact]
    public async Task DnsProbe_PublicAnswer_Ok()
    {
        var r = await Probe(Answers("162.159.128.233", "2606:4700::6810:1")).RunAsync(CancellationToken.None);

        Assert.True(r.Ok);
        Assert.Null(r.Failure);
        Assert.NotNull(r.Latency);
    }

    [Fact]
    public async Task DnsProbe_ResolverTimeout_IsDnsTimeout_NotPoisoned()
    {
        var r = await Probe((_, ct) => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => Array.Empty<IPAddress>(), CancellationToken.None),
            TimeSpan.FromMilliseconds(50)).RunAsync(CancellationToken.None);

        Assert.False(r.Ok);
        Assert.Equal(ProbeFailures.DnsTimeout, r.Failure);
    }

    [Fact]
    public async Task DnsProbe_ResolverIgnoringCancellation_StillTimesOut()
    {
        var never = new TaskCompletionSource<IPAddress[]>();
        var r = await Probe((_, _) => never.Task, TimeSpan.FromMilliseconds(50)).RunAsync(CancellationToken.None);

        Assert.Equal(ProbeFailures.DnsTimeout, r.Failure);
    }

    [Theory]
    [InlineData(SocketError.TryAgain, ProbeFailures.DnsTimeout)]
    [InlineData(SocketError.TimedOut, ProbeFailures.DnsTimeout)]
    [InlineData(SocketError.HostNotFound, ProbeFailures.DnsNxDomain)]
    [InlineData(SocketError.NoData, ProbeFailures.DnsFailed)]
    public async Task DnsProbe_SocketErrors_Classified(SocketError error, string expected)
    {
        var r = await Probe((_, _) => Task.FromException<IPAddress[]>(new SocketException((int)error))).RunAsync(CancellationToken.None);
        Assert.Equal(expected, r.Failure);
    }

    [Fact]
    public async Task DnsProbe_EmptyAnswer_IsDnsFailed()
    {
        var r = await Probe(Answers()).RunAsync(CancellationToken.None);
        Assert.Equal(ProbeFailures.DnsFailed, r.Failure);
    }

    [Fact]
    public async Task DnsProbe_CallerCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var p = Probe((_, ct) => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => Array.Empty<IPAddress>(), CancellationToken.None),
            TimeSpan.FromSeconds(30));
        var run = p.RunAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }
}
