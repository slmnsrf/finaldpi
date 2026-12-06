using FinalDPI.Core.Engines;
using FinalDPI.Core.Tests.Engines.GuardFakes;
using FinalDPI.Service;

namespace FinalDPI.Core.Tests.Engines;

/// <summary>Fakes only: no real service is ever queried, stopped or deleted here.</summary>
public class OtherToolsDetectorTests
{
    private readonly AutoAdvanceClock _clock = new();
    private readonly ScriptedServiceControl _sc;
    private readonly OtherToolsDetector _detector;

    public OtherToolsDetectorTests()
    {
        _sc = new ScriptedServiceControl(_clock);
        _detector = new OtherToolsDetector(_sc, new WinDivertGuard(_sc, _clock), _clock);
    }

    [Fact]
    public void KnownNames_AreTheSplitWireAndOtherTools()
        => Assert.Equal(["GoodbyeDPI", "zapret", "zapret2", "winws1", "winws2", "dnscrypt-proxy"], OtherToolsDetector.KnownServiceNames);

    [Fact]
    public void Detect_QueriesOnly_ReturnsPresentTools()
    {
        _sc.Set("GoodbyeDPI", ServiceState.Running);
        _sc.Set("zapret", ServiceState.Stopped);
        _sc.Set("dnscrypt-proxy", ServiceState.Running);
        _sc.Set("Dnscache", ServiceState.Running); // not ours to care about

        var found = _detector.Detect();

        Assert.Equal(
            [new DetectedTool("GoodbyeDPI", ServiceState.Running), new DetectedTool("zapret", ServiceState.Stopped), new DetectedTool("dnscrypt-proxy", ServiceState.Running)],
            found);
        Assert.Empty(_sc.Calls); // nothing stopped, deleted or started
        Assert.True(found[0].IsRunning);
        Assert.False(found[1].IsRunning);
    }

    [Fact]
    public async Task StopAsync_ReturnsWhichWereRunning_ForLaterRestore()
    {
        _sc.Set("GoodbyeDPI", ServiceState.Running);
        _sc.Set("zapret", ServiceState.Stopped);
        _sc.Set("WinDivert", ServiceState.Running);
        _sc.OnStop = (name, stopAt) => name == "GoodbyeDPI"
            ? t => t - stopAt < TimeSpan.FromMilliseconds(500) ? ServiceState.StopPending : ServiceState.Stopped
            : t => ServiceState.Stopped;
        // driver goes away once GoodbyeDPI is down
        _sc.Script("WinDivert", t => _sc.Query("GoodbyeDPI") == ServiceState.Stopped ? ServiceState.Stopped : ServiceState.Running);

        var report = await _detector.StopAsync(["GoodbyeDPI", "zapret"], CancellationToken.None);

        Assert.Equal(["GoodbyeDPI"], report.WereRunning);
        Assert.Equal(["GoodbyeDPI"], report.Stopped);
        Assert.Empty(report.Deleted);
        Assert.Empty(report.Failures);
        Assert.Equal(GuardResult.Ready, report.Guard);
        Assert.Equal(["stop:GoodbyeDPI"], _sc.Calls); // a stopped service is not touched, nothing deleted
    }

    [Fact]
    public async Task StopAsync_StopsEnginesBeforeDnscrypt()
    {
        _sc.Set("dnscrypt-proxy", ServiceState.Running);
        _sc.Set("GoodbyeDPI", ServiceState.Running);
        _sc.Set("winws2", ServiceState.Running);

        await _detector.StopAsync(["dnscrypt-proxy", "winws2", "GoodbyeDPI"], CancellationToken.None);

        Assert.Equal(["stop:GoodbyeDPI", "stop:winws2", "stop:dnscrypt-proxy"], _sc.Calls);
    }

    [Fact]
    public async Task RemoveAsync_StopsThenDeletes_ThenGuard()
    {
        _sc.Set("GoodbyeDPI", ServiceState.Running);
        _sc.Set("zapret", ServiceState.Stopped);

        var report = await _detector.RemoveAsync(["GoodbyeDPI", "zapret"], CancellationToken.None);

        Assert.Equal(["stop:GoodbyeDPI", "delete:GoodbyeDPI", "delete:zapret"], _sc.Calls);
        Assert.Equal(["GoodbyeDPI"], report.WereRunning);
        Assert.Equal(["GoodbyeDPI", "zapret"], report.Deleted);
        Assert.Equal(GuardResult.Ready, report.Guard);
    }

    [Fact]
    public async Task RemoveAsync_RejectsNamesOutsideTheInventory_WithoutAnyCall()
    {
        _sc.Set("Dnscache", ServiceState.Running);

        await Assert.ThrowsAsync<ArgumentException>(() => _detector.RemoveAsync(["GoodbyeDPI", "Dnscache"], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => _detector.StopAsync(["WinDivert"], CancellationToken.None));
        Assert.Empty(_sc.Calls);
    }

    [Fact]
    public async Task RemoveAsync_AbsentNames_AreSkipped()
    {
        var report = await _detector.RemoveAsync(["winws1"], CancellationToken.None);

        Assert.Empty(_sc.Calls);
        Assert.Empty(report.WereRunning);
        Assert.Empty(report.Deleted);
    }

    [Fact]
    public async Task RemoveAsync_StopFailure_IsReported_AndNotDeleted()
    {
        _sc.Set("GoodbyeDPI", ServiceState.Running);
        _sc.FailStop.Add("GoodbyeDPI");

        var report = await _detector.RemoveAsync(["GoodbyeDPI"], CancellationToken.None);

        var failure = Assert.Single(report.Failures);
        Assert.Equal("GoodbyeDPI", failure.Name);
        Assert.Equal(ToolFailureReason.StopFailed, failure.Reason);
        Assert.DoesNotContain("delete:GoodbyeDPI", _sc.Calls);
        Assert.Equal(["GoodbyeDPI"], report.WereRunning);
    }

    [Fact]
    public async Task RemoveAsync_StuckInStopPending_TimesOut_AndNotDeleted()
    {
        _sc.Set("GoodbyeDPI", ServiceState.Running);
        _sc.OnStop = (_, _) => _ => ServiceState.StopPending;

        var report = await _detector.RemoveAsync(["GoodbyeDPI"], CancellationToken.None);

        Assert.Equal(ToolFailureReason.StopTimedOut, Assert.Single(report.Failures).Reason);
        Assert.DoesNotContain("delete:GoodbyeDPI", _sc.Calls);
        Assert.InRange(_clock.Elapsed, OtherToolsDetector.StopTimeout, OtherToolsDetector.StopTimeout + TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task StopAsync_ReportsGuardResult_WhenDriverStuck()
    {
        _sc.Set("GoodbyeDPI", ServiceState.Running);
        _sc.Set("WinDivert", ServiceState.StopPending);

        var report = await _detector.StopAsync(["GoodbyeDPI"], CancellationToken.None);

        Assert.Equal(GuardResult.StuckStopPending, report.Guard);
        Assert.DoesNotContain(_sc.Calls, c => c.EndsWith(":WinDivert", StringComparison.Ordinal)); // driver itself is never touched
    }
}
