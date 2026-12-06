using System.Diagnostics;
using FinalDPI.Core.Dns;
using FinalDPI.Core.Engines;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.State;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinalDPI.Service;

/// <summary>Kills engine processes left behind (normally the service's job object already did).</summary>
public interface IStrayProcessKiller
{
    /// <summary>Kills processes whose executable lies under one of <paramref name="dirs"/>; returns how many.</summary>
    int KillUnder(IReadOnlyList<string> dirs);
}

public sealed record CleanupReport(
    bool ServiceStopped,
    int StrayProcessesKilled,
    bool DnsRestored,
    OtherToolsResult ToolsRestored,
    bool DriverRemoved,
    IReadOnlyList<string> Errors);

/// <summary>
/// Uninstall (<c>FinalDPI.Service.exe --cleanup</c>, spec §13, A16): waits for the FinalDPI service to stop (asking it to
/// if needed), kills stray engines, restores DNS from DnsManager's ownership journal, restarts the other tools FinalDPI
/// had stopped (with their DNS), and removes the WinDivert driver only when no known tool is registered and the driver
/// is stopped (a foreign consumer keeps it). Never throws; every step is attempted and failures are reported.
/// </summary>
public sealed class Cleanup
{
    public const string ServiceName = "FinalDPI";
    public static readonly TimeSpan ServiceStopTimeout = TimeSpan.FromSeconds(30);

    private readonly IServiceControl _sc;
    private readonly OtherToolsCoordinator _tools;
    private readonly DnsManager _dns;
    private readonly SettingsStore _store;
    private readonly IStrayProcessKiller _killer;
    private readonly IReadOnlyList<string> _engineDirs;
    private readonly TimeProvider _clock;
    private readonly ILogger _log;

    public Cleanup(
        IServiceControl sc,
        OtherToolsCoordinator tools,
        DnsManager dns,
        SettingsStore store,
        IStrayProcessKiller killer,
        IReadOnlyList<string> engineDirs,
        TimeProvider clock,
        ILogger? logger = null)
    {
        _sc = sc;
        _tools = tools;
        _dns = dns;
        _store = store;
        _killer = killer;
        _engineDirs = engineDirs;
        _clock = clock;
        _log = logger ?? NullLogger.Instance;
    }

    public async Task<CleanupReport> RunAsync(CancellationToken ct)
    {
        var errors = new List<string>();

        var stopped = await Step("stop service", errors, StopServiceAsync, false).ConfigureAwait(false);
        var killed = await Step("kill strays", errors, () => Task.FromResult(_killer.KillUnder(_engineDirs)), 0).ConfigureAwait(false);
        var dnsRestored = await Step("restore DNS", errors, async () =>
        {
            await _dns.RestoreAsync(ct).ConfigureAwait(false);
            return true;
        }, false).ConfigureAwait(false);

        var state = _store.LoadState();
        var toolsResult = await Step("restore other tools", errors, async () =>
        {
            if (state.Tools.Count == 0)
            {
                return new OtherToolsResult([], []);
            }

            var r = await _tools.RestoreAsync(state.Tools, ct).ConfigureAwait(false);
            _store.Save(state with
            {
                StoppedTools = state.Tools.Where(n => !r.Succeeded.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList(),
            });
            return r;
        }, new OtherToolsResult([], [])).ConfigureAwait(false);

        var driverRemoved = await Step("remove driver", errors, () => Task.FromResult(RemoveDriverIfUnused()), false).ConfigureAwait(false);
        await Step("save state", errors, () =>
        {
            _store.Save(_store.LoadState() with { DnsEffective = DnsChoice.Keep });
            return Task.FromResult(true);
        }, false).ConfigureAwait(false);

        var report = new CleanupReport(stopped, killed, dnsRestored, toolsResult, driverRemoved, errors);
        _log.LogInformation("Cleanup: service stopped {Stopped}, strays killed {Killed}, DNS restored {Dns}, tools restored {Tools}, driver removed {Driver}, errors {Errors}",
            stopped, killed, dnsRestored, string.Join(",", toolsResult.Succeeded), driverRemoved, errors.Count);
        return report;
    }

    private async Task<bool> StopServiceAsync()
    {
        var state = _sc.Query(ServiceName);
        if (state is ServiceState.Absent or ServiceState.Stopped)
        {
            return true;
        }

        if (state != ServiceState.StopPending)
        {
            _sc.Stop(ServiceName);
        }

        var deadline = _clock.GetUtcNow() + ServiceStopTimeout;
        while (_clock.GetUtcNow() < deadline)
        {
            if (_sc.Query(ServiceName) is ServiceState.Absent or ServiceState.Stopped)
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), _clock).ConfigureAwait(false);
        }

        return false;
    }

    private bool RemoveDriverIfUnused()
    {
        var registered = _tools.RegisteredTools();
        if (registered.Count > 0)
        {
            _log.LogInformation("WinDivert kept: other tools registered ({Tools})", string.Join(", ", registered));
            return false;
        }

        var driver = _sc.Query(WinDivertGuard.DefaultDriverServiceName);
        if (driver == ServiceState.Absent)
        {
            return false;
        }

        if (driver != ServiceState.Stopped)
        {
            _log.LogInformation("WinDivert kept: driver is {State} (another consumer)", driver);
            return false;
        }

        _sc.Delete(WinDivertGuard.DefaultDriverServiceName);
        return true;
    }

    private async Task<T> Step<T>(string name, List<string> errors, Func<Task<T>> body, T fallback)
    {
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Cleanup step '{Step}' failed", name);
            errors.Add($"{name}: {ex.GetType().Name}: {ex.Message}");
            return fallback;
        }
    }
}

/// <summary>Kills goodbyedpi/winws2/dnscrypt-proxy processes running from FinalDPI's install folder only.</summary>
public sealed class WindowsStrayProcessKiller : IStrayProcessKiller
{
    private static readonly string[] Names = ["goodbyedpi", "winws2", "dnscrypt-proxy"];

    public int KillUnder(IReadOnlyList<string> dirs)
    {
        var roots = dirs.Select(d => Path.GetFullPath(d).TrimEnd('\\') + "\\").ToList();
        var killed = 0;
        foreach (var name in Names)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    try
                    {
                        var file = p.MainModule?.FileName;
                        if (file is null || !roots.Any(r => file.StartsWith(r, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue; // not ours (e.g. SplitWire's)
                        }

                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(5000);
                        killed++;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                    {
                    }
                }
            }
        }

        return killed;
    }
}
