namespace FinalDPI.Core.Probing;

public sealed record GateResult(bool Online, int PopularOk, int PopularTotal);

/// <summary>
/// Full connectivity gate (spec §10 step 2, amendment A12): online when at least <see cref="MinPopularOk"/>
/// popular sites are reachable. Required before any method change; a failing gate means "network down or
/// captive portal", never "mark this method".
/// </summary>
public static class ConnectivityGate
{
    public const int MinPopularOk = 3;

    public static GateResult Evaluate(SuiteReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var popular = report.InGroup(TargetGroup.Popular).Where(s => s.Kind == ProbeKind.Reachability).ToList();
        var ok = popular.Count(s => s.Ok);
        return new GateResult(ok >= MinPopularOk, ok, popular.Count);
    }

    public static bool IsOnline(SuiteReport report) => Evaluate(report).Online;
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
