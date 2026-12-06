using FinalDPI.Core.Isp;
using FinalDPI.Core.Presets;

namespace FinalDPI.Core.Tests.Presets;

public class PresetCatalogTests
{
    private static void WriteCatalog(PresetTempDir dir, string gdCandidates, string z2Candidates = "")
    {
        dir.Write("goodbyedpi.json", $$"""{ "engine": "GoodbyeDpi", "candidates": [ {{gdCandidates}} ] }""");
        dir.Write("zapret2.json", $$"""{ "engine": "Zapret2", "candidates": [ {{z2Candidates}} ] }""");
    }

    [Fact]
    public void Load_DropsQuicBlockers()
    {
        using var dir = new PresetTempDir();
        WriteCatalog(dir, """
            { "id": "gd-a", "args": ["-5"], "verified": true },
            { "id": "gd-flagged", "args": ["-7"], "blocksQuicGlobally": true },
            { "id": "gd-nine", "args": ["-9"] },
            { "id": "gd-q", "args": ["-5", "-q"] },
            { "id": "gd-cluster", "args": ["-pq"] }
            """);

        var catalog = PresetCatalog.Load(dir.Path);

        Assert.Equal(["gd-a"], catalog.All.Select(c => c.Id));
        Assert.Null(catalog.Find("gd-nine"));
        Assert.NotNull(catalog.Find("gd-a"));
    }

    [Fact]
    public void Load_ShortOptionValueIsNotMistakenForQuic()
    {
        using var dir = new PresetTempDir();
        // "-e 9" sets HTTPS fragmentation to 9, "-f9" is -f with value 9: neither is mode -9.
        WriteCatalog(dir, """{ "id": "gd-frag", "args": ["-e", "9", "-f9"] }""");

        Assert.NotNull(PresetCatalog.Load(dir.Path).Find("gd-frag"));
    }

    [Theory]
    [InlineData("\"--blacklist\", \"x\"")]
    [InlineData("\"--blacklist=x\"")]
    [InlineData("\"--fdpi-manifest\"")]
    [InlineData("\"--allow-no-sni\"")]
    [InlineData("\"--dns-addr\", \"1.1.1.1\"")]
    [InlineData("\"--dnsv6-port\", \"53\"")]
    [InlineData("\"--debug-exit\"")]
    [InlineData("\"--set-ttl\", \"C:\\\\x\"")]
    [InlineData("\"-5 --set-ttl 5\"")]
    public void Load_RejectsForbiddenFlag_GoodbyeDpi(string args)
    {
        using var dir = new PresetTempDir();
        WriteCatalog(dir, $$"""{ "id": "gd-bad", "args": [{{args}}] }""");

        Assert.Throws<InvalidDataException>(() => PresetCatalog.Load(dir.Path));
    }

    [Theory]
    [InlineData("--lua-init=@x.lua")]
    [InlineData("--hostlist=hosts.txt")]
    [InlineData("--hostlist-auto=a.txt")]
    [InlineData("--ipset=ips.txt")]
    [InlineData("--wf-raw=tcp")]
    [InlineData("--wf-tcp-out=443")]
    [InlineData("--debug=1")]
    [InlineData("--new")]
    [InlineData("--filter-tcp=443")]
    [InlineData("--blob=x:@file.bin")]
    [InlineData("--lua-desync=luaexec:code=os.exit()")]
    [InlineData("--lua-desync=fake:blob=@C:/x")]
    public void Load_RejectsForbiddenFlag_Zapret2(string arg)
    {
        using var dir = new PresetTempDir();
        WriteCatalog(dir, "", $$"""{ "id": "z2-bad", "args": ["--payload=tls_client_hello", "{{arg}}"] }""");

        Assert.Throws<InvalidDataException>(() => PresetCatalog.Load(dir.Path));
    }

    [Fact]
    public void Load_RejectsDuplicateIds()
    {
        using var dir = new PresetTempDir();
        WriteCatalog(dir, """{ "id": "gd-a", "args": ["-5"] }, { "id": "gd-a", "args": ["-6"] }""");

        Assert.Throws<InvalidDataException>(() => PresetCatalog.Load(dir.Path));
    }

    [Fact]
    public void Load_RejectsVoiceProfileOnGoodbyeDpi()
    {
        using var dir = new PresetTempDir();
        WriteCatalog(dir, """{ "id": "gd-a", "args": ["-5"], "hasVoiceProfile": true }""");

        Assert.Throws<InvalidDataException>(() => PresetCatalog.Load(dir.Path));
    }

    [Fact]
    public void Load_ReadsAllFields()
    {
        using var dir = new PresetTempDir();
        WriteCatalog(dir,
            """{ "id": "gd-a", "args": ["-5", "--set-ttl", "5"], "isps": ["TurkTelekom"], "complexity": 2, "verified": true }""",
            """
            { "id": "z2-a", "args": ["--payload=tls_client_hello", "--lua-desync=multidisorder:pos=2:seqovl=1"],
              "isps": ["Superonline", "Kablonet"], "hasVoiceProfile": true,
              "voiceArgs": ["--payload=discord_ip_discovery", "--lua-desync=fake:blob=0x00000000:repeats=2"] }
            """);

        var catalog = PresetCatalog.Load(dir.Path);

        var gd = catalog.Find("gd-a")!;
        Assert.Equal(EngineKind.GoodbyeDpi, gd.Engine);
        Assert.Equal(["-5", "--set-ttl", "5"], gd.Args);
        Assert.Equal([IspId.TurkTelekom], gd.Isps);
        Assert.Equal(2, gd.Complexity);
        Assert.True(gd.Verified);
        Assert.False(gd.HasVoiceProfile);

        var z2 = catalog.Find("z2-a")!;
        Assert.Equal(EngineKind.Zapret2, z2.Engine);
        Assert.Equal([IspId.Superonline, IspId.Kablonet], z2.Isps);
        Assert.False(z2.Verified);
        Assert.True(z2.HasVoiceProfile);
        Assert.Equal(["--payload=discord_ip_discovery", "--lua-desync=fake:blob=0x00000000:repeats=2"], z2.VoiceArgs);
    }

    [Fact]
    public void RepoCatalog_IsValidAndMatchesDecisions()
    {
        var catalog = PresetCatalog.Load(PresetTestSupport.RepoPresetsDir());

        Assert.Equal(catalog.All.Count, catalog.All.Select(c => c.Id).Distinct().Count());
        Assert.DoesNotContain(catalog.All, c => c.BlocksQuicGlobally);

        var gd = catalog.All.Where(c => c.Engine == EngineKind.GoodbyeDpi).ToList();
        Assert.Equal(18, gd.Count);
        Assert.All(gd, c => Assert.True(c.Verified));
        Assert.All(gd, c => Assert.DoesNotContain(c.Args, a => a == "-9" || a == "-q" || a.StartsWith("--dns", StringComparison.Ordinal)));
        Assert.Equal(gd.Count, gd.Select(c => string.Join(' ', c.Args)).Distinct().Count());

        var standard = catalog.Find("gd-standard")!;
        Assert.Equal(["-5", "--set-ttl", "5"], standard.Args);
        Assert.Contains(IspId.TurkTelekom, standard.Isps);

        var z2 = catalog.All.Where(c => c.Engine == EngineKind.Zapret2).ToList();
        Assert.All(z2, c => Assert.False(c.Verified));
        // Every named ISP has a Zapret2 technique and a voice variant of it.
        foreach (var isp in Enum.GetValues<IspId>().Where(i => i != IspId.Unknown))
        {
            Assert.Contains(z2, c => c.Isps.Contains(isp) && !c.HasVoiceProfile);
            Assert.Contains(z2, c => c.Isps.Contains(isp) && c.HasVoiceProfile);
        }
    }
}
