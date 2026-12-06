using System.Net;
using System.Text;
using FinalDPI.Core.Isp;

namespace FinalDPI.Core.Tests.Isp;

public class IspDetectorTests
{
    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<Uri?> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri);
            return respond(request, cancellationToken);
        }
    }

    private static readonly AsnMapper Mapper = new(new Dictionary<int, IspId> { [9121] = IspId.TurkTelekom });

    private static FakeHandler Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));

    [Fact]
    public async Task Detect_ParsesIpinfo()
    {
        var handler = Json("""{ "ip": "203.0.113.7", "org": "AS9121 Turk Telekomunikasyon Anonim Sirketi", "country": "TR" }""");
        var detector = new IspDetector(new HttpClient(handler), Mapper);

        var (isp, asn, org) = await detector.DetectAsync(CancellationToken.None);

        Assert.Equal(IspId.TurkTelekom, isp);
        Assert.Equal(9121, asn);
        Assert.Equal("Turk Telekomunikasyon Anonim Sirketi", org);
        Assert.Equal(IspDetector.Endpoint, handler.Requests.Single());
    }

    [Fact]
    public async Task Detect_OrgKeywordFallback()
    {
        var detector = new IspDetector(new HttpClient(Json("""{ "org": "AS64512 Superonline Iletisim" }""")), Mapper);

        var (isp, asn, _) = await detector.DetectAsync(CancellationToken.None);

        Assert.Equal(IspId.Superonline, isp);
        Assert.Equal(64512, asn);
    }

    [Theory]
    [InlineData("""{ "ip": "203.0.113.7" }""")]
    [InlineData("""{ "org": 42 }""")]
    [InlineData("not json")]
    public async Task Detect_MalformedIsUnknown(string body)
    {
        var detector = new IspDetector(new HttpClient(Json(body)), Mapper);

        var (isp, asn, org) = await detector.DetectAsync(CancellationToken.None);

        Assert.Equal(IspId.Unknown, isp);
        Assert.Null(asn);
        Assert.Null(org);
    }

    [Fact]
    public async Task Detect_HttpErrorIsUnknown()
    {
        var detector = new IspDetector(new HttpClient(Json("{}", HttpStatusCode.TooManyRequests)), Mapper);

        Assert.Equal(IspId.Unknown, (await detector.DetectAsync(CancellationToken.None)).Isp);
    }

    [Fact]
    public async Task Detect_NetworkFailureIsUnknown()
    {
        var handler = new FakeHandler((_, _) => throw new HttpRequestException("no route"));
        var detector = new IspDetector(new HttpClient(handler), Mapper);

        Assert.Equal(IspId.Unknown, (await detector.DetectAsync(CancellationToken.None)).Isp);
    }

    [Fact]
    public async Task Detect_TimeoutIsUnknown()
    {
        var handler = new FakeHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var detector = new IspDetector(new HttpClient(handler), Mapper, TimeSpan.FromMilliseconds(50));

        var result = await detector.DetectAsync(CancellationToken.None);

        Assert.Equal(IspId.Unknown, result.Isp);
    }

    [Fact]
    public async Task Detect_CallerCancellationPropagates()
    {
        var handler = new FakeHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var detector = new IspDetector(new HttpClient(handler), Mapper);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => detector.DetectAsync(cts.Token));
    }

    [Fact]
    public void DefaultTimeoutIsFiveSeconds() => Assert.Equal(TimeSpan.FromSeconds(5), IspDetector.DefaultTimeout);
}
