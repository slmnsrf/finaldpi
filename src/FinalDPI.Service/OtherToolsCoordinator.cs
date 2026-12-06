using FinalDPI.Core.Dns;
using FinalDPI.Core.Engines;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.State;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinalDPI.Service;

/// <summary>Result of stopping or removing other tools, plus whether FinalDPI took over DNS from their resolver.</summary>
public sealed record ToolsStopOutcome(OtherToolsResult Result, IReadOnlyList<string> WereRunning, GuardResult Guard, bool DnsTakenOver);

/// <summary>
/// Hands the PC over from another bypass tool (SplitWire's GoodbyeDPI / zapret / dnscrypt-proxy) and back (A16), keeping
/// DNS working throughout (spec §11): when their <c>dnscrypt-proxy</c> served the adapters on loopback, FinalDPI records
/// those adapter settings, stops the tool and immediately serves loopback with its own resolver (Cloudflare); if that
/// fails, the adapters fall back to DHCP rather than a dead resolver. Restoring reverses it: FinalDPI's resolver and
/// adapter changes are undone first, their services are started (resolver first), and the recorded loopback settings
/// are re-applied only once their resolver runs again. Acts only on <see cref="OtherToolsDetector.KnownServiceNames"/>.
/// The caller must have stopped FinalDPI's own engines before <see cref="RestoreAsync"/>.
/// </summary>
public sealed class OtherToolsCoordinator
{
    public const string ResolverService = "dnscrypt-proxy";
    public const string HandoverFileName = "other-tools-dns.json";
    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);

    private readonly OtherToolsDetector _detector;
    private readonly IServiceControl _sc;
    private readonly WinDivertGuard _guard;
    private readonly DnsManager _dns;
    private readonly IDnsAdapterApi _adapters;
    private readonly TimeProvider _clock;
    private readonly string _handoverPath;
    private readonly ILogger _log;

    public OtherToolsCoordinator(
        OtherToolsDetector detector,
        IServiceControl sc,
        WinDivertGuard guard,
        DnsManager dns,
        IDnsAdapterApi adapters,
        string dataDir,
        TimeProvider clock,
        ILogger? logger = null)
    {
        _detector = detector;
        _sc = sc;
        _guard = guard;
        _dns = dns;
        _adapters = adapters;
        _clock = clock;
        _handoverPath = Path.Combine(dataDir, HandoverFileName);
        _log = logger ?? NullLogger.Instance;
    }

    /// <summary>Known tools that are running now (inventory order).</summary>
    public IReadOnlyList<string> RunningTools() =>
        _detector.Detect().Where(t => t.IsRunning).Select(t => t.ServiceName).ToList();

    /// <summary>Known tools registered on this PC, running or not.</summary>
    public IReadOnlyList<string> RegisteredTools() => _detector.Detect().Select(t => t.ServiceName).ToList();

    /// <summary>Temporarily stops the named tools (A16 default). Unknown names are refused, never touched.</summary>
    public Task<ToolsStopOutcome> StopAsync(IReadOnlyList<string> names, CancellationToken ct) => RunAsync(names, remove: false, ct);

    /// <summary>Stops and deletes the named tools (admin, permanent).</summary>
    public Task<ToolsStopOutcome> RemoveAsync(IReadOnlyList<string> names, CancellationToken ct) => RunAsync(names, remove: true, ct);

    /// <summary>Starts the named tools again (those FinalDPI stopped) and gives DNS back to their resolver.</summary>
    public async Task<OtherToolsResult> RestoreAsync(IReadOnlyList<string> names, CancellationToken ct)
    {
        var (known, failed) = Split(names);

        // Our resolver and adapter changes go first: their resolver needs port 53, and their adapters' loopback setting
        // must not be put back while nothing answers there (DnsManager falls back to DHCP for that interval).
        await _dns.RestoreAsync(ct).ConfigureAwait(false);

        var ordered = known.OrderBy(n => n == ResolverService ? 0 : 1).ToList();
        var succeeded = new List<string>();
        var guardChecked = false;
        foreach (var name in ordered)
        {
            if (name != ResolverService && !guardChecked)
            {
                // Their engine loads the same WinDivert driver ours just released (spec §5).
                await _guard.EnsureStoppedAsync(ct).ConfigureAwait(false);
                guardChecked = true;
            }

            try
            {
                var state = _sc.Query(name);
                if (state == ServiceState.Absent)
                {
                    failed.Add(new OtherToolFailure(name, OtherToolFailureKind.StartFailed));
                    continue;
                }

                if (state is not (ServiceState.Running or ServiceState.StartPending))
                {
                    _sc.Start(name);
                }

                if (await WaitRunningAsync(name, ct).ConfigureAwait(false))
                {
                    succeeded.Add(name);
                }
                else
                {
                    failed.Add(new OtherToolFailure(name, OtherToolFailureKind.StartFailed));
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                _log.LogWarning(ex, "Could not start {Service}", name);
                failed.Add(new OtherToolFailure(name, OtherToolFailureKind.StartFailed));
            }
        }

        if (succeeded.Contains(ResolverService))
        {
            ReapplyHandedOverAdapters();
        }

        return new OtherToolsResult(succeeded, failed);
    }

    private async Task<ToolsStopOutcome> RunAsync(IReadOnlyList<string> names, bool remove, CancellationToken ct)
    {
        var (known, failed) = Split(names);
        var resolverWasServing = known.Contains(ResolverService)
                                 && _sc.Query(ResolverService) is ServiceState.Running or ServiceState.StartPending;
        var loopbackAdapters = resolverWasServing && _dns.Ownership is null
            ? _adapters.ReadActive().Where(a => a.IsLoopbackOnly).ToList()
            : [];
        if (loopbackAdapters.Count > 0)
        {
            JsonFile.Write(_handoverPath, loopbackAdapters); // recorded before anything changes
        }

        var report = remove
            ? await _detector.RemoveAsync(known, ct).ConfigureAwait(false)
            : await _detector.StopAsync(known, ct).ConfigureAwait(false);

        foreach (var f in report.Failures)
        {
            failed.Add(new OtherToolFailure(f.Name, f.Reason switch
            {
                ToolFailureReason.StopTimedOut => OtherToolFailureKind.StopTimedOut,
                ToolFailureReason.DeleteFailed => OtherToolFailureKind.DeleteFailed,
                _ => OtherToolFailureKind.StopFailed,
            }));
        }

        var dnsTakenOver = false;
        if (loopbackAdapters.Count > 0 && _sc.Query(ResolverService) is ServiceState.Stopped or ServiceState.Absent)
        {
            dnsTakenOver = await TakeOverDnsAsync(loopbackAdapters, ct).ConfigureAwait(false);
        }

        if (remove)
        {
            // Removed tools cannot be restored: their loopback settings would point at nothing.
            TryDelete(_handoverPath);
        }

        var succeeded = known.Where(n => failed.All(f => f.Name != n)).ToList();
        return new ToolsStopOutcome(new OtherToolsResult(succeeded, failed), report.WereRunning, report.Guard, dnsTakenOver);
    }

    private async Task<bool> TakeOverDnsAsync(IReadOnlyList<AdapterDnsSnapshot> loopback, CancellationToken ct)
    {
        try
        {
            if (await _dns.ApplyAsync(ServiceDnsStep.AutomaticChoice, null, ct).ConfigureAwait(false) == DnsApplyResult.Applied)
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "DNS takeover failed");
        }

        // Never leave adapters pointing at a resolver that is gone: DHCP until the tool comes back.
        foreach (var a in loopback)
        {
            try
            {
                _adapters.Restore(a with { V4 = [], V4Dhcp = true, V6 = [], V6Dhcp = true });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Could not reset DNS of {Adapter}", a.Alias);
            }
        }

        _adapters.FlushCache();
        return false;
    }

    private void ReapplyHandedOverAdapters()
    {
        List<AdapterDnsSnapshot>? recorded;
        try
        {
            recorded = JsonFile.Read<List<AdapterDnsSnapshot>>(_handoverPath);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException)
        {
            recorded = null;
        }

        if (recorded is null)
        {
            return;
        }

        var current = _adapters.ReadActive().ToDictionary(a => a.InterfaceId);
        foreach (var original in recorded)
        {
            if (current.TryGetValue(original.InterfaceId, out var now))
            {
                _adapters.Restore(original with { InterfaceIndex = now.InterfaceIndex });
            }
        }

        _adapters.FlushCache();
        TryDelete(_handoverPath);
    }

    private async Task<bool> WaitRunningAsync(string name, CancellationToken ct)
    {
        var deadline = _clock.GetUtcNow() + StartTimeout;
        while (true)
        {
            var state = _sc.Query(name);
            if (state == ServiceState.Running)
            {
                return true;
            }

            if (state is ServiceState.Absent || _clock.GetUtcNow() >= deadline)
            {
                return false;
            }

            await Task.Delay(OtherToolsDetector.PollInterval, _clock, ct).ConfigureAwait(false);
        }
    }

    private static (List<string> Known, List<OtherToolFailure> Failed) Split(IReadOnlyList<string> names)
    {
        var known = new List<string>();
        var failed = new List<OtherToolFailure>();
        foreach (var n in names)
        {
            var match = OtherToolsDetector.KnownServiceNames.FirstOrDefault(k => string.Equals(k, n, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                failed.Add(new OtherToolFailure(n, OtherToolFailureKind.NotKnown));
            }
            else if (!known.Contains(match))
            {
                known.Add(match);
            }
        }

        return (known, failed);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
