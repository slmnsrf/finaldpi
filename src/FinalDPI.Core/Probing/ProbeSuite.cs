namespace FinalDPI.Core.Probing;

/// <summary>One probe run inside a suite, tagged with its group and kind.</summary>
public sealed record SuiteResult(TargetGroup Group, ProbeKind Kind, ProbeResult Result);

/// <summary>Per-target aggregate of a suite run. A target is OK when more than half of its runs were OK.</summary>
public sealed record TargetSummary(
    string Target, TargetGroup Group, ProbeKind Kind, int Runs, int OkRuns, TimeSpan? MedianLatency, string? Failure)
{
    public bool Ok => OkRuns * 2 > Runs;
}

/// <summary>All results of one suite run.</summary>
public sealed record SuiteReport(IReadOnlyList<SuiteResult> Results)
{
    private IReadOnlyList<TargetSummary>? _summaries;

    /// <summary>One summary per target, in first-seen order.</summary>
    public IReadOnlyList<TargetSummary> Summaries => _summaries ??= Summarise(Results);

    public TargetSummary? Summary(string target) => Summaries.FirstOrDefault(s => s.Target == target);

    /// <summary>Median latency of the target's successful runs; null if none succeeded.</summary>
    public TimeSpan? Median(string target) => Summary(target)?.MedianLatency;

    public bool IsOk(string target) => Summary(target)?.Ok ?? false;

    public IEnumerable<TargetSummary> InGroup(TargetGroup group) => Summaries.Where(s => s.Group == group);

    private static List<TargetSummary> Summarise(IReadOnlyList<SuiteResult> results)
        => results
            .GroupBy(r => r.Result.Target)
            .Select(g =>
            {
                var first = g.First();
                var runs = g.Select(r => r.Result).ToList();
                var failure = runs.Where(r => !r.Ok && r.Failure is not null)
                    .GroupBy(r => r.Failure!)
                    .OrderByDescending(f => f.Count())
                    .Select(f => f.Key)
                    .FirstOrDefault();
                return new TargetSummary(
                    g.Key,
                    first.Group,
                    first.Kind,
                    runs.Count,
                    runs.Count(r => r.Ok),
                    TimeSpanStats.Median(runs.Where(r => r.Ok && r.Latency is not null).Select(r => r.Latency!.Value)),
                    failure);
            })
            .ToList();
}

/// <summary>
/// Runs the probes of the enabled groups (amendment A12). <see cref="TargetGroup.Popular"/> probes always run:
/// they feed the connectivity gate and the latency rule. Popular probes repeat <c>repeats</c> times;
/// everything runs in parallel, at most <see cref="MaxParallel"/> at once.
/// </summary>
public sealed class ProbeSuite
{
    public const int MaxParallel = 8;

    public ProbeSuite(IEnumerable<ProbeEntry> probes, IReadOnlySet<TargetGroup> enabledGroups)
    {
        ArgumentNullException.ThrowIfNull(probes);
        ArgumentNullException.ThrowIfNull(enabledGroups);
        var all = probes.ToList();
        var duplicate = all.GroupBy(p => p.Probe.Target).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new ArgumentException($"Duplicate probe target '{duplicate.Key}'.", nameof(probes));
        }

        All = all;
        EnabledGroups = enabledGroups;
        Active = all.Where(p => p.Group == TargetGroup.Popular || enabledGroups.Contains(p.Group)).ToList();
    }

    public IReadOnlyList<ProbeEntry> All { get; }

    public IReadOnlySet<TargetGroup> EnabledGroups { get; }

    /// <summary>The probes that will actually run.</summary>
    public IReadOnlyList<ProbeEntry> Active { get; }

    /// <summary>A suite with only the popular reachability probes (for interleaved latency runs).</summary>
    public ProbeSuite PopularOnly()
        => new(Active.Where(p => p.Group == TargetGroup.Popular && p.Kind == ProbeKind.Reachability), EnabledGroups);

    public async Task<SuiteReport> RunAsync(int repeats, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(repeats, 1);
        ct.ThrowIfCancellationRequested();

        var jobs = Active
            .SelectMany(p => Enumerable.Repeat(p, p.Group == TargetGroup.Popular ? repeats : 1))
            .ToList();

        using var throttle = new SemaphoreSlim(MaxParallel);
        var tasks = jobs.Select(async entry =>
        {
            await throttle.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return new SuiteResult(entry.Group, entry.Kind, await RunOneAsync(entry.Probe, ct).ConfigureAwait(false));
            }
            finally
            {
                throttle.Release();
            }
        }).ToList();

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return new SuiteReport(results);
    }

    private static async Task<ProbeResult> RunOneAsync(IProbe probe, CancellationToken ct)
    {
        try
        {
            return await probe.RunAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ProbeResult(probe.Target, false, null, ProbeFailures.Error, ex.GetType().Name + ": " + ex.Message);
        }
    }
}
