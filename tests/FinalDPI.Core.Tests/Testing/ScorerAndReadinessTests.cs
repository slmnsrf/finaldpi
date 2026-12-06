using FinalDPI.Core.Engines;
using FinalDPI.Core.Presets;
using FinalDPI.Core.Probing;
using FinalDPI.Core.Testing;
using FinalDPI.Core.Tests.Engines.GuardFakes;
using FinalDPI.Core.Tests.Presets;

namespace FinalDPI.Core.Tests.Testing;

public class ScorerAndReadinessTests
{
    private static SuiteResult R(TargetGroup g, ProbeKind k, string target, bool ok, string? failure = null)
        => new(g, k, new ProbeResult(target, ok, ok ? TimeSpan.FromMilliseconds(20) : null, ok ? null : failure ?? ProbeFailures.TlsReset));

    [Fact]
    public void DnsBlocking_TargetLookupDroppedAndSiteUnreachable_Counts()
    {
        // Field report (friend's PC, Türk Telekom): discord.com lookup times out, everything else resolves.
        var dropped = new SuiteReport([
            R(TargetGroup.Discord, ProbeKind.Reachability, "discord.com", false, ProbeFailures.Timeout),
            R(TargetGroup.Discord, ProbeKind.Dns, "dns:discord.com", false, ProbeFailures.DnsTimeout),
            R(TargetGroup.Discord, ProbeKind.Reachability, "cdn.discordapp.com", true),
            R(TargetGroup.Discord, ProbeKind.Dns, "dns:cdn.discordapp.com", true),
            R(TargetGroup.Popular, ProbeKind.Reachability, "www.google.com", true),
        ]);
        var nx = new SuiteReport([
            R(TargetGroup.Roblox, ProbeKind.Reachability, "www.roblox.com", false, ProbeFailures.DnsFailed),
            R(TargetGroup.Roblox, ProbeKind.Dns, "dns:www.roblox.com", false, ProbeFailures.DnsNxDomain),
        ]);
        var slowButReachable = new SuiteReport([
            R(TargetGroup.Discord, ProbeKind.Reachability, "discord.com", true),
            R(TargetGroup.Discord, ProbeKind.Dns, "dns:discord.com", false, ProbeFailures.DnsTimeout),
        ]);
        var popularOnly = new SuiteReport([
            R(TargetGroup.Popular, ProbeKind.Reachability, "x.com", false, ProbeFailures.Timeout),
            R(TargetGroup.Popular, ProbeKind.Dns, "dns:x.com", false, ProbeFailures.DnsTimeout),
        ]);

        Assert.True(Scorer.HasDnsBlocking(dropped));
        Assert.True(Scorer.HasDnsBlocking(nx));
        Assert.False(Scorer.HasDnsBlocking(slowButReachable));
        Assert.False(Scorer.HasDnsBlocking(popularOnly));
    }

    [Fact]
    public void TargetsPass_DnsTimeoutAlone_DoesNotFail_ButRedirectDoes()
    {
        var timeout = new SuiteReport([
            R(TargetGroup.Discord, ProbeKind.Reachability, "discord.com", true),
            R(TargetGroup.Discord, ProbeKind.Dns, "dns:discord.com", false, ProbeFailures.DnsTimeout),
        ]);
        var redirected = new SuiteReport([
            R(TargetGroup.Discord, ProbeKind.Reachability, "discord.com", true),
            R(TargetGroup.Discord, ProbeKind.Dns, "dns:discord.com", false, ProbeFailures.Poisoned),
        ]);

        Assert.True(Scorer.TargetsPass(timeout));
        Assert.False(Scorer.HasRedirectedDns(timeout));
        Assert.False(Scorer.TargetsPass(redirected));
        Assert.True(Scorer.HasRedirectedDns(redirected));
    }

    [Fact]
    public void TargetsPass_UserAndPopularFailures_AreNotRequired()
    {
        var report = new SuiteReport([
            R(TargetGroup.Discord, ProbeKind.Reachability, "discord.com", true),
            R(TargetGroup.User, ProbeKind.Reachability, "dead.example", false),
            R(TargetGroup.Popular, ProbeKind.Reachability, "x.com", false),
        ]);

        Assert.True(Scorer.TargetsPass(report));
        Assert.Empty(Scorer.FailingGroups(report));
    }

    [Fact]
    public void Rank_MoreTargetsThenLatencyThenComplexity()
    {
        static LatencyReport L(double ms) => new([new SiteLatency("a", TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(ms), TimeSpan.FromMilliseconds(15), LatencyVerdict.Pass)]);
        var full = new SuiteReport([
            R(TargetGroup.Discord, ProbeKind.Reachability, "discord.com", true),
            R(TargetGroup.User, ProbeKind.Reachability, "mine.example", true),
        ]);
        var less = new SuiteReport([
            R(TargetGroup.Discord, ProbeKind.Reachability, "discord.com", true),
            R(TargetGroup.User, ProbeKind.Reachability, "mine.example", false),
        ]);
        var a = new CandidateEvaluation(PresetTestSupport.Gd("gd-a", complexity: 1), CandidateFailure.None, less, L(21));
        var b = new CandidateEvaluation(PresetTestSupport.Gd("gd-b", complexity: 3), CandidateFailure.None, full, L(30));
        var c = new CandidateEvaluation(PresetTestSupport.Gd("gd-c", complexity: 2), CandidateFailure.None, full, L(30));
        var d = new CandidateEvaluation(PresetTestSupport.Gd("gd-d", complexity: 9), CandidateFailure.None, full, L(25));

        Assert.Equal(["gd-d", "gd-c", "gd-b", "gd-a"], Scorer.Rank([a, b, c, d]).Select(e => e.Candidate.Id));
    }

    [Fact]
    public async Task AckReadiness_ListsLoaded_IsReady_SilenceIsNoAck()
    {
        var net = new FakeNet();
        var clock = new AutoAdvanceClock();
        var engine = new FakeEngine(EngineKind.GoodbyeDpi, net);
        engine.Behaviour["gd-x"] = StartBehaviour.NoAck;

        using (var wait = EngineReadiness.For(EngineKind.GoodbyeDpi).Begin(engine, clock))
        {
            await engine.StartAsync(PresetTestSupport.Gd("gd-a"), CancellationToken.None);
            Assert.Equal(ReadinessResult.Ready, await wait.WaitAsync(CancellationToken.None));
        }

        await engine.StopAsync(CancellationToken.None);
        using (var wait = EngineReadiness.For(EngineKind.GoodbyeDpi).Begin(engine, clock))
        {
            await engine.StartAsync(PresetTestSupport.Gd("gd-x"), CancellationToken.None);
            Assert.Equal(ReadinessResult.NoAck, await wait.WaitAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task StableRunReadiness_RunningAfterWindow_IsReady_EarlyExitIsExited()
    {
        var net = new FakeNet();
        var clock = new AutoAdvanceClock();
        var engine = new FakeEngine(EngineKind.Zapret2, net);
        engine.Behaviour["z2-x"] = StartBehaviour.ExitAtOnce;

        using (var wait = EngineReadiness.For(EngineKind.Zapret2).Begin(engine, clock))
        {
            await engine.StartAsync(PresetTestSupport.Z2("z2-a"), CancellationToken.None);
            Assert.Equal(ReadinessResult.Ready, await wait.WaitAsync(CancellationToken.None));
            Assert.True(clock.Elapsed >= EngineReadiness.Zapret2StableWindow);
        }

        await engine.StopAsync(CancellationToken.None);
        using (var wait = EngineReadiness.For(EngineKind.Zapret2).Begin(engine, clock))
        {
            await engine.StartAsync(PresetTestSupport.Z2("z2-x"), CancellationToken.None);
            Assert.Equal(ReadinessResult.Exited, await wait.WaitAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task Readiness_Cancelled_Throws()
    {
        var engine = new FakeEngine(EngineKind.Zapret2, new FakeNet());
        using var wait = new StableRunReadiness(TimeSpan.FromHours(1)).Begin(engine, TimeProvider.System);
        await engine.StartAsync(PresetTestSupport.Z2("z2-a"), CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(cts.Token));
    }
}
