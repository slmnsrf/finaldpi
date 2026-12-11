using FinalDPI.Core.Dns;
using FinalDPI.Core.Engines;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.State;
using Microsoft.Extensions.Logging;

namespace FinalDPI.Service;

// Owner claim, settings, DNS, other tools, diagnostics.
public sealed partial class Supervisor
{
    // ------------------------------------------------------------------ identity (A17)

    public string? OwnerSid => _settings.OwnerSid;

    public string? ClaimTokenHash
    {
        get
        {
            try
            {
                var path = _d.Paths.ClaimFile;
                return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>The current status; while boot is still restoring the committed setup it waits (up to 15 s) so a client never sees a transient First run.</summary>
    public async Task<ServiceStatus> GetStatusAsync(CancellationToken ct)
    {
        if (!_coreBooted.Task.IsCompleted)
        {
            try
            {
                await _coreBooted.Task.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        return _status;
    }

    /// <summary>
    /// A17: records the owner once, discards the claim token and gives the owner read access to the lists and
    /// diagnostics folders (no Users access there). A second claim is refused even if the pipe let it through.
    /// </summary>
    public Task ClaimOwnerAsync(string callerSid, CancellationToken ct) =>
        Mutate(() =>
        {
            if (!string.IsNullOrEmpty(_settings.OwnerSid) || string.IsNullOrEmpty(callerSid))
            {
                throw new IpcException(IpcErrors.Forbidden);
            }

            SaveSettings(_settings with { OwnerSid = callerSid });
            try
            {
                File.Delete(_d.Paths.ClaimFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning(ex, "Could not delete the claim file");
            }

            foreach (var dir in new[] { _d.Paths.ListsDir, _d.Paths.DiagnosticsDir })
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    _d.Acl.GrantRead(dir, callerSid);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
                {
                    _log.LogError(ex, "Could not grant the owner read access on {Dir}", dir);
                }
            }

            _log.LogInformation("Owner claimed");
            return Task.CompletedTask;
        }, ct);

    // ------------------------------------------------------------------ simple settings

    /// <summary>A20: live toggle; the engine restarts with or without auto-add flags (observe-only engine on/off).</summary>
    public Task SetAutoAddAsync(SetAutoAddParams p, CancellationToken ct) =>
        Mutate(async () =>
        {
            if (_settings.AutoAddEnabled == p.Enabled)
            {
                return;
            }

            SaveSettings(_settings with { AutoAddEnabled = p.Enabled });
            _observeGaveUp = false;
            if (!_testing)
            {
                await ReconcileEngineAsync().ConfigureAwait(false);
            }
        }, ct);

    public Task SetIspAsync(SetIspParams p, CancellationToken ct)
    {
        if (p.Isp is { } isp && (!Enum.IsDefined(isp) || isp == Core.Isp.IspId.Unknown))
        {
            throw new IpcException(IpcErrors.BadRequest);
        }

        return Mutate(() =>
        {
            SaveSettings(_settings with { IspOverride = p.Isp });
            return Task.CompletedTask;
        }, ct);
    }

    public Task SetLanguageAsync(SetLanguageParams p, CancellationToken ct) =>
        Mutate(() =>
        {
            SaveSettings(_settings with { Language = p.Lang });
            return Task.CompletedTask;
        }, ct);

    public Task SetTrayIconAsync(SetTrayIconParams p, CancellationToken ct) =>
        Mutate(() =>
        {
            SaveSettings(_settings with { TrayIconVisible = p.Visible });
            return Task.CompletedTask;
        }, ct);

    /// <summary>
    /// The on/off switch. Off: a running search is cancelled, a voice trial and a pause are dropped, the engine stops and
    /// stays off (no health checks, no retries) until it is switched on again; the setting survives restarts. DNS is a
    /// separate setting and is left as it is. On: the committed setup starts again.
    /// </summary>
    public async Task SetEnabledAsync(SetEnabledParams p, CancellationToken ct)
    {
        if (!p.Enabled)
        {
            await CancelTestAndWaitAsync(TimeSpan.FromSeconds(45)).ConfigureAwait(false);
        }

        await Mutate(async () =>
        {
            if (_settings.Enabled == p.Enabled)
            {
                return;
            }

            if (!p.Enabled)
            {
                if (_testing)
                {
                    throw new IpcException(IpcErrors.Busy);
                }

                _pausedUntil = null;
                _pauseTimer?.Dispose();
                _pauseTimer = null;
                _retry = null;
                if (_trial is { } trial)
                {
                    _log.LogInformation("Voice trial {Candidate} dropped: switched off", trial.CandidateId);
                    _trial = null;
                    await RestoreCommittedDnsAsync().ConfigureAwait(false);
                }
            }
            else
            {
                _engineGaveUp = false;
                _observeGaveUp = false;
                _restarts.Reset();
                if (_attention == AttentionReason.EngineFailed)
                {
                    _attention = null; // switching on is a fresh start; a new failure reports itself
                }
            }

            SaveSettings(_settings with { Enabled = p.Enabled });
            _log.LogInformation("Switched {State}", p.Enabled ? "on" : "off");
            await ReconcileEngineAsync().ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Ayrıntılar → Yöntem. A catalog id commits that method now (DNS stays as it is) and marks it as the owner's choice:
    /// the health check no longer replaces it. Null hands the choice back to the automatic search; what runs keeps
    /// running. Unknown ids answer <c>not_found</c>; during a search the call answers <c>busy</c>.
    /// </summary>
    public Task SetMethodAsync(SetMethodParams p, CancellationToken ct)
    {
        var method = Resolve(p.CandidateId);
        if (p.CandidateId is not null && method is null)
        {
            throw new IpcException(IpcErrors.NotFound);
        }

        return Mutate(async () =>
        {
            if (_testing)
            {
                throw new IpcException(IpcErrors.Busy);
            }

            if (method is null)
            {
                if (_state.Committed is { Manual: true } pinned)
                {
                    SaveState(_state with { Committed = pinned with { Manual = false } });
                    _log.LogInformation("Method choice is automatic again ({Candidate} keeps running)", pinned.CandidateId);
                }

                return;
            }

            if (_trial is { } trial)
            {
                _log.LogInformation("Voice trial {Candidate} dropped: the owner picked {Picked}", trial.CandidateId, method.Id);
                _trial = null;
                await RestoreCommittedDnsAsync().ConfigureAwait(false);
            }

            CommitConfig(new SavedConfig(method.Id, _state.DnsEffective, Manual: true));
            if (_attention is AttentionReason.NoneWorked or AttentionReason.AllMarked or AttentionReason.EngineFailed or AttentionReason.Offline)
            {
                _attention = null;
            }

            _retry = null;
            _engineGaveUp = false;
            _restarts.Reset();
            _health.Reset();
            await ReconcileEngineAsync().ConfigureAwait(false);
        }, ct);
    }

    public Task<DiagnosticsResult> ExportDiagnosticsAsync(CancellationToken ct) =>
        Task.Run(() => new DiagnosticsResult(Diagnostics.Export(_d.Paths, _settings, _state, _status, _clock)), ct);

    // ------------------------------------------------------------------ DNS (spec §11)

    /// <summary>
    /// Applies the DNS choice now. Keep → the user's own DNS is restored. Automatic → keeps an automatic Cloudflare
    /// switch, otherwise the user's DNS (the next test decides). A concrete provider → the bundled resolver; on failure
    /// the setting is not changed and the call answers <c>invalid_state</c> (DnsManager has already restored adapters).
    /// </summary>
    public Task SetDnsAsync(SetDnsParams p, CancellationToken ct)
    {
        if (p.Choice == DnsChoice.Custom && DnscryptConfig.ValidateCustom(p.Custom) is not null)
        {
            throw new IpcException(IpcErrors.BadRequest);
        }

        return Mutate(async () =>
        {
            if (_testing)
            {
                throw new IpcException(IpcErrors.Busy);
            }

            var custom = p.Choice == DnsChoice.Custom ? p.Custom : _settings.DnsCustom;
            DnsChoice effective;
            switch (p.Choice)
            {
                case DnsChoice.Keep:
                case DnsChoice.Automatic when _state.DnsEffective != ServiceDnsStep.AutomaticChoice:
                    await _d.Dns.RestoreAsync(_stopping.Token).ConfigureAwait(false);
                    effective = DnsChoice.Keep;
                    break;
                case DnsChoice.Automatic:
                    effective = _state.DnsEffective;
                    break;
                default:
                    var result = await _d.Dns.ApplyAsync(p.Choice, custom, _stopping.Token).ConfigureAwait(false);
                    if (result != DnsApplyResult.Applied)
                    {
                        _log.LogWarning("DNS {Choice} not applied: {Result}", p.Choice, result);
                        SaveState(_state with { DnsEffective = _d.Dns.Ownership is null ? DnsChoice.Keep : _state.DnsEffective });
                        throw new IpcException(result == DnsApplyResult.InvalidCustom ? IpcErrors.BadRequest : IpcErrors.InvalidState);
                    }

                    effective = p.Choice;
                    break;
            }

            SaveSettings(_settings with { Dns = p.Choice, DnsCustom = custom });
            SaveState(_state with
            {
                DnsEffective = effective,
                Committed = _state.Committed is { } c ? c with { Dns = effective } : null,
            });
            if (_attention == AttentionReason.ResolverFailed
                || (_attention == AttentionReason.SystemDnsBroken && effective != DnsChoice.Keep))
            {
                _attention = null;
            }

            _log.LogInformation("DNS set to {Choice}; in effect {Effective}", p.Choice, effective);
        }, ct);
    }

    private async Task RestoreDnsAtBootAsync()
    {
        var effective = _state.DnsEffective;
        if (effective is DnsChoice.Keep or DnsChoice.Automatic)
        {
            if (_d.Dns.Ownership is not null)
            {
                // A switch that was never committed (the service died mid-test): adapters may still point at our stopped
                // resolver. Put the user's DNS back (a dead loopback original becomes DHCP).
                _log.LogWarning("Uncommitted DNS change found at boot; restoring the user's DNS");
                await _d.Dns.RestoreAsync(_stopping.Token).ConfigureAwait(false);
            }

            return;
        }

        DnsApplyResult result;
        try
        {
            result = await _d.Dns.ApplyAsync(effective, _settings.DnsCustom, _stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _log.LogError(ex, "Restarting the resolver failed");
            result = DnsApplyResult.ResolverFailed;
        }

        if (result == DnsApplyResult.Applied)
        {
            return;
        }

        _log.LogError("Resolver could not be restored at boot ({Result}); the user's DNS is in effect", result);
        await _d.Dns.RestoreAsync(_stopping.Token).ConfigureAwait(false);
        SaveState(_state with { DnsEffective = DnsChoice.Keep });
        _attention ??= AttentionReason.ResolverFailed;
    }

    /// <summary>
    /// Boot: adapters pointing at a loopback resolver that does not answer (e.g. left by an uninstalled SplitWire
    /// DnsCrypt-Proxy) make every system lookup fail. Cheap check, no probes; skipped while other tools run (their resolver
    /// may still be starting) and while FinalDPI's own resolver is in effect.
    /// </summary>
    private async Task CheckSystemDnsAtBootAsync()
    {
        if (_toolsBlocking || _state.DnsEffective != DnsChoice.Keep)
        {
            return;
        }

        bool dead;
        try
        {
            dead = await _d.Dns.HasDeadLoopbackAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "System DNS check failed");
            return;
        }

        if (dead)
        {
            _log.LogWarning("System DNS points at a loopback resolver that does not answer");
            await OnSystemDnsBrokenAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The computer's own DNS does not work while the internet does (boot or health check). With the Automatic setting
    /// FinalDPI takes over with its encrypted resolver at once (the dead original is journalled, and restoring never puts a
    /// dead loopback resolver back: DHCP instead); otherwise, or if that fails, NeedsAttention: SystemDnsBroken
    /// ("Şifreli DNS'i aç"). Inside the queue.
    /// </summary>
    private async Task OnSystemDnsBrokenAsync()
    {
        if (_testing)
        {
            return;
        }

        if (_settings.Dns == DnsChoice.Automatic && _state.DnsEffective == DnsChoice.Keep && !_toolsBlocking)
        {
            DnsApplyResult result;
            try
            {
                result = await _d.Dns.ApplyAsync(ServiceDnsStep.AutomaticChoice, null, _stopping.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                _log.LogError(ex, "Turning on encrypted DNS failed");
                result = DnsApplyResult.ResolverFailed;
            }

            if (result == DnsApplyResult.Applied)
            {
                var effective = ServiceDnsStep.AutomaticChoice;
                SaveState(_state with
                {
                    DnsEffective = effective,
                    Committed = _state.Committed is { } c ? c with { Dns = effective } : null,
                });
                if (_attention == AttentionReason.SystemDnsBroken)
                {
                    _attention = null;
                }

                _log.LogInformation("System DNS was broken; encrypted DNS ({Choice}) is in effect", effective);
                return;
            }

            _log.LogError("System DNS is broken and encrypted DNS could not be turned on: {Result}", result);
        }

        _attention ??= AttentionReason.SystemDnsBroken;
    }

    /// <summary>
    /// The bundled resolver died (spec §13): the recorded DNS is restored at once, then one restart is tried; if that
    /// fails the user keeps their own DNS and sees "ResolverFailed".
    /// </summary>
    public void NotifyResolverExited() => Enqueue(async () =>
    {
        _log.LogError("Resolver exited unexpectedly; restoring the recorded DNS");
        await _d.Dns.OnResolverExitedAsync(_stopping.Token).ConfigureAwait(false);
        var effective = _state.DnsEffective;
        if (effective is not (DnsChoice.Keep or DnsChoice.Automatic)
            && await _d.Dns.ApplyAsync(effective, _settings.DnsCustom, _stopping.Token).ConfigureAwait(false) == DnsApplyResult.Applied)
        {
            _log.LogInformation("Resolver restarted");
            return;
        }

        await _d.Dns.RestoreAsync(_stopping.Token).ConfigureAwait(false);
        SaveState(_state with { DnsEffective = DnsChoice.Keep });
        _attention = AttentionReason.ResolverFailed;
        Publish();
    });

    // ------------------------------------------------------------------ other tools (A16)

    /// <summary>
    /// "Mevcut bağlantı aracını geçici olarak durdur" (A16): stops the named tools (known inventory names only), keeps DNS
    /// working through the handover, records which were running (for <see cref="RestoreOtherToolsAsync"/>), and when
    /// none is left running, starts FinalDPI's committed config.
    /// </summary>
    public Task<OtherToolsResult> StopOtherToolsAsync(OtherToolsParams p, CancellationToken ct) => StopOrRemoveAsync(p, remove: false, ct);

    /// <summary>Admin only: permanent removal; removed tools leave the restore list.</summary>
    public Task<OtherToolsResult> RemoveOtherToolsAsync(OtherToolsParams p, CancellationToken ct) => StopOrRemoveAsync(p, remove: true, ct);

    private Task<OtherToolsResult> StopOrRemoveAsync(OtherToolsParams p, bool remove, CancellationToken ct) =>
        Mutate(async () =>
        {
            if (_testing)
            {
                throw new IpcException(IpcErrors.Busy);
            }

            var outcome = remove
                ? await _tools.RemoveAsync(p.Names, _stopping.Token).ConfigureAwait(false)
                : await _tools.StopAsync(p.Names, _stopping.Token).ConfigureAwait(false);

            var stopped = _state.Tools.Union(outcome.WereRunning, StringComparer.OrdinalIgnoreCase).ToList();
            if (remove)
            {
                stopped = stopped.Where(n => !outcome.Result.Succeeded.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
            }

            SaveState(_state with { StoppedTools = stopped, DnsEffective = outcome.DnsTakenOver ? ServiceDnsStep.AutomaticChoice : _state.DnsEffective });
            _log.LogInformation("Other tools {Action}: ok {Ok}; failed {Failed}", remove ? "removed" : "stopped",
                string.Join(", ", outcome.Result.Succeeded), string.Join(", ", outcome.Result.Failed.Select(f => $"{f.Name}:{f.Kind}")));

            if (outcome.Guard == GuardResult.StuckStopPending)
            {
                _attention = AttentionReason.RestartRequired;
                return outcome.Result;
            }

            if (SafeRunningTools().Count == 0)
            {
                _toolsBlocking = false;
                if (_attention == AttentionReason.OtherToolRunning)
                {
                    _attention = null;
                }

                await ReconcileEngineAsync().ConfigureAwait(false);
            }

            return outcome.Result;
        }, ct);

    /// <summary>
    /// A16: starts the tools FinalDPI stopped (e.g. the install or first test failed). FinalDPI's own engine stops first
    /// and stays off while they run (NeedsAttention: OtherToolRunning).
    /// </summary>
    public Task<OtherToolsResult> RestoreOtherToolsAsync(CancellationToken ct) =>
        Mutate(async () =>
        {
            if (_testing)
            {
                throw new IpcException(IpcErrors.Busy);
            }

            var names = _state.Tools;
            if (names.Count == 0)
            {
                return new OtherToolsResult([], []);
            }

            _toolsBlocking = true;
            await ReconcileEngineAsync().ConfigureAwait(false); // nothing desired while blocked: stops our engine
            var result = await _tools.RestoreAsync(names, _stopping.Token).ConfigureAwait(false);
            SaveState(_state with
            {
                StoppedTools = names.Where(n => !result.Succeeded.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList(),
                DnsEffective = DnsChoice.Keep,
            });

            if (SafeRunningTools().Count > 0)
            {
                _attention = AttentionReason.OtherToolRunning;
                _sink.PublishOtherToolsFound(new OtherToolsFoundEvent(SafeRunningTools()));
            }
            else
            {
                _toolsBlocking = false;
                await ReconcileEngineAsync().ConfigureAwait(false);
            }

            return result;
        }, ct);
}
