using System.Net;
using FinalDPI.Core.Dns;
using FinalDPI.Core.Engines;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Presets;
using FinalDPI.Core.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinalDPI.Service;

/// <summary>
/// Everything platform-facing the <see cref="Supervisor"/> uses, so tests can replace all of it with fakes (no real
/// engines, DNS changes, services or network).
/// </summary>
public sealed class SupervisorDeps
{
    public required ServicePaths Paths { get; init; }

    /// <summary>The single engine instance per kind (the same instance on every call).</summary>
    public required Func<EngineKind, IEngine> Engines { get; init; }

    public required IProbeFactory Probes { get; init; }

    /// <summary>Service control for the WinDivert guard and other tools.</summary>
    public required IServiceControl Services { get; init; }

    /// <summary>The preset catalog (<see cref="PresetCatalog.All"/>).</summary>
    public required IReadOnlyList<Candidate> Candidates { get; init; }

    public required DnsManager Dns { get; init; }

    /// <summary>Adapter access for the DNS handover from other tools (A16).</summary>
    public required IDnsAdapterApi DnsAdapters { get; init; }

    public required IBuiltInLists BuiltIns { get; init; }

    /// <summary>ISP detection (spec §10.1); any failure must yield <see cref="IspId.Unknown"/>.</summary>
    public Func<CancellationToken, Task<IspId>> DetectIsp { get; init; } = _ => Task.FromResult(IspId.Unknown);

    /// <summary>A/AAAA lookup for whitelisted hosts (A4).</summary>
    public Func<string, CancellationToken, Task<IPAddress[]>> ResolveHost { get; init; } = System.Net.Dns.GetHostAddressesAsync;

    public IAclService Acl { get; init; } = NullAclService.Instance;

    public INetworkMonitor Network { get; init; } = NullNetworkMonitor.Instance;

    public TimeProvider Clock { get; init; } = TimeProvider.System;

    public ILogger Logger { get; init; } = NullLogger.Instance;

    /// <summary>Runner tuning; its <see cref="TestRunnerOptions.Readiness"/> is also used for the supervisor's own starts.</summary>
    public TestRunnerOptions? RunnerOptions { get; init; }

    /// <summary>WinDivert guard timeout (default 10 s).</summary>
    public TimeSpan? GuardTimeout { get; init; }

    /// <summary>True when the loaded WinDivert driver is FinalDPI's own copy (see <see cref="WinDivertGuard"/>).</summary>
    public Func<bool>? IsOwnDriver { get; init; }

    /// <summary>True while a WinDivert program other than ours runs; false lets the guard unload an idle driver.</summary>
    public Func<bool>? WinDivertConsumersRunning { get; init; }

    /// <summary>How long the fork has to acknowledge a list generation (A5).</summary>
    public TimeSpan ListsAckTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Auto-add notification/generation window (A8).</summary>
    public TimeSpan AutoAddWindow { get; init; } = AutoAddWatcher.DefaultCoalesceWindow;

    /// <summary>Time budget for resolving whitelisted hosts per generation (A4); misses fall back to the cache.</summary>
    public TimeSpan WhitelistResolveBudget { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Periodic work: health every 5 min, whitelist re-resolve every 30 min, adult list refresh check hourly. Off in tests.</summary>
    public bool BackgroundLoops { get; init; } = true;
}
