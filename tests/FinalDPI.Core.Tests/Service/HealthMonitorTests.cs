using FinalDPI.Core.Probing;
using FinalDPI.Core.Presets;
using FinalDPI.Core.Tests.Testing;
using FinalDPI.Service;

namespace FinalDPI.Core.Tests.Service;

public sealed class HealthMonitorTests
{
    private static HealthMonitor Monitor(FakeNet net)
    {
        var probes = new NetProbeFactory(net);
        return new HealthMonitor(probes.Health, () => probes.Suite(TestMode.Quick, new HashSet<TargetGroup> { TargetGroup.Discord }, []));
    }

    [Fact]
    public async Task OnlyThePopularSiteFails_NetworkUp_NotCounted()
    {
        var net = new FakeNet { AlreadyWorking = true };
        net.PopularFailDirect.Add(StandardTargets.HealthPopularHost); // one site down, the rest fine

        var m = Monitor(net);

        Assert.Equal(HealthVerdict.Healthy, await m.CheckAsync(default));
        Assert.Equal(0, m.ConsecutiveFailures);
    }

    [Fact]
    public async Task Success_ResetsStreak()
    {
        var net = new FakeNet(); // Discord blocked, network up
        var m = Monitor(net);

        Assert.Equal(HealthVerdict.Failing, await m.CheckAsync(default));
        Assert.Equal(HealthVerdict.Failing, await m.CheckAsync(default));
        net.AlreadyWorking = true;
        Assert.Equal(HealthVerdict.Healthy, await m.CheckAsync(default));
        net.AlreadyWorking = false;
        Assert.Equal(HealthVerdict.Failing, await m.CheckAsync(default));
        Assert.Equal(1, m.ConsecutiveFailures);
    }

    [Fact]
    public async Task NetworkDown_ResetsStreak_NeverTriggers()
    {
        var net = new FakeNet();
        var m = Monitor(net);
        Assert.Equal(HealthVerdict.Failing, await m.CheckAsync(default));
        Assert.Equal(HealthVerdict.Failing, await m.CheckAsync(default));

        net.Offline = true;
        Assert.Equal(HealthVerdict.NetworkDown, await m.CheckAsync(default));
        net.Offline = false;

        Assert.Equal(HealthVerdict.Failing, await m.CheckAsync(default)); // streak restarted
        Assert.Equal(HealthVerdict.Failing, await m.CheckAsync(default));
        Assert.Equal(HealthVerdict.RunQuickTest, await m.CheckAsync(default));
        Assert.Equal(0, m.ConsecutiveFailures);
    }

    [Fact]
    public async Task SystemDnsBroken_IsNotNetworkDown_AndNeverCounts()
    {
        var net = new FakeNet();
        var probes = new NetProbeFactory(net);
        var m = new HealthMonitor(probes.Health, () => probes.Suite(TestMode.Quick, new HashSet<TargetGroup> { TargetGroup.Discord }, []), probes.IpReachabilityCheck());
        Assert.Equal(HealthVerdict.Failing, await m.CheckAsync(default));

        net.SystemDnsDead = () => true;
        Assert.Equal(HealthVerdict.SystemDnsBroken, await m.CheckAsync(default));
        Assert.Equal(0, m.ConsecutiveFailures);

        net.IpBlocked = true; // now the network itself is gone
        Assert.Equal(HealthVerdict.NetworkDown, await m.CheckAsync(default));
    }
}
