using System.Net;
using FinalDPI.Core.Dns;

namespace FinalDPI.Core.Tests.Dns;

public sealed class DnsManagerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fdpi-dns-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static AdapterDnsSnapshot Wifi(params string[] v4) =>
        new("{wifi}", 7, "Wi-Fi", v4, v4.Length == 0, [], true);

    private static AdapterDnsSnapshot Eth(params string[] v4) =>
        new("{eth}", 3, "Ethernet", v4, v4.Length == 0, [], true);

    [Fact]
    public async Task Apply_SwitchesAdaptersToLoopback()
    {
        var api = new FakeAdapterApi(Wifi(), Eth("192.168.1.1"));
        var m = new DnsManager(api, new FakeResolver(), _dir);

        Assert.Equal(DnsApplyResult.Applied, await m.ApplyAsync(DnsChoice.Cloudflare, null, default));

        Assert.All(api.ReadActive(), a => Assert.Equal(DnsManager.LoopbackV4, a.V4));
        Assert.True(File.Exists(m.ConfigPath));
    }

    [Fact]
    public async Task Snapshot_PersistedBeforeChange()
    {
        var api = new FakeAdapterApi(Wifi());
        var m = new DnsManager(api, new FakeResolver(), _dir);
        api.BeforeSet = () => Assert.NotNull(m.Ownership);

        await m.ApplyAsync(DnsChoice.Google, null, default);

        Assert.Equal(1, api.SetCalls);
    }

    [Fact]
    public async Task ApplyFails_RestoresSnapshot()
    {
        var api = new FakeAdapterApi(Wifi(), Eth("192.168.1.1")) { FailOnSetNumber = 2 };
        var resolver = new FakeResolver();
        var m = new DnsManager(api, resolver, _dir);

        Assert.Equal(DnsApplyResult.ApplyFailedRestored, await m.ApplyAsync(DnsChoice.Cloudflare, null, default));

        var now = api.ReadActive().ToDictionary(a => a.InterfaceId);
        Assert.True(now["{wifi}"].V4Dhcp);
        Assert.Equal(["192.168.1.1"], now["{eth}"].V4);
        Assert.False(resolver.IsRunning);
        Assert.Null(m.Ownership);
    }

    [Fact]
    public async Task ResolverUnhealthy_AdaptersUntouched()
    {
        var api = new FakeAdapterApi(Wifi());
        var m = new DnsManager(api, new FakeResolver { HealthyWhenRunning = false }, _dir, readyTimeout: TimeSpan.FromMilliseconds(300));

        Assert.Equal(DnsApplyResult.ResolverFailed, await m.ApplyAsync(DnsChoice.Cloudflare, null, default));

        Assert.Equal(0, api.SetCalls);
    }

    [Fact]
    public async Task SlowListener_IsPolledUntilItAnswers()
    {
        var api = new FakeAdapterApi(Wifi());
        var m = new DnsManager(api, new FakeResolver { UnansweredAfterStart = 4 }, _dir, readyTimeout: TimeSpan.FromSeconds(5));

        Assert.Equal(DnsApplyResult.Applied, await m.ApplyAsync(DnsChoice.Cloudflare, null, default));
    }

    [Fact]
    public async Task ResolverExitsAtStart_FailsFastWithoutTouchingAdapters()
    {
        var api = new FakeAdapterApi(Wifi());
        var m = new DnsManager(api, new FakeResolver { ExitsAfterStart = true }, _dir, readyTimeout: TimeSpan.FromSeconds(30));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        Assert.Equal(DnsApplyResult.ResolverFailed, await m.ApplyAsync(DnsChoice.Cloudflare, null, default));

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Equal(0, api.SetCalls);
    }

    [Fact]
    public async Task PortBusy_WhenForeignResolverAnswers()
    {
        var api = new FakeAdapterApi(Wifi("127.0.0.1"));
        var m = new DnsManager(api, new FakeResolver { ForeignAnswers = true }, _dir);

        Assert.Equal(DnsApplyResult.PortBusy, await m.ApplyAsync(DnsChoice.Cloudflare, null, default));
        Assert.Equal(0, api.SetCalls);
    }

    [Fact]
    public async Task ConfigRejected_AdaptersUntouched()
    {
        var api = new FakeAdapterApi(Wifi());
        var m = new DnsManager(api, new FakeResolver { ConfigOk = false }, _dir);

        Assert.Equal(DnsApplyResult.ConfigRejected, await m.ApplyAsync(DnsChoice.AdGuard, null, default));
        Assert.Equal(0, api.SetCalls);
    }

    [Fact]
    public async Task InvalidCustom_Rejected()
    {
        var m = new DnsManager(new FakeAdapterApi(Wifi()), new FakeResolver(), _dir);
        Assert.Equal(DnsApplyResult.InvalidCustom, await m.ApplyAsync(DnsChoice.Custom, "http://x", default));
    }

    [Fact]
    public async Task Keep_RestoresOriginal()
    {
        var api = new FakeAdapterApi(Eth("192.168.1.1", "8.8.8.8"));
        var resolver = new FakeResolver();
        var m = new DnsManager(api, resolver, _dir);
        await m.ApplyAsync(DnsChoice.Cloudflare, null, default);

        Assert.Equal(DnsApplyResult.Kept, await m.ApplyAsync(DnsChoice.Keep, null, default));

        Assert.Equal(["192.168.1.1", "8.8.8.8"], api.ReadActive()[0].V4);
        Assert.False(resolver.IsRunning);
        Assert.Null(m.Ownership);
    }

    [Fact]
    public async Task Reapply_KeepsFirstOriginal()
    {
        var api = new FakeAdapterApi(Eth("192.168.1.1"));
        var m = new DnsManager(api, new FakeResolver(), _dir);
        await m.ApplyAsync(DnsChoice.Cloudflare, null, default);
        await m.ApplyAsync(DnsChoice.Google, null, default);

        await m.RestoreAsync(default);

        Assert.Equal(["192.168.1.1"], api.ReadActive()[0].V4);
    }

    [Fact]
    public async Task Restore_SkipsAdapterChangedByUser()
    {
        var api = new FakeAdapterApi(Eth("192.168.1.1"));
        var m = new DnsManager(api, new FakeResolver(), _dir);
        await m.ApplyAsync(DnsChoice.Cloudflare, null, default);
        api.Set("{eth}", ["9.9.9.9"]); // user changed it afterwards

        await m.RestoreAsync(default);

        Assert.Equal(["9.9.9.9"], api.ReadActive()[0].V4);
    }

    [Fact]
    public async Task Restore_LoopbackOriginal_DeadResolver_GoesDhcp()
    {
        // SplitWire left 127.0.0.1; its resolver was migrated away (no longer answers).
        var api = new FakeAdapterApi(Wifi("127.0.0.1"));
        var resolver = new FakeResolver();
        var m = new DnsManager(api, resolver, _dir);
        await m.ApplyAsync(DnsChoice.Cloudflare, null, default);

        await m.RestoreAsync(default);

        Assert.True(api.ReadActive()[0].V4Dhcp);
    }

    [Fact]
    public async Task Restore_LoopbackOriginal_ForeignResolverAlive_RestoresLoopback()
    {
        var api = new FakeAdapterApi(Wifi("127.0.0.1"));
        var resolver = new FakeResolver();
        var m = new DnsManager(api, resolver, _dir);
        await m.ApplyAsync(DnsChoice.Cloudflare, null, default);
        resolver.ForeignAnswers = true; // SplitWire's resolver restored

        await m.RestoreAsync(default);

        var a = api.ReadActive()[0];
        Assert.False(a.V4Dhcp);
        Assert.Equal(["127.0.0.1"], a.V4);
    }

    [Fact]
    public async Task ResolverExited_RestoresUser()
    {
        var api = new FakeAdapterApi(Eth("192.168.1.1"));
        var resolver = new FakeResolver();
        var m = new DnsManager(api, resolver, _dir);
        await m.ApplyAsync(DnsChoice.Cloudflare, null, default);
        resolver.Crash();

        await m.OnResolverExitedAsync(default);

        Assert.Equal(["192.168.1.1"], api.ReadActive()[0].V4);
    }

    [Fact]
    public async Task Automatic_MustBeResolvedByCaller()
    {
        var m = new DnsManager(new FakeAdapterApi(Wifi()), new FakeResolver(), _dir);
        await Assert.ThrowsAsync<ArgumentException>(() => m.ApplyAsync(DnsChoice.Automatic, null, default));
    }

    [Fact]
    public async Task Restore_DeadLoopbackOriginal_GoesToDhcp()
    {
        // The field case: Ethernet left on 127.0.0.1 by an uninstalled SplitWire DnsCrypt-Proxy; nothing listens there.
        var api = new FakeAdapterApi(Eth("127.0.0.1"));
        var resolver = new FakeResolver();
        var m = new DnsManager(api, resolver, _dir);
        Assert.True(await m.HasDeadLoopbackAsync(default));

        Assert.Equal(DnsApplyResult.Applied, await m.ApplyAsync(DnsChoice.Cloudflare, null, default));
        var journalled = Assert.Single(m.Ownership!.Originals);
        Assert.Equal(["127.0.0.1"], journalled.V4); // the dead original is journalled as it was
        Assert.False(await m.HasDeadLoopbackAsync(default)); // our resolver serves loopback now

        // The service restarts (new instance reads the journal) after the resolver died: restore never puts back the dead loopback.
        resolver.Crash();
        var again = new DnsManager(api, resolver, _dir);
        await again.RestoreAsync(default);

        var a = api.ReadActive()[0];
        Assert.True(a.V4Dhcp);
        Assert.Empty(a.V4);
        Assert.True(a.V6Dhcp);
        Assert.Null(again.Ownership);
    }

    [Fact]
    public async Task ResolverExited_DeadLoopbackOriginal_GoesToDhcp()
    {
        var api = new FakeAdapterApi(Eth("127.0.0.1"));
        var resolver = new FakeResolver();
        var m = new DnsManager(api, resolver, _dir);
        await m.ApplyAsync(DnsChoice.Cloudflare, null, default);
        resolver.Crash();

        await m.OnResolverExitedAsync(default);

        Assert.True(api.ReadActive()[0].V4Dhcp);
    }

    [Fact]
    public async Task HasDeadLoopback_OnlyForLoopbackNobodyAnswers()
    {
        Assert.False(await new DnsManager(new FakeAdapterApi(Eth("192.168.1.1")), new FakeResolver(), _dir).HasDeadLoopbackAsync(default));
        Assert.False(await new DnsManager(new FakeAdapterApi(Wifi()), new FakeResolver(), _dir).HasDeadLoopbackAsync(default));
        Assert.False(await new DnsManager(new FakeAdapterApi(Eth("127.0.0.1")), new FakeResolver { ForeignAnswers = true }, _dir).HasDeadLoopbackAsync(default));
        Assert.True(await new DnsManager(new FakeAdapterApi(Wifi(), Eth("127.0.0.1")), new FakeResolver(), _dir).HasDeadLoopbackAsync(default));
    }

    private sealed class FakeAdapterApi(params AdapterDnsSnapshot[] adapters) : IDnsAdapterApi
    {
        private readonly Dictionary<string, AdapterDnsSnapshot> _a = adapters.ToDictionary(a => a.InterfaceId);
        public int SetCalls { get; private set; }
        public int FailOnSetNumber { get; init; }
        public Action? BeforeSet { get; set; }

        public IReadOnlyList<AdapterDnsSnapshot> ReadActive() => _a.Values.OrderBy(a => a.InterfaceIndex).ToList();

        public void SetStatic(AdapterDnsSnapshot adapter, IReadOnlyList<string> v4, IReadOnlyList<string> v6)
        {
            BeforeSet?.Invoke();
            SetCalls++;
            if (SetCalls == FailOnSetNumber) throw new InvalidOperationException("netsh failed");
            _a[adapter.InterfaceId] = _a[adapter.InterfaceId] with { V4 = v4, V4Dhcp = false, V6 = v6, V6Dhcp = false };
        }

        public void Restore(AdapterDnsSnapshot original) => _a[original.InterfaceId] = original;

        public void FlushCache() { }

        public void Set(string id, string[] v4) => _a[id] = _a[id] with { V4 = v4, V4Dhcp = false };
    }

    private sealed class FakeResolver : IResolverHost
    {
        public bool ConfigOk { get; init; } = true;
        public bool HealthyWhenRunning { get; init; } = true;
        public bool ForeignAnswers { get; set; }
        public bool IsRunning { get; private set; }

        /// <summary>Queries answered "port unreachable" after start, before the listener binds (field bug).</summary>
        public int UnansweredAfterStart { get; init; }

        /// <summary>The process exits right after start (field bug: no std handles under LocalSystem).</summary>
        public bool ExitsAfterStart { get; init; }

        public int Queries { get; private set; }

        public Task<bool> CheckConfigAsync(string configPath, CancellationToken ct) =>
            Task.FromResult(ConfigOk && File.ReadAllText(configPath).Contains("[static]"));

        public Task StartAsync(string configPath, CancellationToken ct)
        {
            IsRunning = !ExitsAfterStart;
            Queries = 0;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct) { IsRunning = false; return Task.CompletedTask; }

        public void Crash() => IsRunning = false;

        public Task<bool> AnswersAsync(IPAddress server, string name, TimeSpan timeout, CancellationToken ct)
        {
            if (!IsRunning) return Task.FromResult(ForeignAnswers);
            Queries++;
            return Task.FromResult(HealthyWhenRunning && Queries > UnansweredAfterStart);
        }
    }
}
