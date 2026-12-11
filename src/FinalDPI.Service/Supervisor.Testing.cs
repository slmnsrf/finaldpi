using System.Text.Json;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Lists;
using FinalDPI.Core.Presets;
using FinalDPI.Core.Probing;
using FinalDPI.Core.State;
using FinalDPI.Core.Testing;
using Microsoft.Extensions.Logging;
using IpcTestStep = FinalDPI.Core.Ipc.TestStep;
using RunnerTestStep = FinalDPI.Core.Testing.TestStep;

namespace FinalDPI.Service;

// Auto-test (spec §10, A1, A3, A12, A13), voice, health, pause.
public sealed partial class Supervisor
{
    private volatile bool _testing;
    private volatile bool _testRestoring;
    private volatile TestChecklist? _lastChecklist;
    private CancellationTokenSource? _testCts;
    private Task _testDone = Task.CompletedTask;
    private AttentionReason? _attentionBeforeTest;
    private (TestTrigger Trigger, TestMode Mode)? _retry;
    private DateTimeOffset _lastTryAnother = DateTimeOffset.MinValue;
    private int _healthRunning;

    /// <summary>Completes when the current (or last) test's outcome has been handled.</summary>
    internal Task TestDone => _testDone;

    /// <summary>True while an auto-test runs.</summary>
    public bool IsTesting => _testing;

    // ------------------------------------------------------------------ pipe: tests

    public Task StartTestAsync(StartTestParams p, CancellationToken ct) =>
        Mutate(() =>
        {
            StartTest(_state.Committed is null ? TestTrigger.FirstRun : TestTrigger.Manual, p.Mode);
            return Task.CompletedTask;
        }, ct);

    /// <summary>A13: bypasses the queue so a long test can always be stopped; the runner restores the committed config.</summary>
    public Task CancelTestAsync(CancellationToken ct)
    {
        var cts = _testCts;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// "Sorun mu var? Başka yöntem dene" (A1): ignored while a search runs (the app shows its progress) and within
    /// <see cref="TryAnotherDebounce"/> of the last one, so a window click and a tray click cause one search and at
    /// most one mark. With an active method the runner marks it; without one it searches and marks nothing.
    /// </summary>
    public Task TryAnotherAsync(CancellationToken ct) =>
        Mutate(() =>
        {
            var now = _clock.GetUtcNow();
            if (_testing || now - _lastTryAnother < TryAnotherDebounce)
            {
                _log.LogInformation("Try another ignored (search running or double click)");
                return Task.CompletedTask;
            }

            _lastTryAnother = now;
            StartTest(TestTrigger.TryAnother, TestMode.Standard);
            return Task.CompletedTask;
        }, ct);

    /// <summary>
    /// Voice prompt answers (A3). Yes: confirmed for this network + method; a voice trial becomes the committed config.
    /// Later: no re-prompt. No: during a voice trial = "keep the previous setup" (the trial is dropped and the committed
    /// config restored); otherwise a voice search starts (<see cref="TestTrigger.VoiceNo"/>), whose winner is only a trial.
    /// </summary>
    public Task VoiceAnswerAsync(VoiceAnswerParams p, CancellationToken ct) =>
        Mutate(async () =>
        {
            if (_testing)
            {
                throw new IpcException(IpcErrors.Busy);
            }

            var isp = Isp;
            switch (p.Answer)
            {
                case VoiceAnswerKind.Yes when _trial is { } trial:
                    CommitConfig(trial);
                    SaveState(_state with { Voice = new VoiceRecord(isp, trial.CandidateId, VoiceState.Confirmed) });
                    _log.LogInformation("Voice confirmed on trial {Candidate}; committed", trial.CandidateId);
                    break;
                case VoiceAnswerKind.Yes:
                    SaveState(_state with { Voice = new VoiceRecord(isp, InEffect?.CandidateId, VoiceState.Confirmed) });
                    break;
                case VoiceAnswerKind.Later:
                    SaveState(_state with { Voice = new VoiceRecord(isp, InEffect?.CandidateId, VoiceState.Later) });
                    break;
                case VoiceAnswerKind.No when _trial is { } trial:
                    _log.LogInformation("Voice trial {Candidate} rejected; restoring the previous setup", trial.CandidateId);
                    _trial = null;
                    SaveState(_state with { Voice = new VoiceRecord(isp, _state.Committed?.CandidateId, VoiceState.NotWorking) });
                    await RestoreCommittedDnsAsync().ConfigureAwait(false);
                    await ReconcileEngineAsync().ConfigureAwait(false);
                    break;
                case VoiceAnswerKind.No:
                    SaveState(_state with { Voice = new VoiceRecord(isp, InEffect?.CandidateId, VoiceState.NotWorking) });
                    StartTest(TestTrigger.VoiceNo, TestMode.Standard);
                    break;
            }
        }, ct);

    public Task ResetMarksAsync(ResetMarksParams p, CancellationToken ct) =>
        Mutate(() =>
        {
            if (p.Scope == MarkScope.All)
            {
                _marks.Reset();
            }
            else
            {
                _marks.Reset(Isp);
            }

            return Task.CompletedTask;
        }, ct);

    // ------------------------------------------------------------------ pause

    public async Task PauseAsync(PauseParams p, CancellationToken ct)
    {
        await CancelTestAndWaitAsync(TimeSpan.FromSeconds(45)).ConfigureAwait(false);
        await Mutate(async () =>
        {
            if (_testing)
            {
                throw new IpcException(IpcErrors.Busy);
            }

            if (!_settings.Enabled)
            {
                throw new IpcException(IpcErrors.InvalidState); // off already; a pause would switch it back on by timer
            }

            var until = _clock.GetUtcNow().AddMinutes(p.Minutes);
            _pausedUntil = until;
            _pauseTimer?.Dispose();
            _pauseTimer = _clock.CreateTimer(_ => Enqueue(async () =>
            {
                if (_pausedUntil is { } u && _clock.GetUtcNow() >= u)
                {
                    await ResumeCoreAsync().ConfigureAwait(false);
                }
            }), null, TimeSpan.FromMinutes(p.Minutes), Timeout.InfiniteTimeSpan);
            _log.LogInformation("Paused until {Until}", until);
            await ReconcileEngineAsync().ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public Task ResumeAsync(CancellationToken ct) => Mutate(ResumeCoreAsync, ct);

    private async Task ResumeCoreAsync()
    {
        if (_pausedUntil is null)
        {
            return;
        }

        _pausedUntil = null;
        _pauseTimer?.Dispose();
        _pauseTimer = null;
        _log.LogInformation("Resumed");
        await ReconcileEngineAsync().ConfigureAwait(false);
        Publish();
    }

    // ------------------------------------------------------------------ running a test

    /// <summary>Starts a test on its own task. Inside the queue. A test already running makes this a no-op.</summary>
    private void StartTest(TestTrigger trigger, TestMode mode)
    {
        if (_testing)
        {
            return;
        }

        if (_toolsBlocking)
        {
            throw new IpcException(IpcErrors.InvalidState);
        }

        if (!_settings.Enabled)
        {
            // Only the owner starts a search while switched off (health checks and retries do not run): that switches on.
            SaveSettings(_settings with { Enabled = true });
            _log.LogInformation("Switched on by a new search");
        }

        if (_trial is not null)
        {
            // A new search replaces an unconfirmed voice trial: the committed config is what failures restore.
            _log.LogInformation("Voice trial {Candidate} abandoned for a new test", _trial.CandidateId);
            _trial = null;
        }

        var committed = ToCommitted(_state.Committed);
        var request = new TestRequest(trigger, mode, Isp, committed, _settings.Dns, _settings.AutoAddEnabled);
        _attentionBeforeTest = _attention;
        _attention = null;
        _retry = null;
        _pausedUntil = null;
        _pauseTimer?.Dispose();
        _pauseTimer = null;
        _restartTimer?.Dispose();
        _restartTimer = null;
        _engineGaveUp = false;
        _observeGaveUp = false;
        _restarts.Reset();
        _running = null; // the runner owns the engines until the outcome is handled
        _testRestoring = false;
        _lastChecklist = null;
        _testing = true;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        _testCts = cts;
        _log.LogInformation("Test started: {Trigger}, {Mode}, ISP {Isp}, committed {Committed}", trigger, mode, request.Isp, committed.Method?.Id ?? "(direct)");
        _testDone = Task.Run(() => RunTestAsync(request, cts), CancellationToken.None);
    }

    private CommittedConfig ToCommitted(SavedConfig? saved) => new(Resolve(saved?.CandidateId), _state.DnsEffective);

    private async Task RunTestAsync(TestRequest request, CancellationTokenSource cts)
    {
        TestOutcome outcome;
        try
        {
            outcome = await _runner.RunAsync(request, new ProgressSink(this), cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Test runner failed");
            outcome = new TestOutcome { Kind = TestOutcomeKind.Error, Committed = request.Committed, PlainReason = ex.Message };
        }

        try
        {
            await _queue.RunAsync(() => HandleOutcomeAsync(request, outcome), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Handling the test outcome failed");
        }
        finally
        {
            cts.Dispose();
        }
    }

    /// <summary>Maps the outcome onto state (A2, A13 + LEAD mapping) and persists the committed config. Inside the queue.</summary>
    private async Task HandleOutcomeAsync(TestRequest request, TestOutcome outcome)
    {
        _testing = false;
        _testRestoring = false;
        _testCts = null;
        _log.LogInformation("Test finished: {Kind} — {Reason}", outcome.Kind, outcome.PlainReason);
        var isp = request.Isp;
        var previousAttention = _attentionBeforeTest;
        _attention = null;

        // What the runner left running: the winner (trial options) or the restored committed method.
        _running = outcome.Kind switch
        {
            TestOutcomeKind.Winner when outcome.Winner is { } w => new Running(w, false, AutoAdd: false),
            _ when outcome.Restore == RestoreStatus.Restored && request.Committed.Method is { } m => new Running(m, false, _settings.AutoAddEnabled),
            _ => null,
        };

        bool voiceTest = request.Trigger == TestTrigger.VoiceNo;
        switch (outcome.Kind)
        {
            case TestOutcomeKind.Winner when voiceTest:
                _trial = new SavedConfig(outcome.Winner!.Id, outcome.Committed.Dns);
                SaveState(_state with { DnsEffective = outcome.Committed.Dns, Voice = new VoiceRecord(isp, outcome.Winner.Id, VoiceState.Unchecked) });
                break;
            case TestOutcomeKind.Winner:
                CommitConfig(new SavedConfig(outcome.Winner!.Id, outcome.Committed.Dns));
                SaveState(_state with { Voice = new VoiceRecord(isp, outcome.Winner.Id, VoiceState.Unchecked) });
                break;
            case TestOutcomeKind.NothingToFix:
                CommitConfig(new SavedConfig(null, outcome.Committed.Dns));
                SaveState(_state with { Voice = new VoiceRecord(isp, null, VoiceState.Unchecked) });
                break;
            case TestOutcomeKind.PartialOnly or TestOutcomeKind.Failed or TestOutcomeKind.AllMarked when voiceTest:
                // "If that doesn't help, restore the previous setup" (spec §10.7): the runner did; voice stays not working.
                SaveState(_state with { Voice = new VoiceRecord(isp, request.Committed.Method?.Id, VoiceState.NotWorking) });
                _attention = previousAttention;
                break;
            case TestOutcomeKind.PartialOnly when outcome.BestPartial is { } partial:
                // LEAD: the best partial result is used (Working, LastTest = PartialOnly names what still fails).
                CommitConfig(new SavedConfig(partial.Id, _state.DnsEffective));
                SaveState(_state with { Voice = new VoiceRecord(isp, partial.Id, VoiceState.Unchecked) });
                break;
            case TestOutcomeKind.PartialOnly or TestOutcomeKind.Failed:
                _attention = AttentionReason.NoneWorked;
                break;
            case TestOutcomeKind.AllMarked:
                _attention = AttentionReason.AllMarked;
                break;
            case TestOutcomeKind.Offline when request.Trigger == TestTrigger.Health:
                _attention = previousAttention; // quiet (A12)
                break;
            case TestOutcomeKind.Offline:
                _attention = AttentionReason.Offline;
                _retry = (request.Trigger, request.Mode); // "Bağlanınca tekrar deneyeceğiz" (A1, A12)
                break;
            case TestOutcomeKind.SystemDnsBroken:
                _attention = AttentionReason.SystemDnsBroken; // "Şifreli DNS'i aç": Keep setting, or encrypted DNS failed
                break;
            case TestOutcomeKind.TargetOutage:
                _attention = null; // inconclusive: keep the committed state and marks (A12)
                break;
            case TestOutcomeKind.DriverBusy:
                _attention = AttentionReason.RestartRequired;
                break;
            default: // Cancelled, Error, Busy
                _attention = previousAttention;
                break;
        }

        if (outcome.Restore == RestoreStatus.GuardBlocked)
        {
            _attention = AttentionReason.RestartRequired;
        }

        if (outcome.Kind != TestOutcomeKind.Busy)
        {
            SaveState(_state with { LastTest = new LastTestSummary(_clock.GetUtcNow(), MapOutcome(outcome.Kind), _lastChecklist) });
            WriteLastTestReport(request, outcome);
        }

        // If a DNS restore inside the runner fell back to the user's DNS, say so.
        if (_state.DnsEffective != Core.Dns.DnsChoice.Keep && _d.Dns.Ownership is null)
        {
            SaveState(_state with { DnsEffective = Core.Dns.DnsChoice.Keep });
        }

        _health.Reset();
        await ReconcileEngineAsync().ConfigureAwait(false);
        if (_applyPending)
        {
            _applyPending = false;
            await ApplyListsAsync(_lists.Revision).ConfigureAwait(false);
        }

        Publish();
    }

    /// <summary>A13: the new committed config is persisted; the one before is kept as <see cref="PersistedState.Previous"/>.</summary>
    private void CommitConfig(SavedConfig config)
    {
        var old = _state.Committed;
        var previous = old is not null && old.CandidateId != config.CandidateId ? old : _state.Previous;
        _trial = null;
        SaveState(_state with { Committed = config, Previous = previous, DnsEffective = config.Dns });
        _log.LogInformation("Committed {Candidate}, DNS {Dns}", config.CandidateId ?? "(direct)", config.Dns);
    }

    /// <summary>Puts DNS back to the committed choice after a trial that changed it.</summary>
    private async Task RestoreCommittedDnsAsync()
    {
        var committedDns = _state.Committed?.Dns ?? Core.Dns.DnsChoice.Keep;
        if (committedDns == _state.DnsEffective)
        {
            return;
        }

        await _dnsStep.RestoreAsync(committedDns, _stopping.Token).ConfigureAwait(false);
        SaveState(_state with { DnsEffective = _d.Dns.Ownership is null ? Core.Dns.DnsChoice.Keep : committedDns });
    }

    private static LastTestOutcome MapOutcome(TestOutcomeKind kind) => kind switch
    {
        TestOutcomeKind.Winner => LastTestOutcome.Winner,
        TestOutcomeKind.NothingToFix => LastTestOutcome.NothingToFix,
        TestOutcomeKind.Offline => LastTestOutcome.Offline,
        TestOutcomeKind.PartialOnly => LastTestOutcome.PartialOnly,
        TestOutcomeKind.AllMarked => LastTestOutcome.AllMarked,
        TestOutcomeKind.Cancelled => LastTestOutcome.Cancelled,
        TestOutcomeKind.SystemDnsBroken => LastTestOutcome.SystemDnsBroken,
        _ => LastTestOutcome.Failed,
    };

    private void WriteLastTestReport(TestRequest request, TestOutcome outcome)
    {
        try
        {
            var report = new
            {
                When = _clock.GetUtcNow(),
                request.Trigger,
                request.Mode,
                request.Isp,
                Committed = request.Committed.Method?.Id,
                outcome.Kind,
                outcome.PlainReason,
                Winner = outcome.Winner?.Id,
                BestPartial = outcome.BestPartial?.Id,
                outcome.MarkedCandidateId,
                outcome.DnsChanged,
                outcome.Restore,
                outcome.Guard,
                outcome.StillFailing,
                outcome.OutageTargets,
                outcome.UnverifiedLatencySites,
                Baseline = outcome.Baseline?.Summaries.Select(s => new { s.Target, s.Group, s.Kind, s.Ok, MedianMs = s.MedianLatency?.TotalMilliseconds, s.Failure }),
                Evaluations = outcome.Evaluations.Select(e => new { e.Candidate.Id, e.Failure, Latency = e.Latency?.Overall }),
            };
            Directory.CreateDirectory(_d.Paths.DataDir);
            File.WriteAllText(_d.Paths.LastTestFile, JsonSerializer.Serialize(report, JsonFile.Options));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _log.LogWarning(ex, "Could not write the test report");
        }
    }

    /// <summary>Cancels a running test and waits until its outcome was handled (outside the queue).</summary>
    private async Task CancelTestAndWaitAsync(TimeSpan timeout)
    {
        if (!_testing)
        {
            return;
        }

        await CancelTestAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await _testDone.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _log.LogWarning("Test did not stop within {Timeout}", timeout);
        }
    }

    /// <summary>Test progress → <c>TestProgress</c> events (A2: step + checklist; index/total for Details only).</summary>
    private sealed class ProgressSink(Supervisor owner) : IProgress<TestProgress>
    {
        public void Report(TestProgress value)
        {
            if (value.Step == RunnerTestStep.RestoringPrevious)
            {
                owner._testRestoring = true; // the committed method restarts with committed options (OptionsFor)
            }

            if (value.Step == RunnerTestStep.Done)
            {
                return;
            }

            var c = value.Checklist;
            var checklist = new TestChecklist(c.GetValueOrDefault(ChecklistKeys.Discord), c.GetValueOrDefault(ChecklistKeys.Roblox), c.GetValueOrDefault(ChecklistKeys.OthersFast));
            if (value.Step != RunnerTestStep.RestoringPrevious)
            {
                owner._lastChecklist = checklist; // results of the method that decided the outcome (Astra review #1)
            }

            owner._sink.PublishTestProgress(new TestProgressEvent(
                MapStep(value.Step),
                checklist,
                value.Index,
                value.Total));
        }
    }

    internal static IpcTestStep MapStep(RunnerTestStep step) => step switch
    {
        RunnerTestStep.Preparing => IpcTestStep.Preparing,
        RunnerTestStep.CheckingConnection or RunnerTestStep.CheckingSites => IpcTestStep.CheckingConnection,
        RunnerTestStep.SwitchingDns => IpcTestStep.ApplyingDns,
        RunnerTestStep.StartingMethod => IpcTestStep.StartingMethod,
        RunnerTestStep.ConnectingToDiscord or RunnerTestStep.VerifyingWinner => IpcTestStep.CheckingDiscord,
        RunnerTestStep.CheckingRoblox => IpcTestStep.CheckingRoblox,
        RunnerTestStep.MeasuringSpeed => IpcTestStep.CheckingSpeed,
        RunnerTestStep.RestoringPrevious => IpcTestStep.RestoringPrevious,
        _ => IpcTestStep.Preparing,
    };

    /// <summary>Probe suite for the enabled groups (A12); user hosts only in Full mode.</summary>
    private ProbeSuite BuildSuite(TestMode mode)
    {
        var lists = _lists;
        var groups = new HashSet<TargetGroup>();
        if (lists.Group(GroupId.Discord).Enabled)
        {
            groups.Add(TargetGroup.Discord);
        }

        if (lists.Group(GroupId.Roblox).Enabled)
        {
            groups.Add(TargetGroup.Roblox);
        }

        var userHosts = lists.Group(GroupId.Mine).Entries.Where(e => e.IsHost).Select(e => e.HostName).ToList();
        if (mode == TestMode.Full && userHosts.Count > 0)
        {
            groups.Add(TargetGroup.User);
        }

        return _d.Probes.Suite(mode, groups, userHosts);
    }

    // ------------------------------------------------------------------ health and network

    /// <summary>
    /// One health check (every 5 min and on network change, spec §10, A12). Only while a configuration is in effect and
    /// nothing else is going on; three confirmed failures start a quiet Quick test (Health trigger), unless the owner
    /// picked the method by hand.
    /// </summary>
    public async Task<HealthVerdict?> RunHealthCheckAsync(CancellationToken ct)
    {
        var status = _status;
        var dnsAttention = status is { State: MainState.NeedsAttention, Attention: AttentionReason.SystemDnsBroken };
        if (!(status.State is MainState.Working or MainState.NothingToFix || dnsAttention) || _testing || _trial is not null)
        {
            return null;
        }

        if (Interlocked.Exchange(ref _healthRunning, 1) == 1)
        {
            return null;
        }

        try
        {
            var verdict = await _health.CheckAsync(ct).ConfigureAwait(false);
            if (verdict != HealthVerdict.Healthy)
            {
                _log.LogInformation("Health: {Verdict} ({Failures} in a row)", verdict, _health.ConsecutiveFailures);
            }

            if (verdict == HealthVerdict.SystemDnsBroken)
            {
                // The network is up but lookups fail: never "network down" (that would wait forever); repair or ask.
                await _queue.RunAsync(async () =>
                {
                    await OnSystemDnsBrokenAsync().ConfigureAwait(false);
                    Publish();
                }, ct).ConfigureAwait(false);
            }
            else if (dnsAttention && verdict != HealthVerdict.NetworkDown)
            {
                // Lookups work again (the user fixed the setting): the attention is over.
                await _queue.RunAsync(() =>
                {
                    if (_attention == AttentionReason.SystemDnsBroken)
                    {
                        _attention = null;
                        Publish();
                    }

                    return Task.CompletedTask;
                }, ct).ConfigureAwait(false);
            }

            if (verdict == HealthVerdict.RunQuickTest)
            {
                await _queue.RunAsync(() =>
                {
                    if (_state.Committed is { Manual: true } pinned)
                    {
                        // The owner chose this method: it is theirs to change ("Başka yöntem dene" or Otomatik).
                        _log.LogInformation("Health: {Candidate} is failing but was picked by the owner; not replaced", pinned.CandidateId);
                        _health.Reset();
                    }
                    else if (!_testing && _status.State is MainState.Working or MainState.NothingToFix)
                    {
                        StartTest(TestTrigger.Health, TestMode.Quick);
                        Publish();
                    }

                    return Task.CompletedTask;
                }, ct).ConfigureAwait(false);
            }

            return verdict;
        }
        finally
        {
            Volatile.Write(ref _healthRunning, 0);
        }
    }

    /// <summary>Windows raises several address changes per reconnect: handle them once, after they settled.</summary>
    public static readonly TimeSpan NetworkSettleDelay = TimeSpan.FromSeconds(3);

    private int _networkChangePending;

    private void OnNetworkChanged()
    {
        if (_stopping.IsCancellationRequested || Interlocked.Exchange(ref _networkChangePending, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(NetworkSettleDelay, _clock, _stopping.Token).ConfigureAwait(false);
                Volatile.Write(ref _networkChangePending, 0);
                await OnNetworkChangedAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Network change handling failed");
            }
            finally
            {
                Volatile.Write(ref _networkChangePending, 0);
            }
        });
    }

    /// <summary>Network changed: run a scheduled retry once connectivity is back (A1/A12), re-detect the ISP, check health.</summary>
    public async Task OnNetworkChangedAsync()
    {
        if (!_d.Network.IsAvailable)
        {
            return;
        }

        await _queue.RunAsync(() =>
        {
            if (_retry is { } retry && !_testing && !_toolsBlocking && _settings.Enabled)
            {
                _log.LogInformation("Network back: retrying {Trigger}", retry.Trigger);
                _retry = null;
                StartTest(retry.Trigger, retry.Mode);
                Publish();
            }

            return Task.CompletedTask;
        }, _stopping.Token).ConfigureAwait(false);

        var isp = await _d.DetectIsp(_stopping.Token).ConfigureAwait(false);
        await _queue.RunAsync(() =>
        {
            if (isp != IspIdUnknown || _ispDetected == IspIdUnknown)
            {
                _ispDetected = isp;
            }

            Publish();
            return Task.CompletedTask;
        }, _stopping.Token).ConfigureAwait(false);

        await RunHealthCheckAsync(_stopping.Token).ConfigureAwait(false);
    }

    private const Core.Isp.IspId IspIdUnknown = Core.Isp.IspId.Unknown;
}
