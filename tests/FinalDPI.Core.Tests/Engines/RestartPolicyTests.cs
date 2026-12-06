using FinalDPI.Core.Engines;

namespace FinalDPI.Core.Tests.Engines;

/// <summary>Manually advanced clock (Microsoft.Extensions.TimeProvider.Testing is not referenced).</summary>
internal sealed class RestartTestClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public class RestartPolicyTests
{
    [Fact]
    public void RestartPolicy_GivesUpAfterThreeIn5Min()
    {
        var clock = new RestartTestClock();
        var policy = new RestartPolicy(clock);

        policy.RecordExit();
        Assert.False(policy.ShouldGiveUp);
        clock.Advance(TimeSpan.FromMinutes(2));
        policy.RecordExit();
        Assert.False(policy.ShouldGiveUp);
        clock.Advance(TimeSpan.FromMinutes(2));
        policy.RecordExit();

        Assert.True(policy.ShouldGiveUp);
    }

    [Fact]
    public void RestartPolicy_SpreadOutExitsDoNotGiveUp()
    {
        var clock = new RestartTestClock();
        var policy = new RestartPolicy(clock);

        for (int i = 0; i < 5; i++)
        {
            policy.RecordExit();
            Assert.False(policy.ShouldGiveUp);
            clock.Advance(TimeSpan.FromMinutes(2.6));
        }
    }

    [Fact]
    public void RestartPolicy_BackoffOneFiveFifteen()
    {
        var clock = new RestartTestClock();
        var policy = new RestartPolicy(clock);

        Assert.Equal(TimeSpan.Zero, policy.NextDelay);
        policy.RecordExit();
        Assert.Equal(TimeSpan.FromSeconds(1), policy.NextDelay);
        policy.RecordExit();
        Assert.Equal(TimeSpan.FromSeconds(5), policy.NextDelay);
        policy.RecordExit();
        Assert.Equal(TimeSpan.FromSeconds(15), policy.NextDelay);
        policy.RecordExit();
        Assert.Equal(TimeSpan.FromSeconds(15), policy.NextDelay);
    }

    [Fact]
    public void RestartPolicy_OldExitsAgeOut()
    {
        var clock = new RestartTestClock();
        var policy = new RestartPolicy(clock);
        policy.RecordExit();
        policy.RecordExit();

        clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));

        Assert.Equal(0, policy.ExitsInWindow);
        policy.RecordExit();
        Assert.Equal(TimeSpan.FromSeconds(1), policy.NextDelay);
        Assert.False(policy.ShouldGiveUp);
    }

    [Fact]
    public void RestartPolicy_ResetClears()
    {
        var clock = new RestartTestClock();
        var policy = new RestartPolicy(clock);
        policy.RecordExit();
        policy.RecordExit();
        policy.RecordExit();

        policy.Reset();

        Assert.False(policy.ShouldGiveUp);
        Assert.Equal(0, policy.ExitsInWindow);
    }
}
