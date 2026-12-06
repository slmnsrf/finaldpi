using System.Diagnostics;
using FinalDPI.Core.Lists;

namespace FinalDPI.Core.Tests.Lists;

public class ListCompilerTests
{
    internal static Entry E(string s) => EntryParser.Parse(s).Entry ?? throw new ArgumentException(s);

    private static ListState State(
        IEnumerable<string>? mine = null,
        IEnumerable<string>? whitelist = null,
        bool adult = false,
        bool roblox = true) =>
        ListState.Default with
        {
            Groups =
            [
                new ListGroup(GroupId.Discord, true, []),
                new ListGroup(GroupId.Roblox, roblox, []),
                new ListGroup(GroupId.Adult, adult, []),
                new ListGroup(GroupId.Mine, true, (mine ?? []).Select(E).ToList()),
                new ListGroup(GroupId.AutoAdded, true, [E("auto.example")]),
            ],
            Whitelist = (whitelist ?? []).Select(E).ToList(),
        };

    private static Func<GroupId, IEnumerable<Entry>> BuiltIn(IReadOnlyList<Entry>? adult = null) => id => id switch
    {
        GroupId.Discord => [E("discord.com"), E("discord.gg"), E("162.159.128.0/19")],
        GroupId.Roblox => [E("roblox.com"), E("rbxcdn.com")],
        GroupId.Adult => adult ?? [E("adult.example")],
        _ => throw new InvalidOperationException($"not built in: {id}"),
    };

    [Fact]
    public void Compile_DisabledGroupsExcluded()
    {
        var c = ListCompiler.Compile(State(roblox: false, adult: false), BuiltIn());

        Assert.Contains("discord.com", c.Hosts);
        Assert.DoesNotContain("roblox.com", c.Hosts);
        Assert.DoesNotContain("adult.example", c.Hosts);
        Assert.Contains("auto.example", c.Hosts);
    }

    [Fact]
    public void Compile_AdultEnabled_Included()
    {
        var c = ListCompiler.Compile(State(adult: true), BuiltIn());

        Assert.Contains("adult.example", c.Hosts);
    }

    [Fact]
    public void Compile_DeduplicatesAcrossGroups()
    {
        var c = ListCompiler.Compile(State(mine: ["discord.com", "auto.example", "162.159.128.0/19"]), BuiltIn());

        Assert.Single(c.Hosts, h => h == "discord.com");
        Assert.Single(c.Hosts, h => h == "auto.example");
        Assert.Single(c.Ips, h => h == "162.159.128.0/19");
    }

    [Fact]
    public void Compile_SplitsHostsAndIps()
    {
        var c = ListCompiler.Compile(State(mine: ["^exact.example", "1.2.3.4", "2606:4700::/32"]), BuiltIn());

        Assert.Contains("^exact.example", c.Hosts);
        Assert.Contains("1.2.3.4", c.Ips);
        Assert.Contains("2606:4700::/32", c.Ips);
        Assert.DoesNotContain(c.Hosts, h => h.Contains(':', StringComparison.Ordinal) || h == "1.2.3.4");
        Assert.DoesNotContain(c.Ips, i => i.Contains("example", StringComparison.Ordinal));
    }

    [Fact]
    public void Compile_WhitelistGoesToExcludeFiles()
    {
        var c = ListCompiler.Compile(State(whitelist: ["status.discord.com", "1.2.3.4", "^only.example"]), BuiltIn());

        Assert.Equal(["^only.example", "status.discord.com"], c.HostsExclude);
        Assert.Equal(["1.2.3.4"], c.IpsExclude);
        Assert.Empty(c.IpsSoftExclude);
    }

    [Fact]
    public void Compile_ExactDroppedWhenSameDomainPresent()
    {
        var c = ListCompiler.Compile(State(mine: ["^discord.com", "^other.example"]), BuiltIn());

        Assert.DoesNotContain("^discord.com", c.Hosts);
        Assert.Contains("^other.example", c.Hosts);
    }

    [Fact]
    public void Compile_OutputIsSortedOrdinal()
    {
        var c = ListCompiler.Compile(State(mine: ["zz.example", "aa.example", "9.9.9.9", "1.1.1.1"]), BuiltIn());

        Assert.Equal(c.Hosts.Order(StringComparer.Ordinal), c.Hosts);
        Assert.Equal(c.Ips.Order(StringComparer.Ordinal), c.Ips);
    }

    [Fact]
    public void Compile_LargeAdultGroup_Under2s()
    {
        var adult = Enumerable.Range(0, 450_000).Select(i => new Entry(EntryKind.Domain, $"site{i}.example")).ToList();
        var store = new ListStore(Path.Combine(Path.GetTempPath(), "fdpi-unused-" + Guid.NewGuid().ToString("N")));
        var state = State(adult: true);
        ListCompiler.Compile(state, BuiltIn(adult)); // warm-up (JIT), as the service has compiled before

        var sw = Stopwatch.StartNew();
        var edited = store.AddEntry(state, GroupId.Mine, E("edit.example"));
        var c = ListCompiler.Compile(edited, BuiltIn(adult));
        sw.Stop();

        Assert.Equal(450_000 + 6, c.Hosts.Count);
        Assert.Contains("edit.example", c.Hosts);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"edit+compile took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void WithSoftExcludes_NormalisesDedupesAndSorts()
    {
        var c = ListCompiler.Compile(State(), BuiltIn())
            .WithSoftExcludes(["104.16.0.1", "2606:4700:0::1", "104.16.0.1", "::ffff:10.0.0.1"]);

        Assert.Equal(["10.0.0.1", "104.16.0.1", "2606:4700::1"], c.IpsSoftExclude);
    }

    [Fact]
    public void WithSoftExcludes_RejectsNonIp()
    {
        var c = ListCompiler.Compile(State(), BuiltIn());

        Assert.Throws<ArgumentException>(() => c.WithSoftExcludes(["status.discord.com"]));
    }

    [Fact]
    public void WhitelistHostsToResolve_ReturnsHostNamesOnly()
    {
        var s = State(whitelist: ["status.discord.com", "^only.example", "1.2.3.4"]);

        Assert.Equal(["only.example", "status.discord.com"], ListCompiler.WhitelistHostsToResolve(s));
    }
}
