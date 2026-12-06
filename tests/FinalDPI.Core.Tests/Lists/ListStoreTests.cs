using FinalDPI.Core.Lists;
using static FinalDPI.Core.Tests.Lists.ListCompilerTests;

namespace FinalDPI.Core.Tests.Lists;

public sealed class ListStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fdpi-store-" + Guid.NewGuid().ToString("N"));
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    private readonly ListStore _store;

    public ListStoreTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new ListStore(_dir, _clock);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static IEnumerable<string> Values(ListState s, GroupId g) => s.Group(g).Entries.Select(e => e.Value);

    [Fact]
    public void Load_NoFile_ReturnsDefaults()
    {
        var s = _store.Load();

        Assert.Equal([GroupId.Discord, GroupId.Roblox, GroupId.Adult, GroupId.Mine, GroupId.AutoAdded], s.Groups.Select(g => g.Id));
        Assert.True(s.Group(GroupId.Discord).Enabled);
        Assert.True(s.Group(GroupId.Roblox).Enabled);
        Assert.False(s.Group(GroupId.Adult).Enabled);
        Assert.True(s.Group(GroupId.Mine).Enabled);
        Assert.True(s.Group(GroupId.AutoAdded).Enabled);
        Assert.Empty(s.Whitelist);
        Assert.Equal(0, s.Revision);
    }

    [Fact]
    public void AddEntry_RecordsDateAndBumpsRevision()
    {
        var s = _store.AddEntry(ListState.Default, GroupId.AutoAdded, E("blocked.example"));

        Assert.Equal(["blocked.example"], Values(s, GroupId.AutoAdded));
        Assert.Equal(_clock.GetUtcNow(), s.Group(GroupId.AutoAdded).AddedAt!["blocked.example"]);
        Assert.Equal(1, s.Revision);
    }

    [Fact]
    public void AddEntry_Duplicate_ReturnsSameState()
    {
        var s1 = _store.AddEntry(ListState.Default, GroupId.Mine, E("a.example"));
        var s2 = _store.AddEntry(s1, GroupId.Mine, E("a.example"));

        Assert.Same(s1, s2);
    }

    [Fact]
    public void AddEntry_WhitelistedValue_IsIgnored()
    {
        var s = _store.AddWhitelist(ListState.Default, E("status.discord.com"));
        var after = _store.AddEntry(s, GroupId.AutoAdded, E("status.discord.com"));

        Assert.Same(s, after);
        Assert.Empty(after.Group(GroupId.AutoAdded).Entries);
    }

    [Fact]
    public void AddEntry_ParentWhitelisted_IsIgnoredAndCoverReported()
    {
        var s = _store.AddWhitelist(ListState.Default, E("bank.example"));

        Assert.Same(s, _store.AddEntry(s, GroupId.Mine, E("login.bank.example")));
        Assert.Equal("bank.example", s.FindWhitelistCover(E("login.bank.example"))?.Value);
        Assert.Null(s.FindWhitelistCover(E("other.example")));
    }

    [Fact]
    public void AddEntry_IpInsideWhitelistedNetwork_IsIgnored()
    {
        var s = _store.AddWhitelist(ListState.Default, E("10.0.0.0/8"));

        Assert.Same(s, _store.AddEntry(s, GroupId.Mine, E("10.1.2.3")));
    }

    [Fact]
    public void AddEntry_BuiltInGroup_Throws()
    {
        Assert.Throws<ArgumentException>(() => _store.AddEntry(ListState.Default, GroupId.Discord, E("x.example")));
    }

    [Fact]
    public void AddWhitelist_RemovesFromMineAndAutoAdded()
    {
        var s = _store.AddEntry(ListState.Default, GroupId.Mine, E("x.example"));
        s = _store.AddEntry(s, GroupId.AutoAdded, E("x.example"));
        s = _store.AddEntry(s, GroupId.Mine, E("keep.example"));

        s = _store.AddWhitelist(s, E("x.example"));

        Assert.Equal(["keep.example"], Values(s, GroupId.Mine));
        Assert.Empty(s.Group(GroupId.AutoAdded).Entries);
        Assert.False(s.Group(GroupId.AutoAdded).AddedAt?.ContainsKey("x.example") ?? false);
        Assert.Equal(["x.example"], s.Whitelist.Select(e => e.Value));
    }

    [Fact]
    public void AddWhitelist_RemovesCoveredChildren()
    {
        var s = _store.AddEntry(ListState.Default, GroupId.Mine, E("a.bank.example"));

        s = _store.AddWhitelist(s, E("bank.example"));

        Assert.Empty(s.Group(GroupId.Mine).Entries);
    }

    [Fact]
    public void MoveToWhitelist_IsOneChange()
    {
        var s = _store.AddEntry(ListState.Default, GroupId.AutoAdded, E("shop.example"));
        var before = s.Revision;

        s = _store.MoveToWhitelist(s, GroupId.AutoAdded, "shop.example");

        Assert.Empty(s.Group(GroupId.AutoAdded).Entries);
        Assert.Equal(["shop.example"], s.Whitelist.Select(e => e.Value));
        Assert.Equal(before + 1, s.Revision);
    }

    [Fact]
    public void MoveToWhitelist_UnknownEntry_Throws()
    {
        Assert.Throws<ArgumentException>(() => _store.MoveToWhitelist(ListState.Default, GroupId.AutoAdded, "missing.example"));
    }

    [Fact]
    public void RemoveEntry_And_RemoveWhitelist()
    {
        var s = _store.AddEntry(ListState.Default, GroupId.Mine, E("a.example"));
        s = _store.AddWhitelist(s, E("b.example"));

        s = _store.RemoveEntry(s, GroupId.Mine, "a.example");
        s = _store.RemoveWhitelist(s, "b.example");

        Assert.Empty(s.Group(GroupId.Mine).Entries);
        Assert.Empty(s.Whitelist);
        Assert.Equal(4, s.Revision);
        Assert.Same(s, _store.RemoveEntry(s, GroupId.Mine, "a.example"));
        Assert.Same(s, _store.RemoveWhitelist(s, "b.example"));
    }

    [Fact]
    public void RemoveEntry_AcceptsNonCanonicalInput()
    {
        var s = _store.AddEntry(ListState.Default, GroupId.Mine, E("a.example"));

        s = _store.RemoveEntry(s, GroupId.Mine, "https://A.example/");

        Assert.Empty(s.Group(GroupId.Mine).Entries);
    }

    [Fact]
    public void SetEnabled_ChangesOnlyWhenDifferent()
    {
        var s = _store.SetEnabled(ListState.Default, GroupId.Adult, true);

        Assert.True(s.Group(GroupId.Adult).Enabled);
        Assert.Equal(1, s.Revision);
        Assert.Same(s, _store.SetEnabled(s, GroupId.Adult, true));
    }

    [Fact]
    public void Store_RoundTrip()
    {
        var s = _store.SetEnabled(ListState.Default, GroupId.Adult, true);
        s = _store.AddEntry(s, GroupId.Mine, E("^exact.example"));
        s = _store.AddEntry(s, GroupId.Mine, E("2606:4700::/32"));
        _clock.Advance(TimeSpan.FromHours(1));
        s = _store.AddEntry(s, GroupId.AutoAdded, E("auto.example"));
        s = _store.AddWhitelist(s, E("status.discord.com"));

        _store.Save(s);
        var loaded = new ListStore(_dir).Load();

        Assert.Equal(s.Revision, loaded.Revision);
        Assert.Equal(s.Groups.Select(g => (g.Id, g.Enabled)), loaded.Groups.Select(g => (g.Id, g.Enabled)));
        Assert.Equal(s.Group(GroupId.Mine).Entries, loaded.Group(GroupId.Mine).Entries);
        Assert.Equal(s.Group(GroupId.AutoAdded).Entries, loaded.Group(GroupId.AutoAdded).Entries);
        Assert.Equal(s.Group(GroupId.AutoAdded).AddedAt!["auto.example"], loaded.Group(GroupId.AutoAdded).AddedAt!["auto.example"]);
        Assert.Equal(s.Whitelist, loaded.Whitelist);
        Assert.True(File.Exists(_store.StatePath));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void Save_OverwritesExistingFile()
    {
        _store.Save(_store.AddEntry(ListState.Default, GroupId.Mine, E("a.example")));
        _store.Save(_store.AddEntry(ListState.Default, GroupId.Mine, E("b.example")));

        Assert.Equal(["b.example"], Values(_store.Load(), GroupId.Mine));
    }

    [Fact]
    public void Load_CorruptFile_Throws()
    {
        File.WriteAllText(_store.StatePath, "{ not json");

        Assert.Throws<InvalidDataException>(() => _store.Load());
    }

    [Fact]
    public void Load_DropsInvalidAndBuiltInStoredEntries()
    {
        File.WriteAllText(_store.StatePath, """
            {
              "version": 1,
              "revision": 7,
              "groups": [
                { "id": "Discord", "enabled": false, "entries": [ { "value": "smuggled.example" } ] },
                { "id": "Mine", "enabled": true, "entries": [ { "value": "ok.example" }, { "value": "0.0.0.0/0" }, { "value": "com" } ] }
              ],
              "whitelist": [ { "value": "localhost" }, { "value": "1.2.3.4" } ]
            }
            """);

        var s = _store.Load();

        Assert.Equal(7, s.Revision);
        Assert.False(s.Group(GroupId.Discord).Enabled);
        Assert.Empty(s.Group(GroupId.Discord).Entries);
        Assert.Equal(["ok.example"], Values(s, GroupId.Mine));
        Assert.Equal(["1.2.3.4"], s.Whitelist.Select(e => e.Value));
        Assert.True(s.Group(GroupId.Roblox).Enabled); // missing group gets its default
        Assert.False(s.Group(GroupId.Adult).Enabled);
    }
}

internal sealed class FakeClock(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
