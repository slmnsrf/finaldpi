using FinalDPI.Core.Presets;
using FinalDPI.Core.Probing;

namespace FinalDPI.Core.Testing;

/// <summary>Why a candidate did not pass.</summary>
public enum CandidateFailure
{
    None,

    /// <summary><see cref="Engines.IEngine.StartAsync"/> threw (e.g. executable missing).</summary>
    StartFailed,

    /// <summary>Fork did not acknowledge its lists in time (A5).</summary>
    NoAck,

    /// <summary>The engine exited before it was ready, or while it was measured.</summary>
    Exited,

    /// <summary>With the candidate running, the popular sites failed the connectivity gate (harm).</summary>
    GateFailed,

    /// <summary>An enabled Discord/Roblox target failed, or a DNS answer was redirected.</summary>
    TargetsFailed,

    /// <summary>A popular site's latency verdict was Fail (A9).</summary>
    TooSlow,
}

/// <summary>Result of testing one candidate.</summary>
public sealed record CandidateEvaluation(
    Candidate Candidate,
    CandidateFailure Failure,
    SuiteReport? Report,
    LatencyReport? Latency)
{
    public bool Passes => Failure == CandidateFailure.None;
}

/// <summary>
/// Pass/fail and ranking (spec §10.6, A9, A12). Only enabled groups are in a report (the suite filters them), so scoring
/// covers enabled groups only.
/// </summary>
public static class Scorer
{
    /// <summary>Groups that must work for a candidate to pass. User entries (Full mode) only count towards rank.</summary>
    public static bool IsRequired(TargetGroup g) => g is TargetGroup.Discord or TargetGroup.Roblox;

    /// <summary>
    /// Every required reachability target OK and no required DNS answer redirected. A DNS timeout or other non-redirect
    /// DNS failure does not fail a candidate by itself (reachability shows whether the site works).
    /// </summary>
    public static bool TargetsPass(SuiteReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        foreach (var s in report.Summaries.Where(s => IsRequired(s.Group)))
        {
            if (s.Kind == ProbeKind.Reachability && !s.Ok)
                return false;
            if (s.Kind == ProbeKind.Dns && !s.Ok && s.Failure == ProbeFailures.Poisoned)
                return false;
        }

        return true;
    }

    /// <summary>A14: a DNS answer for an enabled target was redirected (not merely slow or missing).</summary>
    public static bool HasRedirectedDns(SuiteReport report)
        => report.Summaries.Any(s => s.Kind == ProbeKind.Dns && s.Group != TargetGroup.Popular && !s.Ok && s.Failure == ProbeFailures.Poisoned);

    /// <summary>
    /// DNS blocking evidence for the Automatic policy: a redirected answer, or (field finding, Türk Telekom) a target
    /// name that does not resolve at all (timeout, NXDOMAIN, failure) while that same site is unreachable. A slow
    /// lookup for a site that still connects is not evidence. Popular sites never count (the gate already passed).
    /// </summary>
    public static bool HasDnsBlocking(SuiteReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        foreach (var s in report.Summaries)
        {
            if (s.Kind != ProbeKind.Dns || s.Group == TargetGroup.Popular || s.Ok)
                continue;
            if (s.Failure == ProbeFailures.Poisoned)
                return true;
            if (s.Failure is not (ProbeFailures.DnsTimeout or ProbeFailures.DnsNxDomain or ProbeFailures.DnsFailed))
                continue;
            var host = s.Target.StartsWith("dns:", StringComparison.Ordinal) ? s.Target[4..] : s.Target;
            if (report.Summaries.Any(r => r.Kind == ProbeKind.Reachability && !r.Ok && string.Equals(r.Target, host, StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        return false;
    }

    /// <summary>Required reachability targets that are OK (+ user targets OK), for partial results and ranking.</summary>
    public static int OkTargets(SuiteReport report)
        => report.Summaries.Count(s => s.Kind == ProbeKind.Reachability && s.Group != TargetGroup.Popular && s.Ok);

    /// <summary>Required groups with a failing reachability target or redirected DNS.</summary>
    public static IReadOnlyList<TargetGroup> FailingGroups(SuiteReport report)
        => report.Summaries
            .Where(s => IsRequired(s.Group) && !s.Ok && (s.Kind == ProbeKind.Reachability || s.Failure == ProbeFailures.Poisoned))
            .Select(s => s.Group)
            .Distinct()
            .OrderBy(g => g)
            .ToList();

    /// <summary>Median of the per-site candidate medians; null when nothing was measured.</summary>
    public static TimeSpan? PopularLatency(CandidateEvaluation e)
        => e.Latency is null ? null : TimeSpanStats.Median(e.Latency.Sites.Where(s => s.CandidateMedian is not null).Select(s => s.CandidateMedian!.Value));

    /// <summary>
    /// Best first: more OK targets, latency not failing, lower median popular latency, lower complexity, then test order.
    /// </summary>
    public static IReadOnlyList<CandidateEvaluation> Rank(IEnumerable<CandidateEvaluation> evaluations)
        => evaluations
            .Select((e, i) => (e, i))
            .OrderByDescending(x => x.e.Report is null ? -1 : OkTargets(x.e.Report))
            .ThenBy(x => x.e.Latency?.Overall == LatencyVerdict.Fail ? 1 : 0)
            .ThenBy(x => PopularLatency(x.e) ?? TimeSpan.MaxValue)
            .ThenBy(x => x.e.Candidate.Complexity)
            .ThenBy(x => x.i)
            .Select(x => x.e)
            .ToList();

    /// <summary>
    /// Partial: the engine ran, the gate held, and more targets worked than in the baseline — but it did not pass.
    /// </summary>
    public static bool IsPartial(CandidateEvaluation e, SuiteReport baseline)
        => !e.Passes
           && e.Failure is CandidateFailure.TargetsFailed or CandidateFailure.TooSlow
           && e.Report is not null
           && OkTargets(e.Report) > OkTargets(baseline);
}
