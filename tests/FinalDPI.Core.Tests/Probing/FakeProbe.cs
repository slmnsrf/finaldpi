using FinalDPI.Core.Probing;

namespace FinalDPI.Core.Tests.Probing;

/// <summary>Scripted probe: returns the result for the n-th call (0-based); counts calls.</summary>
internal sealed class FakeProbe(string target, Func<int, ProbeResult> script) : IProbe
{
    private int _calls;

    public string Target { get; } = target;

    public int Calls => Volatile.Read(ref _calls);

    public Task<ProbeResult> RunAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var n = Interlocked.Increment(ref _calls) - 1;
        return Task.FromResult(script(n));
    }

    public static FakeProbe Ok(string target, double ms = 20)
        => new(target, _ => new ProbeResult(target, true, TimeSpan.FromMilliseconds(ms), null));

    public static FakeProbe Fail(string target, string failure = ProbeFailures.Timeout)
        => new(target, _ => new ProbeResult(target, false, null, failure));

    /// <summary>Returns OK with the given latencies in call order (cycling).</summary>
    public static FakeProbe Sequence(string target, params double[] ms)
        => new(target, n => new ProbeResult(target, true, TimeSpan.FromMilliseconds(ms[n % ms.Length]), null));
}
