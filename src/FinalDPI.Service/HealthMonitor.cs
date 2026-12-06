using FinalDPI.Core.Probing;

namespace FinalDPI.Service;

public enum HealthVerdict
{
    /// <summary>Discord and the popular site work.</summary>
    Healthy,

    /// <summary>The cheap check failed but the full connectivity gate also failed: the network is down, do nothing (A12).</summary>
    NetworkDown,

    /// <summary>Discord fails with the network up; fewer than <see cref="HealthMonitor.FailuresBeforeTest"/> in a row so far.</summary>
    Failing,

    /// <summary>The third confirmed failure in a row: run a Quick test (spec §10, A12). The counter restarts.</summary>
    RunQuickTest,

    /// <summary>
    /// The gate failed at the name lookup while well-known IPs answer: the network is up but this computer's DNS setting is
    /// broken. Never counts toward a test; the supervisor turns on encrypted DNS (Automatic) or asks for attention.
    /// </summary>
    SystemDnsBroken,
}

/// <summary>
/// Health check (spec §10, A12): the cheap trigger (<see cref="HealthProbe"/>: Discord gateway + one popular site); when it
/// is not healthy, the full <see cref="ConnectivityGate"/> decides whether the network itself is down. Only confirmed
/// failures (gate online, Discord failing) count; three in a row ask for a Quick test. A network-down result never
/// counts and resets the streak, so an outage can never lead to a method change. Scheduling (every 5 min and on network
/// change) is the supervisor's; this class only judges. Thread-safe for one caller at a time.
/// </summary>
public sealed class HealthMonitor
{
    public const int FailuresBeforeTest = 3;
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    private readonly Func<HealthProbe> _probe;
    private readonly Func<ProbeSuite> _gateSuite;
    private readonly IpReachability? _ip;
    private int _failures;

    /// <param name="probe">The cheap trigger.</param>
    /// <param name="gateSuite">A suite whose popular probes feed <see cref="ConnectivityGate"/>.</param>
    /// <param name="ip">DNS-free reachability check; null = a failing gate is always <see cref="HealthVerdict.NetworkDown"/>.</param>
    public HealthMonitor(Func<HealthProbe> probe, Func<ProbeSuite> gateSuite, IpReachability? ip = null)
    {
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _gateSuite = gateSuite ?? throw new ArgumentNullException(nameof(gateSuite));
        _ip = ip;
    }

    /// <summary>Confirmed failures in a row so far.</summary>
    public int ConsecutiveFailures => Volatile.Read(ref _failures);

    public void Reset() => Volatile.Write(ref _failures, 0);

    public async Task<HealthVerdict> CheckAsync(CancellationToken ct)
    {
        var cheap = await _probe().RunAsync(ct).ConfigureAwait(false);
        if (cheap.Status == HealthStatus.Healthy)
        {
            Reset();
            return HealthVerdict.Healthy;
        }

        var gate = await _gateSuite().PopularOnly().RunAsync(1, ct).ConfigureAwait(false);
        switch (await ConnectivityGate.ClassifyAsync(gate, _ip, ct).ConfigureAwait(false))
        {
            case NetworkCondition.Offline:
                Reset();
                return HealthVerdict.NetworkDown;
            case NetworkCondition.SystemDnsBroken:
                Reset();
                return HealthVerdict.SystemDnsBroken;
        }

        if (cheap.Gateway.Ok)
        {
            // Only the single popular site failed while the network is up: not a Discord problem.
            Reset();
            return HealthVerdict.Healthy;
        }

        if (Interlocked.Increment(ref _failures) >= FailuresBeforeTest)
        {
            Reset();
            return HealthVerdict.RunQuickTest;
        }

        return HealthVerdict.Failing;
    }
}
