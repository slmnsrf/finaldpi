using FinalDPI.Core.Probing;

namespace FinalDPI.Core.Tests.Probing;

public class LatencyRuleTests
{
    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    [Theory]
    [InlineData(20, 35, true)]
    [InlineData(20, 36, false)]
    [InlineData(200, 250, true)]
    [InlineData(200, 251, false)]
    [InlineData(60, 90, true)]
    [InlineData(60, 91, false)]
    [InlineData(20, 10, true)] // faster than baseline always passes
    public void LatencyRule_Theory(int baselineMs, int candidateMs, bool expected)
    {
        Assert.Equal(expected, LatencyRule.Passes(Ms(baselineMs), Ms(candidateMs)));
        Assert.Equal(expected ? LatencyVerdict.Pass : LatencyVerdict.Fail,
            LatencyRule.Evaluate(Ms(baselineMs), Ms(candidateMs)));
    }

    [Theory]
    [InlineData(0, 15)]    // floor 15 ms
    [InlineData(20, 15)]   // 0.5 x 20 = 10 -> floor 15
    [InlineData(60, 30)]   // 0.5 x 60
    [InlineData(100, 50)]  // 0.5 x 100 = 50
    [InlineData(200, 50)]  // cap 50 ms
    public void Allowance_IsHalfBaselineClampedTo15And50(int baselineMs, int expectedMs)
        => Assert.Equal(Ms(expectedMs), LatencyRule.Allowance(Ms(baselineMs)));

    [Fact]
    public void MissingBaseline_IsUnverified_NotPass()
    {
        Assert.Equal(LatencyVerdict.Unverified, LatencyRule.Evaluate(null, Ms(20)));
        Assert.Equal(LatencyVerdict.Unverified, LatencyRule.Evaluate(null, null));
    }

    [Fact]
    public void MissingCandidate_WithBaseline_Fails()
        => Assert.Equal(LatencyVerdict.Fail, LatencyRule.Evaluate(Ms(20), null));

    [Fact]
    public void Median_OddEvenAndEmpty()
    {
        Assert.Equal(Ms(30), TimeSpanStats.Median([Ms(50), Ms(10), Ms(30)]));
        Assert.Equal(Ms(25), TimeSpanStats.Median([Ms(10), Ms(20), Ms(30), Ms(40)]));
        Assert.Null(TimeSpanStats.Median([]));
    }
}
