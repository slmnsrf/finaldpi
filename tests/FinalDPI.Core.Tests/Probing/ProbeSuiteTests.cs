using FinalDPI.Core.Probing;

namespace FinalDPI.Core.Tests.Probing;

public class ProbeSuiteTests
{
    private static readonly IReadOnlySet<TargetGroup> AllGroups =
        new HashSet<TargetGroup> { TargetGroup.Discord, TargetGroup.Roblox, TargetGroup.User };

    [Fact]
    public async Task Suite_TakesMedianOfThree()
    {
        var google = FakeProbe.Sequence("www.google.com", 90, 10, 30);
        var suite = new ProbeSuite([new ProbeEntry(TargetGroup.Popular, ProbeKind.Reachability, google)], AllGroups);

        var report = await suite.RunAsync(3, CancellationToken.None);

        Assert.Equal(3, google.Calls);
        Assert.Equal(TimeSpan.FromMilliseconds(30), report.Median("www.google.com"));
        Assert.True(report.IsOk("www.google.com"));
    }

    [Fact]
    public async Task Suite_RepeatsOnlyPopularProbes()
    {
        var discord = FakeProbe.Ok("discord.com");
        var google = FakeProbe.Ok("www.google.com");
        var suite = new ProbeSuite(
        [
            new ProbeEntry(TargetGroup.Discord, ProbeKind.Reachability, discord),
            new ProbeEntry(TargetGroup.Popular, ProbeKind.Reachability, google),
        ], AllGroups);

        await suite.RunAsync(3, CancellationToken.None);

        Assert.Equal(1, discord.Calls);
        Assert.Equal(3, google.Calls);
    }

    [Fact]
    public async Task Suite_DisabledGroupNotProbed()
    {
        var discord = FakeProbe.Ok("discord.com");
        var roblox = FakeProbe.Ok("www.roblox.com");
        var robloxDns = FakeProbe.Ok("dns:www.roblox.com");
        var google = FakeProbe.Ok("www.google.com");
        var suite = new ProbeSuite(
        [
            new ProbeEntry(TargetGroup.Discord, ProbeKind.Reachability, discord),
            new ProbeEntry(TargetGroup.Roblox, ProbeKind.Reachability, roblox),
            new ProbeEntry(TargetGroup.Roblox, ProbeKind.Dns, robloxDns),
            new ProbeEntry(TargetGroup.Popular, ProbeKind.Reachability, google),
        ], new HashSet<TargetGroup> { TargetGroup.Discord });

        var report = await suite.RunAsync(1, CancellationToken.None);

        Assert.Equal(0, roblox.Calls);
        Assert.Equal(0, robloxDns.Calls);
        Assert.Equal(1, google.Calls); // popular sites are always probed (no-harm + gate)
        Assert.DoesNotContain(report.Summaries, s => s.Group == TargetGroup.Roblox);
        Assert.Equal(2, suite.Active.Count); // discord + google
    }

    [Fact]
    public async Task Suite_MajorityDecidesOk_AndFailureIsReported()
    {
        var flaky = new FakeProbe("www.reddit.com", n => n == 0
            ? new ProbeResult("www.reddit.com", true, TimeSpan.FromMilliseconds(40), null)
            : new ProbeResult("www.reddit.com", false, null, ProbeFailures.TlsReset));
        var suite = new ProbeSuite([new ProbeEntry(TargetGroup.Popular, ProbeKind.Reachability, flaky)], AllGroups);

        var report = await suite.RunAsync(3, CancellationToken.None);
        var summary = report.Summary("www.reddit.com");

        Assert.NotNull(summary);
        Assert.False(summary.Ok);
        Assert.Equal(1, summary.OkRuns);
        Assert.Equal(3, summary.Runs);
        Assert.Equal(ProbeFailures.TlsReset, summary.Failure);
    }

    [Fact]
    public async Task Suite_RunsInParallel_AtMostEight()
    {
        var current = 0;
        var peak = 0;
        var probes = Enumerable.Range(0, 20).Select(i => (IProbe)new DelegateProbe($"site{i}", async ct =>
        {
            var now = Interlocked.Increment(ref current);
            InterlockedMax(ref peak, now);
            await Task.Delay(20, ct);
            Interlocked.Decrement(ref current);
            return new ProbeResult($"site{i}", true, TimeSpan.FromMilliseconds(1), null);
        })).ToList();
        var suite = new ProbeSuite(probes.Select(p => new ProbeEntry(TargetGroup.Popular, ProbeKind.Reachability, p)), AllGroups);

        await suite.RunAsync(1, CancellationToken.None);

        Assert.True(peak <= ProbeSuite.MaxParallel, $"peak {peak}");
        Assert.True(peak > 1, $"peak {peak}");
    }

    [Fact]
    public async Task Suite_ProbeException_BecomesFailure_NotCrash()
    {
        var bad = new DelegateProbe("www.x.com", _ => throw new InvalidOperationException("boom"));
        var suite = new ProbeSuite([new ProbeEntry(TargetGroup.Popular, ProbeKind.Reachability, bad)], AllGroups);

        var report = await suite.RunAsync(1, CancellationToken.None);

        Assert.False(report.IsOk("www.x.com"));
        Assert.Equal(ProbeFailures.Error, report.Summary("www.x.com")!.Failure);
    }

    [Fact]
    public async Task Suite_Cancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var suite = new ProbeSuite([new ProbeEntry(TargetGroup.Popular, ProbeKind.Reachability, FakeProbe.Ok("a"))], AllGroups);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => suite.RunAsync(1, cts.Token));
    }

    [Fact]
    public void Suite_DuplicateTargets_Rejected()
        => Assert.Throws<ArgumentException>(() => new ProbeSuite(
        [
            new ProbeEntry(TargetGroup.Popular, ProbeKind.Reachability, FakeProbe.Ok("a")),
            new ProbeEntry(TargetGroup.Discord, ProbeKind.Reachability, FakeProbe.Ok("a")),
        ], AllGroups));

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    private sealed class DelegateProbe(string target, Func<CancellationToken, Task<ProbeResult>> run) : IProbe
    {
        public string Target { get; } = target;

        public Task<ProbeResult> RunAsync(CancellationToken ct) => run(ct);
    }
}
