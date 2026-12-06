using FinalDPI.Core.Engines;
using FinalDPI.Core.Tests.Engines.GuardFakes;

namespace FinalDPI.Core.Tests.Engines;

public class WinDivertGuardTests
{
    private readonly AutoAdvanceClock _clock = new();
    private readonly ScriptedServiceControl _sc;

    public WinDivertGuardTests() => _sc = new ScriptedServiceControl(_clock);

    [Fact]
    public async Task Guard_AbsentIsReady()
    {
        var result = await new WinDivertGuard(_sc, _clock).EnsureStoppedAsync(CancellationToken.None);

        Assert.Equal(GuardResult.Ready, result);
        Assert.Equal(TimeSpan.Zero, _clock.Elapsed);
    }

    [Fact]
    public async Task Guard_StoppedIsReady()
    {
        _sc.Set("WinDivert", ServiceState.Stopped);
        Assert.Equal(GuardResult.Ready, await new WinDivertGuard(_sc, _clock).EnsureStoppedAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Guard_OwnDriverStillLoaded_IsReadyAtOnce()
    {
        // Field finding: WinDivert stays loaded after FinalDPI's own engine exits.
        _sc.Set("WinDivert", ServiceState.Running);

        var result = await new WinDivertGuard(_sc, _clock, isOwnDriver: () => true).EnsureStoppedAsync(CancellationToken.None);

        Assert.Equal(GuardResult.Ready, result);
        Assert.Equal(TimeSpan.Zero, _clock.Elapsed);
    }

    [Fact]
    public async Task Guard_ForeignDriverLoaded_StillRunning()
    {
        _sc.Set("WinDivert", ServiceState.Running);

        var result = await new WinDivertGuard(_sc, _clock, isOwnDriver: () => false).EnsureStoppedAsync(CancellationToken.None);

        Assert.Equal(GuardResult.StillRunning, result);
    }

    [Fact]
    public async Task Guard_ForeignIdleDriver_IsUnloadedWhenNoConsumerRuns()
    {
        // Field finding (friend's PC): GoodbyeDPI stopped, its WinDivert driver stays loaded.
        _sc.Set("WinDivert", ServiceState.Running);

        var result = await new WinDivertGuard(_sc, _clock, isOwnDriver: () => false, consumersRunning: () => false)
            .EnsureStoppedAsync(CancellationToken.None);

        Assert.Equal(GuardResult.Ready, result);
        Assert.Equal(["stop:WinDivert"], _sc.Calls);
    }

    [Fact]
    public async Task Guard_ForeignDriver_ConsumerStillRunning_IsNeverStopped()
    {
        _sc.Set("WinDivert", ServiceState.Running);

        var result = await new WinDivertGuard(_sc, _clock, isOwnDriver: () => false, consumersRunning: () => true)
            .EnsureStoppedAsync(CancellationToken.None);

        Assert.Equal(GuardResult.StillRunning, result);
        Assert.Empty(_sc.Calls);
    }

    [Fact]
    public async Task Guard_IdleDriverStopRefused_ReportsStillRunning()
    {
        _sc.Set("WinDivert", ServiceState.Running);
        _sc.FailStop.Add("WinDivert");

        var result = await new WinDivertGuard(_sc, _clock, consumersRunning: () => false).EnsureStoppedAsync(CancellationToken.None);

        Assert.Equal(GuardResult.StillRunning, result);
        Assert.Single(_sc.Calls); // asked once, not in a loop
    }

    [Fact]
    public async Task Guard_StopsWithinTimeout()
    {
        _sc.Script("WinDivert", t => t < TimeSpan.FromSeconds(2) ? ServiceState.StopPending : ServiceState.Stopped);

        var result = await new WinDivertGuard(_sc, _clock).EnsureStoppedAsync(CancellationToken.None);

        Assert.Equal(GuardResult.Ready, result);
        Assert.InRange(_clock.Elapsed, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2.25));
        Assert.InRange(_sc.Queries, 9, 10); // polled every 250 ms, not a blind sleep
    }

    [Fact]
    public async Task Guard_StuckStopPending_Reports()
    {
        _sc.Script("WinDivert", t => t < TimeSpan.FromSeconds(11) ? ServiceState.StopPending : ServiceState.Stopped);

        var result = await new WinDivertGuard(_sc, _clock).EnsureStoppedAsync(CancellationToken.None);

        Assert.Equal(GuardResult.StuckStopPending, result);
        Assert.InRange(_clock.Elapsed, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10.25));
    }

    [Fact]
    public async Task Guard_ForeignConsumerKeepsDriverRunning_ReportsStillRunning()
    {
        _sc.Set("WinDivert", ServiceState.Running);

        var result = await new WinDivertGuard(_sc, _clock).EnsureStoppedAsync(CancellationToken.None);

        Assert.Equal(GuardResult.StillRunning, result);
        Assert.InRange(_clock.Elapsed, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10.25));
    }

    [Fact]
    public async Task Guard_NeverStopsOrDeletesTheDriver()
    {
        _sc.Set("WinDivert", ServiceState.Running);

        await new WinDivertGuard(_sc, _clock).EnsureStoppedAsync(CancellationToken.None);

        Assert.Empty(_sc.Calls);
    }

    [Fact]
    public async Task Guard_Cancellation_Propagates()
    {
        _sc.Set("WinDivert", ServiceState.StopPending);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new WinDivertGuard(_sc, _clock).EnsureStoppedAsync(cts.Token));
    }

    [Fact]
    public async Task Guard_CustomDriverName()
    {
        _sc.Set("WinDivert", ServiceState.Running);
        _sc.Set("WinDivert1.4", ServiceState.Stopped);

        var result = await new WinDivertGuard(_sc, _clock, driverServiceName: "WinDivert1.4").EnsureStoppedAsync(CancellationToken.None);

        Assert.Equal(GuardResult.Ready, result);
    }

    [Fact]
    public void Guard_Defaults()
    {
        Assert.Equal("WinDivert", WinDivertGuard.DefaultDriverServiceName);
        Assert.Equal(TimeSpan.FromSeconds(10), WinDivertGuard.DefaultTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(250), WinDivertGuard.PollInterval);
    }
}
