using System.Net;
using FinalDPI.Core.Probing;

namespace FinalDPI.Core.Tests.Probing;

public class SinkholeSetTests
{
    private const string Json = """
        {
          "comment": "test",
          "entries": [
            { "value": "195.175.254.2", "kind": "block_page", "note": "TR block page" },
            { "value": "10.0.0.0/8", "kind": "bogon" },
            { "value": "fc00::/7", "kind": "bogon" }
          ]
        }
        """;

    [Fact]
    public void Parse_ReadsEntriesAndKinds()
    {
        var set = SinkholeSet.Parse(Json);

        Assert.Equal(3, set.Entries.Count);
        Assert.Equal(SinkholeKind.BlockPage, set.Entries[0].Kind);
        Assert.Equal("TR block page", set.Entries[0].Note);
        Assert.Equal(SinkholeKind.Bogon, set.Entries[1].Kind);
    }

    [Theory]
    [InlineData("195.175.254.2", true)]
    [InlineData("195.175.254.3", false)]
    [InlineData("10.255.0.1", true)]
    [InlineData("11.0.0.1", false)]
    [InlineData("fd12::1", true)]
    [InlineData("2606:4700::1", false)]
    [InlineData("::ffff:10.0.0.1", true)]
    public void Contains_MatchesExactAndCidr(string ip, bool expected)
        => Assert.Equal(expected, SinkholeSet.Parse(Json).Contains(IPAddress.Parse(ip)));

    [Fact]
    public void Match_ReturnsEntry()
    {
        var hit = SinkholeSet.Parse(Json).Match(IPAddress.Parse("195.175.254.2"));
        Assert.NotNull(hit);
        Assert.Equal(SinkholeKind.BlockPage, hit.Kind);
    }

    [Theory]
    [InlineData("""{ "entries": [ { "value": "not-an-ip", "kind": "bogon" } ] }""")]
    [InlineData("""{ "entries": [ { "value": "1.2.3.4", "kind": "weird" } ] }""")]
    [InlineData("""{ "entries": [ { "value": "10.0.0.1/8", "kind": "bogon" } ] }""")]
    [InlineData("""{ "nothing": [] }""")]
    public void Parse_RejectsBadData(string json)
        => Assert.ThrowsAny<FormatException>(() => SinkholeSet.Parse(json));

    [Fact]
    public void ShippedFile_LoadsAndContainsSeed()
    {
        var set = SinkholeSet.Load(Path.Combine(RepoRoot(), "data", "presets", "sinkholes.json"));

        var blockPage = set.Match(IPAddress.Parse("195.175.254.2"));
        Assert.NotNull(blockPage);
        Assert.Equal(SinkholeKind.BlockPage, blockPage.Kind);
        foreach (var bogon in new[] { "0.0.0.0", "127.0.0.1", "127.9.9.9", "10.0.0.1", "172.31.255.255", "192.168.0.1", "100.127.0.1" })
        {
            var hit = set.Match(IPAddress.Parse(bogon));
            Assert.NotNull(hit);
            Assert.Equal(SinkholeKind.Bogon, hit.Kind);
        }

        Assert.False(set.Contains(IPAddress.Parse("162.159.128.233"))); // discord.com (Cloudflare)
        Assert.False(set.Contains(IPAddress.Parse("142.250.184.100"))); // google
    }

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "FinalDPI.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("FinalDPI.sln not found above test output");
    }
}
