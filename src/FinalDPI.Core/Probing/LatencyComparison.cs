namespace FinalDPI.Core.Probing;

/// <summary>Latency verdict for one popular site.</summary>
public sealed record SiteLatency(string Target, TimeSpan? BaselineMedian, TimeSpan? CandidateMedian, TimeSpan? Allowance, LatencyVerdict Verdict);

public sealed record LatencyReport(IReadOnlyList<SiteLatency> Sites)
{
    /// <summary>Fail if any site fails; otherwise Unverified if any site (or no site at all) is unverified; else Pass.</summary>
    public LatencyVerdict Overall =>
        Sites.Any(s => s.Verdict == LatencyVerdict.Fail) ? LatencyVerdict.Fail
        : Sites.Count == 0 || Sites.Any(s => s.Verdict == LatencyVerdict.Unverified) ? LatencyVerdict.Unverified
        : LatencyVerdict.Pass;
}

/// <summary>
/// Amendment A9: per popular site, baseline and candidate runs are interleaved (B, C, B, C, …; 5 each by default,
/// same DNS) and compared on medians with <see cref="LatencyRule"/>. How a "baseline run" and a "candidate run"
/// are produced (engine off/on) is the caller's job; this class only orders, aggregates and judges.
/// A side's median exists only when a majority of its runs succeeded.
/// </summary>
public static class LatencyComparison
{
    public const int DefaultRuns = 5;

    public static async Task<LatencyReport> RunAsync(
        Func<CancellationToken, Task<SuiteReport>> baselineRun,
        Func<CancellationToken, Task<SuiteReport>> candidateRun,
        IEnumerable<string> targets,
        int runs,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(baselineRun);
        ArgumentNullException.ThrowIfNull(candidateRun);
        ArgumentOutOfRangeException.ThrowIfLessThan(runs, 1);
        var targetList = targets.ToList();

        var baseline = new List<SuiteReport>(runs);
        var candidate = new List<SuiteReport>(runs);
        for (var i = 0; i < runs; i++)
        {
            ct.ThrowIfCancellationRequested();
            baseline.Add(await baselineRun(ct).ConfigureAwait(false));
            ct.ThrowIfCancellationRequested();
            candidate.Add(await candidateRun(ct).ConfigureAwait(false));
        }

        return Compare(baseline, candidate, targetList);
    }

    public static LatencyReport Compare(IReadOnlyList<SuiteReport> baselineRuns, IReadOnlyList<SuiteReport> candidateRuns, IEnumerable<string> targets)
    {
        var sites = targets.Select(t =>
        {
            var b = MajorityMedian(baselineRuns, t);
            var c = MajorityMedian(candidateRuns, t);
            return new SiteLatency(t, b, c, b is { } bv ? LatencyRule.Allowance(bv) : null, LatencyRule.Evaluate(b, c));
        }).ToList();
        return new LatencyReport(sites);
    }

    private static TimeSpan? MajorityMedian(IReadOnlyList<SuiteReport> runs, string target)
    {
        var results = runs.SelectMany(r => r.Results).Where(r => r.Result.Target == target).Select(r => r.Result).ToList();
        var ok = results.Where(r => r.Ok && r.Latency is not null).Select(r => r.Latency!.Value).ToList();
        return results.Count > 0 && ok.Count * 2 > results.Count ? TimeSpanStats.Median(ok) : null;
    }
}
