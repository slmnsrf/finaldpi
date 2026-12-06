namespace FinalDPI.Core.Probing;

/// <param name="Online">At least <see cref="ConnectivityGate.MinPopularOk"/> popular sites are reachable.</param>
/// <param name="PopularOk">Popular sites that were reachable.</param>
/// <param name="PopularTotal">Popular sites probed.</param>
/// <param name="DnsFailures">Failing popular sites whose failure was a name lookup (see <see cref="ConnectivityGate.IsDnsFailure"/>).</param>
public sealed record GateResult(bool Online, int PopularOk, int PopularTotal, int DnsFailures = 0)
{
    /// <summary>
    /// Offline, and most failing popular sites could not even be looked up: the system resolver may be the problem rather
    /// than the network. Only an <see cref="IpReachability"/> check can tell.
    /// </summary>
    public bool MostlyDnsFailures => !Online && DnsFailures > 0 && DnsFailures * 2 > PopularTotal - PopularOk;
}

/// <summary>What a failing gate means.</summary>
public enum NetworkCondition
{
    /// <summary>The gate passed.</summary>
    Online,

    /// <summary>No internet (or a captive portal): nothing to fix.</summary>
    Offline,

    /// <summary>
    /// Popular sites fail at the name lookup while well-known IPs are reachable over TLS: the computer's own DNS setting is
    /// broken (e.g. adapters left on 127.0.0.1 by an uninstalled local resolver), not the network.
    /// </summary>
    SystemDnsBroken,
}

/// <summary>
/// Full connectivity gate (spec §10 step 2, amendment A12): online when at least <see cref="MinPopularOk"/>
/// popular sites are reachable. Required before any method change; a failing gate means "network down or
/// captive portal", never "mark this method" — unless <see cref="ClassifyAsync"/> finds the system DNS broken.
/// </summary>
public static class ConnectivityGate
{
    public const int MinPopularOk = 3;

    public static GateResult Evaluate(SuiteReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var popular = report.InGroup(TargetGroup.Popular).Where(s => s.Kind == ProbeKind.Reachability).ToList();
        var ok = popular.Count(s => s.Ok);
        var dns = popular.Count(s => !s.Ok && IsDnsFailure(s.Failure));
        return new GateResult(ok >= MinPopularOk, ok, popular.Count, dns);
    }

    public static bool IsOnline(SuiteReport report) => Evaluate(report).Online;

    /// <summary>
    /// A failure that may come from the system resolver: a lookup error, or a probe timeout (a resolver that hangs keeps the
    /// connect from ever starting). Connect, TLS and HTTP failures are not.
    /// </summary>
    public static bool IsDnsFailure(string? failure)
        => failure is ProbeFailures.DnsFailed or ProbeFailures.DnsTimeout or ProbeFailures.DnsNxDomain or ProbeFailures.Timeout;

    /// <summary>
    /// Online / Offline / SystemDnsBroken. The IP check runs only when the gate failed mostly at the lookup; without
    /// <paramref name="ip"/> a failing gate is always Offline.
    /// </summary>
    public static async Task<NetworkCondition> ClassifyAsync(SuiteReport report, IpReachability? ip, CancellationToken ct)
    {
        var gate = Evaluate(report);
        if (gate.Online)
            return NetworkCondition.Online;
        if (ip is null || !gate.MostlyDnsFailures)
            return NetworkCondition.Offline;
        return await ip.AnyReachableAsync(ct).ConfigureAwait(false) ? NetworkCondition.SystemDnsBroken : NetworkCondition.Offline;
    }
}

public enum HealthStatus
{
    /// <summary>Gateway and the popular site both OK.</summary>
    Healthy,

    /// <summary>The popular site works but Discord's gateway does not: run the full gate, then maybe a Quick test.</summary>
    TargetFailing,

    /// <summary>The popular site failed: the network itself may be down; only the full gate can tell.</summary>
    NetworkSuspect,
}

public sealed record HealthReport(HealthStatus Status, ProbeResult Gateway, ProbeResult Popular);

/// <summary>
/// Cheap periodic health trigger (amendment A12): Discord gateway + one popular site, run in parallel.
/// It only triggers; it never justifies a method change by itself — <see cref="ConnectivityGate"/> must pass first.
/// </summary>
public sealed class HealthProbe(IProbe gateway, IProbe popular)
{
    public IProbe Gateway { get; } = gateway ?? throw new ArgumentNullException(nameof(gateway));

    public IProbe Popular { get; } = popular ?? throw new ArgumentNullException(nameof(popular));

    public async Task<HealthReport> RunAsync(CancellationToken ct)
    {
        var g = Gateway.RunAsync(ct);
        var p = Popular.RunAsync(ct);
        var gr = await g.ConfigureAwait(false);
        var pr = await p.ConfigureAwait(false);
        var status = !pr.Ok ? HealthStatus.NetworkSuspect
            : !gr.Ok ? HealthStatus.TargetFailing
            : HealthStatus.Healthy;
        return new HealthReport(status, gr, pr);
    }
}
