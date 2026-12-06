using FinalDPI.Core.Engines;

namespace FinalDPI.Service;

/// <summary>A known DPI/DNS tool service found on this PC.</summary>
public sealed record DetectedTool(string ServiceName, ServiceState State)
{
    public bool IsRunning => State is ServiceState.Running or ServiceState.StartPending;
}

public enum ToolFailureReason
{
    StopFailed,
    StopTimedOut,
    DeleteFailed,
}

public sealed record ToolFailure(string Name, ToolFailureReason Reason, string? Detail);

/// <summary>
/// Result of stopping/removing other tools. <see cref="WereRunning"/> is the restore list (amendment A16):
/// if the install or the first test fails, exactly these services are started again.
/// </summary>
public sealed record ToolStopReport(
    IReadOnlyList<string> WereRunning,
    IReadOnlyList<string> Stopped,
    IReadOnlyList<string> Deleted,
    IReadOnlyList<ToolFailure> Failures,
    GuardResult Guard);

/// <summary>
/// Finds other DPI-bypass / DNS tools (SplitWire's GoodbyeDPI, zapret/winws, dnscrypt-proxy) that would
/// conflict with FinalDPI over the WinDivert driver. <see cref="Detect"/> only queries.
/// <see cref="StopAsync"/> (temporary, the default per A16) and <see cref="RemoveAsync"/> (permanent, admin-only,
/// offered later) act only on names from <see cref="KnownServiceNames"/> — never on anything else — and only after
/// the owner's explicit consent, which is the caller's responsibility.
/// Engines are stopped before <c>dnscrypt-proxy</c>; callers must hand DNS over first if the adapters point at it.
/// </summary>
public sealed class OtherToolsDetector
{
    public static readonly IReadOnlyList<string> KnownServiceNames = ["GoodbyeDPI", "zapret", "zapret2", "winws1", "winws2", "dnscrypt-proxy"];

    public static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private const string DnsResolverService = "dnscrypt-proxy";

    private readonly IServiceControl _sc;
    private readonly WinDivertGuard _guard;
    private readonly TimeProvider _clock;

    public OtherToolsDetector(IServiceControl sc, WinDivertGuard guard, TimeProvider clock)
    {
        _sc = sc ?? throw new ArgumentNullException(nameof(sc));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>Read-only: queries each known name and returns those that exist, in <see cref="KnownServiceNames"/> order.</summary>
    public IReadOnlyList<DetectedTool> Detect()
        => KnownServiceNames
            .Select(n => new DetectedTool(n, _sc.Query(n)))
            .Where(t => t.State != ServiceState.Absent)
            .ToList();

    /// <summary>Stops the named tools (no deletion), then waits for the WinDivert driver.</summary>
    public Task<ToolStopReport> StopAsync(IEnumerable<string> names, CancellationToken ct) => RunAsync(names, delete: false, ct);

    /// <summary>Stops, deletes, then waits for the WinDivert driver. Services that fail to stop are not deleted.</summary>
    public Task<ToolStopReport> RemoveAsync(IEnumerable<string> names, CancellationToken ct) => RunAsync(names, delete: true, ct);

    private async Task<ToolStopReport> RunAsync(IEnumerable<string> names, bool delete, CancellationToken ct)
    {
        var targets = Canonicalise(names);
        var wereRunning = new List<string>();
        var stopped = new List<string>();
        var deleted = new List<string>();
        var failures = new List<ToolFailure>();

        foreach (var name in targets)
        {
            ct.ThrowIfCancellationRequested();
            var state = _sc.Query(name);
            if (state == ServiceState.Absent)
            {
                continue;
            }

            if (state != ServiceState.Stopped)
            {
                if (state is ServiceState.Running or ServiceState.StartPending)
                {
                    wereRunning.Add(name);
                }

                var failure = await StopAndWaitAsync(name, state, ct).ConfigureAwait(false);
                if (failure is not null)
                {
                    failures.Add(failure);
                    continue;
                }

                stopped.Add(name);
            }

            if (delete)
            {
                try
                {
                    _sc.Delete(name);
                    deleted.Add(name);
                }
                catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    failures.Add(new ToolFailure(name, ToolFailureReason.DeleteFailed, ex.Message));
                }
            }
        }

        var guard = await _guard.EnsureStoppedAsync(ct).ConfigureAwait(false);
        return new ToolStopReport(wereRunning, stopped, deleted, failures, guard);
    }

    private async Task<ToolFailure?> StopAndWaitAsync(string name, ServiceState state, CancellationToken ct)
    {
        if (state != ServiceState.StopPending)
        {
            try
            {
                _sc.Stop(name);
            }
            catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                return new ToolFailure(name, ToolFailureReason.StopFailed, ex.Message);
            }
        }

        var deadline = _clock.GetUtcNow() + StopTimeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_sc.Query(name) is ServiceState.Stopped or ServiceState.Absent)
            {
                return null;
            }

            if (_clock.GetUtcNow() >= deadline)
            {
                return new ToolFailure(name, ToolFailureReason.StopTimedOut, null);
            }

            await Task.Delay(PollInterval, _clock, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Only inventory names (case-insensitive, canonical spelling), de-duplicated, engines before the DNS resolver.</summary>
    private static List<string> Canonicalise(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var result = new List<string>();
        foreach (var n in names)
        {
            var known = KnownServiceNames.FirstOrDefault(k => string.Equals(k, n, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"'{n}' is not a known tool service; refusing to touch it.", nameof(names));
            if (!result.Contains(known))
            {
                result.Add(known);
            }
        }

        return result
            .OrderBy(n => n == DnsResolverService ? 1 : 0)
            .ThenBy(n => KnownServiceNames.ToList().IndexOf(n))
            .ToList();
    }
}
