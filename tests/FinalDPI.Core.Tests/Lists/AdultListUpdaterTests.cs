using System.IO.Compression;
using System.Net;
using System.Text;
using FinalDPI.Core.Lists;

namespace FinalDPI.Core.Tests.Lists;

public sealed class AdultListUpdaterTests : IDisposable
{
    private const string Header = "# Version: 202612061642\n# Title: oisd nsfw\n# Syntax: Domains (wildcards) without *.\n\n";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fdpi-adult-" + Guid.NewGuid().ToString("N"));
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeHandler _handler = new();
    private readonly HttpClient _http;

    public AdultListUpdaterTests()
    {
        Directory.CreateDirectory(_dir);
        _http = new HttpClient(_handler);
    }

    public void Dispose()
    {
        _http.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private AdultListUpdater Updater(string? bundled = null) => new(_http, _dir, _clock, bundled);

    private static string Body(int lines, string header = Header)
    {
        var sb = new StringBuilder(header);
        for (var i = 0; i < lines; i++)
        {
            sb.Append("site").Append(i).Append(".example\n");
        }

        return sb.ToString();
    }

    private static void WriteGz(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = File.Create(path);
        using var gz = new GZipStream(fs, CompressionLevel.Fastest);
        gz.Write(Encoding.UTF8.GetBytes(text));
    }

    [Fact]
    public async Task Adult_AcceptsValidDownload()
    {
        _handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body(100_000)) };
        var u = Updater();

        Assert.True(await u.RefreshIfDueAsync(CancellationToken.None));

        Assert.Equal(AdultListUpdater.SourceUrl, _handler.LastUri?.ToString());
        Assert.Equal(_clock.GetUtcNow(), u.LastSuccess);
        Assert.True(File.Exists(u.ListPath));
        var entries = u.Load().ToList();
        Assert.Equal(100_000, entries.Count);
        Assert.All(entries.Take(10), e => Assert.Equal(EntryKind.Domain, e.Kind));
    }

    [Fact]
    public async Task Adult_RejectsTruncatedDownload()
    {
        var u = Updater();
        WriteGz(u.ListPath, Header + "previous.example\n");
        _handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body(50)) };

        Assert.False(await u.RefreshIfDueAsync(CancellationToken.None));

        Assert.Equal(["previous.example"], u.Load().Select(e => e.Value));
        Assert.Null(u.LastSuccess);
    }

    [Fact]
    public async Task Adult_RejectsWrongHeader()
    {
        _handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body(100_000, "# Title: something else\n")) };
        var u = Updater();

        Assert.False(await u.RefreshIfDueAsync(CancellationToken.None));
        Assert.False(File.Exists(u.ListPath));
    }

    [Fact]
    public async Task Adult_HttpErrorAndNetworkFailure_ReturnFalse()
    {
        _handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        Assert.False(await Updater().RefreshIfDueAsync(CancellationToken.None));

        _clock.Advance(TimeSpan.FromHours(2));
        _handler.Respond = _ => throw new HttpRequestException("no route");
        Assert.False(await Updater().RefreshIfDueAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Adult_NotDueWithin24h()
    {
        _handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body(100_000)) };
        Assert.True(await Updater().RefreshIfDueAsync(CancellationToken.None));
        Assert.Equal(1, _handler.Calls);

        _clock.Advance(TimeSpan.FromHours(23));
        Assert.False(await Updater().RefreshIfDueAsync(CancellationToken.None)); // new instance: state is persisted
        Assert.Equal(1, _handler.Calls);

        _clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
        Assert.True(await Updater().RefreshIfDueAsync(CancellationToken.None));
        Assert.Equal(2, _handler.Calls);
    }

    [Fact]
    public async Task Adult_AfterFailure_RetriesHourlyNotImmediately()
    {
        _handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        var u = Updater();
        await u.RefreshIfDueAsync(CancellationToken.None);

        _clock.Advance(TimeSpan.FromMinutes(30));
        await u.RefreshIfDueAsync(CancellationToken.None);
        Assert.Equal(1, _handler.Calls);

        _clock.Advance(TimeSpan.FromMinutes(31));
        await u.RefreshIfDueAsync(CancellationToken.None);
        Assert.Equal(2, _handler.Calls);
    }

    [Fact]
    public async Task Adult_CallerCancellation_Propagates()
    {
        _handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body(10)) };
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Updater().RefreshIfDueAsync(cts.Token));
    }

    [Fact]
    public void Adult_ParsesWildcardFormat()
    {
        var u = Updater();
        WriteGz(u.ListPath, "# comment\n\nfoo.com\n");

        var entries = u.Load().ToList();

        Assert.Single(entries);
        Assert.Equal(new Entry(EntryKind.Domain, "foo.com"), entries[0]);
    }

    [Fact]
    public void Adult_KeepsWholeAdultTopLevelDomains()
    {
        // OISD lists whole TLDs such as "porn" and "xxx" on purpose; user input "com" stays rejected elsewhere.
        var u = Updater();
        WriteGz(u.ListPath, Header + "porn\nxxx\nlocalhost\nfoo.com\n");

        Assert.Equal(["porn", "xxx", "foo.com"], u.Load().Select(e => e.Value));
    }

    [Fact]
    public void Adult_Load_FallsBackToBundledThenEmpty()
    {
        var bundled = Path.Combine(_dir, "bundled", "adult-oisd-nsfw.txt.gz");
        WriteGz(bundled, Header + "bundled.example\n");

        Assert.Equal(["bundled.example"], Updater(bundled).Load().Select(e => e.Value));
        Assert.Empty(Updater().Load());
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        public int Calls { get; private set; }

        public Uri? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            LastUri = request.RequestUri;
            return Task.FromResult(Respond(request));
        }
    }
}
