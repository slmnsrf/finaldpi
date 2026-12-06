using FinalDPI.Core.Dns;
using FinalDPI.Core.Engines;
using FinalDPI.Core.State;
using FinalDPI.Core.Tests.Presets;
using FinalDPI.Service;

namespace FinalDPI.Core.Tests.Service;

public sealed class CleanupTests : IDisposable
{
    private readonly PresetTempDir _dir = new();
    private readonly SupServices _sc = new();
    private readonly ManualClock _clock = new();
    private readonly FakeAdapters _adapters = new(FakeAdapters.Wifi("192.168.1.1"));
    private readonly FakeResolver _resolver = new();
    private readonly FakeKiller _killer = new();

    public void Dispose() => _dir.Dispose();

    private (Cleanup Cleanup, DnsManager Dns, SettingsStore Store) Create()
    {
        var dns = new DnsManager(_adapters, _resolver, _dir.Path);
        var guard = new WinDivertGuard(_sc, _clock);
        var tools = new OtherToolsCoordinator(new OtherToolsDetector(_sc, guard, _clock), _sc, guard, dns, _adapters, _dir.Path, _clock);
        var store = new SettingsStore(_dir.Path);
        return (new Cleanup(_sc, tools, dns, store, _killer, [Path.Combine(_dir.Path, "engine")], _clock), dns, store);
    }

    [Fact]
    public async Task Cleanup_RestoresDnsAndOtherTools()
    {
        var (cleanup, dns, store) = Create();
        Assert.Equal(DnsApplyResult.Applied, await dns.ApplyAsync(DnsChoice.Cloudflare, null, default));
        Assert.Equal(["127.0.0.1"], _adapters.Get("{wifi}").V4);
        await _resolver.StopAsync(default); // the service (and its resolver) already stopped
        store.Save(PersistedState.Default with { StoppedTools = ["GoodbyeDPI"], DnsEffective = DnsChoice.Cloudflare });
        _sc.Set("GoodbyeDPI", ServiceState.Stopped);
        _sc.Set("WinDivert", ServiceState.Stopped);
        _sc.Set("FinalDPI", ServiceState.Running);

        var report = await cleanup.RunAsync(default);

        Assert.Empty(report.Errors);
        Assert.True(report.ServiceStopped);
        Assert.Contains("stop:FinalDPI", _sc.CallList());
        Assert.Equal(1, _killer.Calls);
        Assert.Equal(["192.168.1.1"], _adapters.Get("{wifi}").V4);
        Assert.Null(dns.Ownership);
        Assert.Equal(["GoodbyeDPI"], report.ToolsRestored.Succeeded);
        Assert.Contains("start:GoodbyeDPI", _sc.CallList());
        Assert.False(report.DriverRemoved); // GoodbyeDPI is registered and uses it
        Assert.DoesNotContain("delete:WinDivert", _sc.CallList());
        Assert.Empty(store.LoadState().Tools);
        Assert.Equal(DnsChoice.Keep, store.LoadState().DnsEffective);
    }

    [Fact]
    public async Task Cleanup_NoOtherTools_RemovesStoppedDriver()
    {
        var (cleanup, _, _) = Create();
        _sc.Set("WinDivert", ServiceState.Stopped);

        var report = await cleanup.RunAsync(default);

        Assert.True(report.DriverRemoved);
        Assert.Contains("delete:WinDivert", _sc.CallList());
    }

    [Fact]
    public async Task Cleanup_DriverInUseByForeignConsumer_Kept()
    {
        var (cleanup, _, _) = Create();
        _sc.Set("WinDivert", ServiceState.Running);

        var report = await cleanup.RunAsync(default);

        Assert.False(report.DriverRemoved);
        Assert.DoesNotContain("delete:WinDivert", _sc.CallList());
    }

    [Fact]
    public async Task Cleanup_StepFailure_ContinuesAndReports()
    {
        var (cleanup, _, store) = Create();
        _killer.Throw = true;
        store.Save(PersistedState.Default with { StoppedTools = ["GoodbyeDPI"] });
        _sc.Set("GoodbyeDPI", ServiceState.Stopped);

        var report = await cleanup.RunAsync(default);

        Assert.Single(report.Errors);
        Assert.Contains("start:GoodbyeDPI", _sc.CallList());
    }

    private sealed class FakeKiller : IStrayProcessKiller
    {
        public int Calls { get; private set; }

        public bool Throw { get; set; }

        public int KillUnder(IReadOnlyList<string> dirs)
        {
            Calls++;
            if (Throw)
                throw new InvalidOperationException("access denied");
            return 0;
        }
    }
}
