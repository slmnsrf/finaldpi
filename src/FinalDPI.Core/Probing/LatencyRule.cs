namespace FinalDPI.Core.Probing;

/// <summary>Tri-state latency outcome: a missing baseline is never a pass.</summary>
public enum LatencyVerdict
{
    Pass,
    Fail,
    Unverified,
}

/// <summary>
/// Amendment A9 latency rule (replaces the plan and spec wording): pass if
/// <c>candidate ≤ baseline + min(50 ms, max(15 ms, 0.5 × baseline))</c>, compared on medians of
/// interleaved runs (see <see cref="LatencyComparison"/>).
/// </summary>
public static class LatencyRule
{
    public static readonly TimeSpan Floor = TimeSpan.FromMilliseconds(15);
    public static readonly TimeSpan Cap = TimeSpan.FromMilliseconds(50);

    public static TimeSpan Allowance(TimeSpan baseline)
    {
        var half = TimeSpan.FromTicks(Math.Max(0, baseline.Ticks) / 2);
        var atLeastFloor = half > Floor ? half : Floor;
        return atLeastFloor < Cap ? atLeastFloor : Cap;
    }

    public static bool Passes(TimeSpan baseline, TimeSpan measured) => measured <= baseline + Allowance(baseline);

    /// <summary>No baseline → <see cref="LatencyVerdict.Unverified"/>; baseline but no candidate value → <see cref="LatencyVerdict.Fail"/>.</summary>
    public static LatencyVerdict Evaluate(TimeSpan? baseline, TimeSpan? candidate)
    {
        if (baseline is not { } b)
        {
            return LatencyVerdict.Unverified;
        }

        if (candidate is not { } c)
        {
            return LatencyVerdict.Fail;
        }

        return Passes(b, c) ? LatencyVerdict.Pass : LatencyVerdict.Fail;
    }
}

public static class TimeSpanStats
{
    /// <summary>Median (mean of the middle two for even counts); null when empty.</summary>
    public static TimeSpan? Median(IEnumerable<TimeSpan> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0)
        {
            return null;
        }

        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1
            ? sorted[mid]
            : TimeSpan.FromTicks((sorted[mid - 1].Ticks + sorted[mid].Ticks) / 2);
    }
}
