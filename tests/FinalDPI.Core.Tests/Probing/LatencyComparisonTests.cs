using FinalDPI.Core.Probing;

namespace FinalDPI.Core.Tests.Probing;

public class LatencyComparisonTests
{
    private static SuiteReport Report(params (string Target, double? Ms)[] rows)
        => new(rows.Select(r => new SuiteResult(TargetGroup.Popular, ProbeKind.Reachability,
            new ProbeResult(r.Target, r.Ms is not null, r.Ms is { } ms ? TimeSpan.FromMilliseconds(ms) : null,
                r.Ms is null ? ProbeFailures.Timeout : null))).ToList());

    [Fact]
    public async Task RunAsync_InterleavesBaselineAndCandidate_FiveEach()
    {
        var order = new List<char>();
        var report = await LatencyComparison.RunAsync(
            _ => { order.Add('B'); return Task.FromResult(Report(("www.google.com", 20))); },
            _ => { order.Add('C'); return Task.FromResult(Report(("www.google.com", 30))); },
            ["www.google.com"], LatencyComparison.DefaultRuns, CancellationToken.None);

        Assert.Equal("BCBCBCBCBC", new string(order.ToArray()));
        var site = Assert.Single(report.Sites);
        Assert.Equal(TimeSpan.FromMilliseconds(20), site.BaselineMedian);
        Assert.Equal(TimeSpan.FromMilliseconds(30), site.CandidateMedian);
        Assert.Equal(LatencyVerdict.Pass, site.Verdict);
        Assert.Equal(LatencyVerdict.Pass, report.Overall);
    }

    [Fact]
    public void Compare_UsesMediansSoOneSpikeDoesNotFail()
    {
        var baseline = new[] { 20.0, 21, 19, 20, 22 }.Select(ms => Report(("a", ms))).ToList();
        var candidate = new[] { 30.0, 400, 31, 29, 33 }.Select(ms => Report(("a", ms))).ToList();

        var report = LatencyComparison.Compare(baseline, candidate, ["a"]);

        Assert.Equal(TimeSpan.FromMilliseconds(31), report.Sites[0].CandidateMedian);
        Assert.Equal(LatencyVerdict.Pass, report.Overall);
    }

    [Fact]
    public void Compare_SlowCandidate_Fails()
    {
        var baseline = Enumerable.Repeat(Report(("a", 20)), 5).ToList();
        var candidate = Enumerable.Repeat(Report(("a", 60)), 5).ToList();

        Assert.Equal(LatencyVerdict.Fail, LatencyComparison.Compare(baseline, candidate, ["a"]).Overall);
    }

    [Fact]
    public void Compare_BaselineMissing_IsUnverified()
    {
        var baseline = Enumerable.Repeat(Report(("a", null)), 5).ToList();
        var candidate = Enumerable.Repeat(Report(("a", 20)), 5).ToList();

        var report = LatencyComparison.Compare(baseline, candidate, ["a"]);

        Assert.Null(report.Sites[0].BaselineMedian);
        Assert.Equal(LatencyVerdict.Unverified, report.Sites[0].Verdict);
        Assert.Equal(LatencyVerdict.Unverified, report.Overall);
    }

    [Fact]
    public void Compare_CandidateFailsMostRuns_Fails()
    {
        var baseline = Enumerable.Repeat(Report(("a", 20)), 5).ToList();
        var candidate = new double?[] { 20, null, null, null, 20 }.Select(ms => Report(("a", ms))).ToList();

        Assert.Equal(LatencyVerdict.Fail, LatencyComparison.Compare(baseline, candidate, ["a"]).Overall);
    }

    [Fact]
    public void Compare_FailBeatsUnverified_InOverall()
    {
        var baseline = Enumerable.Repeat(Report(("a", 20), ("b", null)), 5).ToList();
        var candidate = Enumerable.Repeat(Report(("a", 90), ("b", 20)), 5).ToList();

        Assert.Equal(LatencyVerdict.Fail, LatencyComparison.Compare(baseline, candidate, ["a", "b"]).Overall);
    }

    [Fact]
    public void Compare_NoTargets_IsUnverified()
        => Assert.Equal(LatencyVerdict.Unverified, LatencyComparison.Compare([], [], []).Overall);
}
