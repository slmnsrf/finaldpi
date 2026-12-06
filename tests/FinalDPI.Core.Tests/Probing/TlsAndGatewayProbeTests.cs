using FinalDPI.Core.Probing;

namespace FinalDPI.Core.Tests.Probing;

public class TlsAndGatewayProbeTests
{
    private sealed class FakeHttps(Func<string, int, CancellationToken, Task<TimeSpan>> head) : IHttpsProbeTransport
    {
        public List<(string Host, int Port)> Calls { get; } = [];

        public Task<TimeSpan> HeadAsync(string host, int port, CancellationToken ct)
        {
            Calls.Add((host, port));
            return head(host, port, ct);
        }
    }

    private sealed class FakeWs(Func<Uri, CancellationToken, Task<string>> receive) : IWebSocketProbeTransport
    {
        public Task<string> ConnectAndReceiveFirstTextAsync(Uri uri, CancellationToken ct) => receive(uri, ct);
    }

    private static async Task<T> Hang<T>(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        throw new InvalidOperationException("unreachable");
    }

    [Fact]
    public async Task Tls_Ok_ReportsTransportLatency()
    {
        var t = new FakeHttps((_, _, _) => Task.FromResult(TimeSpan.FromMilliseconds(42)));
        var r = await new TlsProbe("www.google.com", t).RunAsync(CancellationToken.None);

        Assert.True(r.Ok);
        Assert.Equal("www.google.com", r.Target);
        Assert.Equal(TimeSpan.FromMilliseconds(42), r.Latency);
        Assert.Equal([("www.google.com", 443)], t.Calls);
    }

    [Theory]
    [InlineData(ProbeFailures.TlsReset)]
    [InlineData(ProbeFailures.TlsFailed)]
    [InlineData(ProbeFailures.ConnectFailed)]
    [InlineData(ProbeFailures.HttpFailed)]
    public async Task Tls_TransportFailure_CodePassedThrough(string code)
    {
        var t = new FakeHttps((_, _, _) => Task.FromException<TimeSpan>(new ProbeFailureException(code, "detail")));
        var r = await new TlsProbe("discord.com", t).RunAsync(CancellationToken.None);

        Assert.False(r.Ok);
        Assert.Null(r.Latency);
        Assert.Equal(code, r.Failure);
        Assert.Equal("detail", r.Detail);
    }

    [Fact]
    public async Task Tls_Hang_TimesOut()
    {
        var t = new FakeHttps((_, _, ct) => Hang<TimeSpan>(ct));
        var r = await new TlsProbe("discord.com", t, TimeSpan.FromMilliseconds(50)).RunAsync(CancellationToken.None);

        Assert.Equal(ProbeFailures.Timeout, r.Failure);
    }

    [Fact]
    public async Task Tls_UnexpectedException_IsError()
    {
        var t = new FakeHttps((_, _, _) => Task.FromException<TimeSpan>(new InvalidOperationException("x")));
        var r = await new TlsProbe("discord.com", t).RunAsync(CancellationToken.None);

        Assert.Equal(ProbeFailures.Error, r.Failure);
    }

    [Fact]
    public async Task Tls_CallerCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var t = new FakeHttps((_, _, ct) => Hang<TimeSpan>(ct));
        var run = new TlsProbe("discord.com", t, TimeSpan.FromSeconds(30)).RunAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public void Tls_DefaultTimeoutIsSixSeconds() => Assert.Equal(TimeSpan.FromSeconds(6), TlsProbe.DefaultTimeout);

    [Fact]
    public async Task Gateway_HelloOp10_Ok()
    {
        Uri? seen = null;
        var ws = new FakeWs((u, _) => { seen = u; return Task.FromResult("""{"t":null,"s":null,"op":10,"d":{"heartbeat_interval":41250}}"""); });
        var r = await new GatewayProbe(ws).RunAsync(CancellationToken.None);

        Assert.True(r.Ok, r.Failure);
        Assert.NotNull(r.Latency);
        Assert.Equal(new Uri("wss://gateway.discord.gg/?v=10&encoding=json"), seen);
        Assert.Equal(GatewayProbe.DefaultTarget, r.Target);
    }

    [Theory]
    [InlineData("""{"op":0,"d":{}}""")]
    [InlineData("""<html>blocked</html>""")]
    [InlineData("""{"op":"10"}""")]
    [InlineData("""[]""")]
    public async Task Gateway_UnexpectedFirstFrame_Fails(string frame)
    {
        var r = await new GatewayProbe(new FakeWs((_, _) => Task.FromResult(frame))).RunAsync(CancellationToken.None);

        Assert.False(r.Ok);
        Assert.Equal(ProbeFailures.WsUnexpected, r.Failure);
    }

    [Fact]
    public async Task Gateway_TransportFailure_Classified()
    {
        var r = await new GatewayProbe(new FakeWs((_, _) => Task.FromException<string>(new ProbeFailureException(ProbeFailures.WsFailed))))
            .RunAsync(CancellationToken.None);

        Assert.Equal(ProbeFailures.WsFailed, r.Failure);
    }

    [Fact]
    public async Task Gateway_Hang_TimesOut()
    {
        var r = await new GatewayProbe(new FakeWs((_, ct) => Hang<string>(ct)), timeout: TimeSpan.FromMilliseconds(50))
            .RunAsync(CancellationToken.None);

        Assert.Equal(ProbeFailures.Timeout, r.Failure);
    }
}
