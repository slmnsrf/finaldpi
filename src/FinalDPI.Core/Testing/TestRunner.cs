using FinalDPI.Core.Dns;
using FinalDPI.Core.Engines;
using FinalDPI.Core.Presets;
using FinalDPI.Core.Probing;

namespace FinalDPI.Core.Testing;

/// <summary>
/// "Find the best setup" (spec §10) with the amendments' safe-switch rules (A1, A3, A9, A11–A14).
/// </summary>
/// <remarks>
/// <para><b>Algorithm.</b> Stop every engine → baseline suite (no engine) → connectivity gate (offline → restore committed,
/// <see cref="TestOutcomeKind.Offline"/>; failing at the name lookup while well-known IPs answer → the system DNS is broken:
/// Automatic setting → encrypted DNS through <see cref="IDnsStep"/> and a new baseline, otherwise
/// <see cref="TestOutcomeKind.SystemDnsBroken"/>) → DNS step (Automatic setting + redirected answers → <see cref="IDnsStep"/>, then a
/// new baseline) → every enabled target OK and trigger not TryAnother/VoiceNo → <see cref="TestOutcomeKind.NothingToFix"/>
/// (engine stays off) → candidates in <see cref="CandidateOrderer"/> order, skipping marked ones and the current method on
/// TryAnother/VoiceNo. Per candidate: guard → start → readiness (<see cref="EngineReadiness"/>) → suite → gate → targets →
/// interleaved latency comparison against the engine-off state (<see cref="LatencyComparison"/>, A9). Standard/Quick stop at the
/// first pass with the winner running; Full tests all, then re-activates and re-verifies the best (A13). A candidate that breaks
/// the gate triggers an engine-off re-check: if the network itself is gone the run ends as Offline.</para>
///
/// <para><b>Committed vs trial (A13).</b> The runner never persists anything except marks. Unless the run ends with a new
/// configuration (Winner, NothingToFix), it restores <see cref="TestRequest.Committed"/>: engines stopped, DNS put back if the run
/// touched it, the committed engine restarted after the WinDivert guard. Restore runs with its own timeout and ignores the
/// caller's token, so cancel, crash (exception) and failed searches all end with the committed config in effect.</para>
///
/// <para><b>Marks (A1, A12).</b> On TryAnother with an active method, that method is excluded from the search at once but written to
/// the <see cref="MarkStore"/> only when the search concludes with Winner, PartialOnly, Failed or AllMarked — never on Offline,
/// TargetOutage, Cancelled, DriverBusy or Error, where the evidence says nothing about the method.</para>
///
/// <para><b>One run at a time.</b> A <see cref="RunAsync"/> call while a run is active returns
/// <see cref="TestOutcomeKind.Busy"/> immediately and does nothing, so a window click and a tray click in quick succession cause at
/// most one search and one mark. Debouncing beyond that, and showing the running search instead, is the service's job.</para>
///
/// <para><b>Engines.</b> <c>engines(kind)</c> must return the service's single engine instance for that kind (the same instance on
/// every call): the runner stops "the current engine" by stopping both kinds.</para>
/// </remarks>
public sealed class TestRunner
{
    public static readonly TimeSpan DefaultRestoreTimeout = TimeSpan.FromSeconds(30);

    private readonly Func<EngineKind, IEngine> _engines;
    private readonly Func<TestMode, ProbeSuite> _suites;
    private readonly WinDivertGuard _guard;
    private readonly MarkStore _marks;
    private readonly IReadOnlyList<Candidate> _candidates;
    private readonly IDnsStep? _dns;
    private readonly IpReachability? _ip;
    private readonly TimeProvider _clock;
    private readonly TestRunnerOptions _options;
    private int _running;

    /// <param name="engines">The service's engine per kind (same instance every call).</param>
    /// <param name="suites">Builds the probe suite for the enabled groups; user entries only for <see cref="TestMode.Full"/>.</param>
    /// <param name="guard">WinDivert stop confirmation before every engine start.</param>
    /// <param name="marks">Per-network "not working for me" marks.</param>
    /// <param name="candidates">Usually <see cref="PresetCatalog.All"/>; QUIC blockers are ignored defensively.</param>
    /// <param name="dns">DNS step for the Automatic policy; null = never change DNS.</param>
    /// <param name="clock">Time source for readiness windows; <see cref="TimeProvider.System"/> by default.</param>
    /// <param name="ipReachability">DNS-free reachability check that tells a broken system DNS from an offline network; null = never.</param>
    public TestRunner(
        Func<EngineKind, IEngine> engines,
        Func<TestMode, ProbeSuite> suites,
        WinDivertGuard guard,
        MarkStore marks,
        IReadOnlyList<Candidate> candidates,
        IDnsStep? dns = null,
        TimeProvider? clock = null,
        TestRunnerOptions? options = null,
        IpReachability? ipReachability = null)
    {
        _engines = engines ?? throw new ArgumentNullException(nameof(engines));
        _suites = suites ?? throw new ArgumentNullException(nameof(suites));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _marks = marks ?? throw new ArgumentNullException(nameof(marks));
        _candidates = candidates ?? throw new ArgumentNullException(nameof(candidates));
        _dns = dns;
        _ip = ipReachability;
        _clock = clock ?? TimeProvider.System;
        _options = options ?? new TestRunnerOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.SuiteRepeats, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.LatencyRuns, 1);
    }

    /// <summary>True while a run is in progress.</summary>
    public bool IsRunning => Volatile.Read(ref _running) == 1;

    /// <summary>
    /// Runs one test. Never throws for network, engine or cancellation problems: every ending is a <see cref="TestOutcome"/>.
    /// Cancelling <paramref name="ct"/> interrupts promptly, restores the committed config and returns
    /// <see cref="TestOutcomeKind.Cancelled"/>.
    /// </summary>
    public async Task<TestOutcome> RunAsync(TestRequest request, IProgress<TestProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Committed.Dns == DnsChoice.Automatic)
            throw new ArgumentException("Committed DNS must be the effective choice, not Automatic.", nameof(request));
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return new TestOutcome
            {
                Kind = TestOutcomeKind.Busy,
                Committed = request.Committed,
                PlainReason = "A test is already running.",
            };
        }

        try
        {
            return await new Run(this, request, progress, ct).ExecuteAsync().ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private sealed class DriverBusyException(GuardResult result) : Exception($"WinDivert driver not stopped: {result}.")
    {
        public GuardResult Result { get; } = result;
    }

    /// <summary>The candidate's engine went away during the latency runs.</summary>
    private sealed class CandidateLostException(CandidateFailure failure) : Exception(failure.ToString())
    {
        public CandidateFailure Failure { get; } = failure;
    }

    /// <summary>State of one run.</summary>
    private sealed class Run
    {
        private readonly TestRunner _r;
        private readonly TestRequest _req;
        private readonly IProgress<TestProgress>? _progress;
        private readonly CancellationToken _ct;
        private readonly List<CandidateEvaluation> _evaluations = [];
        private readonly Dictionary<string, bool?> _checklist = new(StringComparer.Ordinal);

        private ProbeSuite _suite = null!;
        private SuiteReport? _baseline;
        private DnsChoice _dnsNow;
        private bool _dnsTouched;
        private int _index;
        private int _total;
        private string? _candidateId;
        private GuardResult? _lastRestoreGuard;

        public Run(TestRunner r, TestRequest req, IProgress<TestProgress>? progress, CancellationToken ct)
        {
            _r = r;
            _req = req;
            _progress = progress;
            _ct = ct;
            _dnsNow = req.Committed.Dns;
        }

        private Candidate? Current => _req.Committed.Method;

        private bool MarkCurrent => _req.Trigger == TestTrigger.TryAnother && Current is not null;

        public async Task<TestOutcome> ExecuteAsync()
        {
            try
            {
                return await SearchAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_ct.IsCancellationRequested)
            {
                return await EndRestoredAsync(TestOutcomeKind.Cancelled, "Cancelled; the previous setup was restored.").ConfigureAwait(false);
            }
            catch (DriverBusyException ex)
            {
                return await EndRestoredAsync(TestOutcomeKind.DriverBusy, ex.Message, guard: ex.Result).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return await EndRestoredAsync(TestOutcomeKind.Error, $"{ex.GetType().Name}: {ex.Message}").ConfigureAwait(false);
            }
        }

        private async Task<TestOutcome> SearchAsync()
        {
            _suite = _r._suites(_req.Mode);
            ResetChecklist();
            Report(TestStep.Preparing);

            // Stop the old engine: the baseline is measured with no engine at all.
            await StopAllAsync(_ct).ConfigureAwait(false);

            Report(TestStep.CheckingConnection);
            _baseline = await _suite.RunAsync(_r._options.SuiteRepeats, _ct).ConfigureAwait(false);
            switch (await ConnectivityGate.ClassifyAsync(_baseline, _r._ip, _ct).ConfigureAwait(false))
            {
                case NetworkCondition.Offline:
                    return await EndRestoredAsync(TestOutcomeKind.Offline, "Ordinary sites fail too: the network is down or behind a captive portal.").ConfigureAwait(false);
                case NetworkCondition.SystemDnsBroken:
                    if (!MayChangeDns)
                    {
                        return await EndRestoredAsync(
                            TestOutcomeKind.SystemDnsBroken,
                            "Sites fail at the name lookup while the internet is reachable: this computer's DNS setting is broken. The DNS setting does not let FinalDPI change it.").ConfigureAwait(false);
                    }

                    var switched = await SwitchDnsAndRebaselineAsync().ConfigureAwait(false);
                    if (switched != DnsSwitch.Online)
                    {
                        return switched == DnsSwitch.NotApplied
                            ? await EndRestoredAsync(
                                TestOutcomeKind.SystemDnsBroken,
                                "This computer's DNS setting is broken and encrypted DNS could not be turned on; DNS was left as it was.").ConfigureAwait(false)
                            : await EndRestoredAsync(
                                TestOutcomeKind.Offline,
                                "This computer's DNS setting looked broken, but ordinary sites still failed with encrypted DNS: the network is down.").ConfigureAwait(false);
                    }

                    break;
            }

            await DnsStepAsync().ConfigureAwait(false);
            UpdateChecklist(_baseline, latency: null);

            bool tryingOther = _req.Trigger is TestTrigger.TryAnother or TestTrigger.VoiceNo;
            if (!tryingOther && Scorer.TargetsPass(_baseline))
            {
                var direct = CommittedConfig.Direct(_dnsNow);
                return End(new TestOutcome
                {
                    Kind = TestOutcomeKind.NothingToFix,
                    Committed = direct,
                    CommittedChanged = direct != _req.Committed,
                    DnsChanged = _dnsNow != _req.Committed.Dns,
                    RecommendObserveOnly = _req.AutoAdd,
                    Baseline = _baseline,
                    PlainReason = "Every enabled target works without a method.",
                });
            }

            var pool = _r._candidates.Where(c => !c.BlocksQuicGlobally).ToList();
            var excluded = _r._marks.Get(_req.Isp);
            if (tryingOther && Current is not null)
                excluded.Add(Current.Id);
            var order = CandidateOrderer.Order(pool, _req.Isp, excluded, _req.Mode, _req.NeedVoice);
            _total = order.Count;

            if (order.Count == 0)
            {
                bool anyAtAll = CandidateOrderer.Order(pool, _req.Isp, new HashSet<string>(), _req.Mode, _req.NeedVoice).Count > 0;
                return await EndRestoredAsync(
                    anyAtAll ? TestOutcomeKind.AllMarked : TestOutcomeKind.Failed,
                    anyAtAll ? "Every method was already marked as not working on this network." : "There are no methods to try.",
                    markEligible: true).ConfigureAwait(false);
            }

            for (int i = 0; i < order.Count; i++)
            {
                _index = i + 1;
                var eval = await EvaluateAsync(order[i]).ConfigureAwait(false);
                _evaluations.Add(eval);

                if (eval.Failure == CandidateFailure.GateFailed && !await StillOnlineAsync().ConfigureAwait(false))
                    return await EndRestoredAsync(TestOutcomeKind.Offline, "The network went down during the test.").ConfigureAwait(false);

                if (eval.Passes && _req.Mode != TestMode.Full)
                    return Win(eval, eval.Report!);
            }

            if (_req.Mode == TestMode.Full)
            {
                foreach (var best in Scorer.Rank(_evaluations.Where(e => e.Passes)))
                {
                    var verified = await ReverifyAsync(best.Candidate).ConfigureAwait(false);
                    if (verified is not null)
                        return Win(best, verified);
                }
            }

            return await NoWinnerAsync().ConfigureAwait(false);
        }

        // ---- DNS step (A14) ----

        /// <summary>The Automatic setting lets the runner switch DNS, and the user's own DNS is in effect.</summary>
        private bool MayChangeDns => _req.DnsSetting == DnsChoice.Automatic && _r._dns is not null && _dnsNow == DnsChoice.Keep;

        private async Task DnsStepAsync()
        {
            if (!MayChangeDns)
                return;
            if (!Scorer.HasDnsBlocking(_baseline!))
                return; // a slow lookup for a site that still connects is not blocking evidence

            await SwitchDnsAndRebaselineAsync().ConfigureAwait(false);
        }

        private enum DnsSwitch
        {
            /// <summary>The DNS step did not change anything (the resolver failed; adapters untouched).</summary>
            NotApplied,

            /// <summary>Switched, and the gate passes: <see cref="_baseline"/> is the new baseline.</summary>
            Online,

            /// <summary>Switched, but the gate still failed: DNS was put back.</summary>
            StillOffline,
        }

        /// <summary>
        /// Applies the Automatic choice and re-runs the baseline under it. When the gate fails under the new DNS it is put back
        /// (DnsManager never restores a loopback resolver that no longer answers: DHCP instead) and the old baseline stays.
        /// </summary>
        private async Task<DnsSwitch> SwitchDnsAndRebaselineAsync()
        {
            Report(TestStep.SwitchingDns);
            _dnsTouched = true;
            var now = await _r._dns!.ApplyAutomaticAsync(_dnsNow, _ct).ConfigureAwait(false);
            if (now == _dnsNow)
            {
                _dnsTouched = false;
                return DnsSwitch.NotApplied;
            }

            _dnsNow = now;
            Report(TestStep.CheckingConnection);
            var rebaseline = await _suite.RunAsync(_r._options.SuiteRepeats, _ct).ConfigureAwait(false);
            if (ConnectivityGate.IsOnline(rebaseline))
            {
                _baseline = rebaseline;
                return DnsSwitch.Online;
            }

            // The new DNS made things worse: put it back and continue with the original baseline.
            await _r._dns.RestoreAsync(_req.Committed.Dns, _ct).ConfigureAwait(false);
            _dnsNow = _req.Committed.Dns;
            _dnsTouched = false;
            return DnsSwitch.StillOffline;
        }

        // ---- Candidates ----

        private async Task<CandidateEvaluation> EvaluateAsync(Candidate c)
        {
            _candidateId = c.Id;
            ResetChecklist();
            Report(TestStep.StartingMethod);

            var start = await StartCandidateAsync(c, _ct).ConfigureAwait(false);
            if (start != CandidateFailure.None)
                return new CandidateEvaluation(c, start, null, null);

            Report(FirstCheckStep());
            var report = await _suite.RunAsync(_r._options.SuiteRepeats, _ct).ConfigureAwait(false);
            if (!ConnectivityGate.IsOnline(report))
            {
                UpdateChecklist(report, latency: null);
                _checklist[ChecklistKeys.OthersFast] = false;
                Report(FirstCheckStep());
                return new CandidateEvaluation(c, CandidateFailure.GateFailed, report, null);
            }

            UpdateChecklist(report, latency: null);
            Report(FirstCheckStep());
            if (!Scorer.TargetsPass(report))
                return new CandidateEvaluation(c, CandidateFailure.TargetsFailed, report, null);

            Report(TestStep.MeasuringSpeed);
            LatencyReport latency;
            try
            {
                latency = await MeasureLatencyAsync(c).ConfigureAwait(false);
            }
            catch (CandidateLostException ex)
            {
                return new CandidateEvaluation(c, ex.Failure, report, null);
            }

            UpdateChecklist(report, latency);
            Report(TestStep.MeasuringSpeed);
            var failure = latency.Overall == LatencyVerdict.Fail ? CandidateFailure.TooSlow : CandidateFailure.None;
            return new CandidateEvaluation(c, failure, report, latency);
        }

        /// <summary>A9: B, C, B, C, … with the engine off for B and on for C; leaves the candidate running.</summary>
        private Task<LatencyReport> MeasureLatencyAsync(Candidate c)
        {
            var popular = _suite.PopularOnly();
            var targets = popular.Active.Select(p => p.Probe.Target).ToList();
            var engine = _r._engines(c.Engine);
            return LatencyComparison.RunAsync(
                async ct =>
                {
                    await StopAllAsync(ct).ConfigureAwait(false);
                    return await popular.RunAsync(1, ct).ConfigureAwait(false);
                },
                async ct =>
                {
                    if (!engine.IsRunning)
                    {
                        var start = await StartCandidateAsync(c, ct).ConfigureAwait(false);
                        if (start != CandidateFailure.None)
                            throw new CandidateLostException(start);
                    }

                    return await popular.RunAsync(1, ct).ConfigureAwait(false);
                },
                targets,
                _r._options.LatencyRuns,
                _ct);
        }

        /// <summary>Full mode (A13): start the chosen candidate again and confirm it still passes.</summary>
        private async Task<SuiteReport?> ReverifyAsync(Candidate c)
        {
            _candidateId = c.Id;
            _index = _evaluations.FindIndex(e => e.Candidate == c) + 1;
            ResetChecklist();
            Report(TestStep.VerifyingWinner);
            if (await StartCandidateAsync(c, _ct).ConfigureAwait(false) != CandidateFailure.None)
                return null;
            var report = await _suite.RunAsync(_r._options.SuiteRepeats, _ct).ConfigureAwait(false);
            UpdateChecklist(report, _evaluations.First(e => e.Candidate == c).Latency);
            Report(TestStep.VerifyingWinner);
            return ConnectivityGate.IsOnline(report) && Scorer.TargetsPass(report) ? report : null;
        }

        /// <summary>Stop all → guard → start → readiness. Returns the failure, or None when ready.</summary>
        private async Task<CandidateFailure> StartCandidateAsync(Candidate c, CancellationToken ct)
        {
            await StopAllAsync(ct).ConfigureAwait(false);
            var guard = await _r._guard.EnsureStoppedAsync(ct).ConfigureAwait(false);
            if (guard != GuardResult.Ready)
                throw new DriverBusyException(guard);
            ct.ThrowIfCancellationRequested();

            var engine = _r._engines(c.Engine);
            var strategy = _r._options.Readiness?.Invoke(c.Engine) ?? EngineReadiness.For(c.Engine);
            using var wait = strategy.Begin(engine, _r._clock);
            try
            {
                await engine.StartAsync(c, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return CandidateFailure.StartFailed;
            }

            var ready = await wait.WaitAsync(ct).ConfigureAwait(false);
            if (ready == ReadinessResult.Ready)
                return CandidateFailure.None;

            await engine.StopAsync(ct).ConfigureAwait(false);
            return ready == ReadinessResult.NoAck ? CandidateFailure.NoAck : CandidateFailure.Exited;
        }

        /// <summary>After a candidate broke the gate: is the network itself still up (engine off)?</summary>
        private async Task<bool> StillOnlineAsync()
        {
            await StopAllAsync(_ct).ConfigureAwait(false);
            Report(TestStep.CheckingConnection);
            var check = await _suite.PopularOnly().RunAsync(_r._options.SuiteRepeats, _ct).ConfigureAwait(false);
            return ConnectivityGate.IsOnline(check);
        }

        private async Task StopAllAsync(CancellationToken ct)
        {
            foreach (var kind in Enum.GetValues<EngineKind>())
                await _r._engines(kind).StopAsync(ct).ConfigureAwait(false);
        }

        // ---- Endings ----

        private TestOutcome Win(CandidateEvaluation eval, SuiteReport report)
        {
            var committed = new CommittedConfig(eval.Candidate, _dnsNow);
            var marked = ApplyMark();
            UpdateChecklist(report, eval.Latency);
            return End(new TestOutcome
            {
                Kind = TestOutcomeKind.Winner,
                Committed = committed,
                CommittedChanged = committed != _req.Committed,
                Winner = eval.Candidate,
                Baseline = _baseline,
                Report = report,
                Latency = eval.Latency,
                UnverifiedLatencySites = Unverified(eval.Latency),
                MarkedCandidateId = marked,
                DnsChanged = _dnsNow != _req.Committed.Dns,
                Evaluations = _evaluations.ToList(),
                PlainReason = _req.NeedVoice
                    ? $"{eval.Candidate.Id} passed; voice must be confirmed before it replaces the previous setup."
                    : $"{eval.Candidate.Id} passed every check.",
            });
        }

        private async Task<TestOutcome> NoWinnerAsync()
        {
            var partial = Scorer.Rank(_evaluations.Where(e => Scorer.IsPartial(e, _baseline!))).FirstOrDefault();
            var outage = OutageTargets();
            var stillFailing = Scorer.FailingGroups(partial?.Report ?? _baseline!);
            string voice = _req.NeedVoice ? " No voice method helped." : "";

            if (outage.Count > 0)
            {
                return await EndRestoredAsync(
                    TestOutcomeKind.TargetOutage,
                    $"{string.Join(", ", outage)} failed the same way with and without every method: likely an outage, not blocking.{voice} The previous setup was kept.",
                    partial: partial, outage: outage, stillFailing: stillFailing).ConfigureAwait(false);
            }

            return await EndRestoredAsync(
                partial is null ? TestOutcomeKind.Failed : TestOutcomeKind.PartialOnly,
                (partial is null ? "No method fixed the connection." : $"{partial.Candidate.Id} fixed part of it; {string.Join(", ", stillFailing)} still fails.")
                    + voice + " The previous setup was restored.",
                markEligible: true, partial: partial, stillFailing: stillFailing).ConfigureAwait(false);
        }

        /// <summary>
        /// A12: required reachability targets that failed in the baseline and, with the same failure code, under every candidate
        /// that produced a report. A TLS reset is the DPI signature, never an outage.
        /// </summary>
        private List<string> OutageTargets()
        {
            var tested = _evaluations.Where(e => e.Report is not null && e.Failure != CandidateFailure.GateFailed).ToList();
            if (tested.Count == 0)
                return [];
            return _baseline!.Summaries
                .Where(s => Scorer.IsRequired(s.Group) && s.Kind == ProbeKind.Reachability && !s.Ok
                            && s.Failure is not null && s.Failure != ProbeFailures.TlsReset)
                .Where(s => tested.All(e => e.Report!.Summary(s.Target) is { Ok: false } t && t.Failure == s.Failure))
                .Select(s => s.Target)
                .ToList();
        }

        private async Task<TestOutcome> EndRestoredAsync(
            TestOutcomeKind kind,
            string reason,
            bool markEligible = false,
            GuardResult? guard = null,
            CandidateEvaluation? partial = null,
            IReadOnlyList<string>? outage = null,
            IReadOnlyList<TargetGroup>? stillFailing = null)
        {
            var restore = await RestoreAsync().ConfigureAwait(false);
            var marked = markEligible ? ApplyMark() : null;
            return End(new TestOutcome
            {
                Kind = kind,
                Committed = _req.Committed,
                CommittedChanged = false,
                BestPartial = partial?.Candidate,
                Baseline = _baseline,
                Report = partial?.Report,
                MarkedCandidateId = marked,
                RecommendObserveOnly = _req.AutoAdd && _req.Committed.Method is null,
                Restore = restore,
                Guard = guard ?? (restore == RestoreStatus.GuardBlocked ? _lastRestoreGuard : null),
                OutageTargets = outage ?? [],
                StillFailing = stillFailing ?? [],
                Evaluations = _evaluations.ToList(),
                PlainReason = reason,
            });
        }



        /// <summary>Puts the committed config back. Uses its own timeout, never the caller's (possibly cancelled) token.</summary>
        private async Task<RestoreStatus> RestoreAsync()
        {
            Report(TestStep.RestoringPrevious);
            using var cts = new CancellationTokenSource(_r._options.RestoreTimeout ?? DefaultRestoreTimeout);
            var ct = cts.Token;
            bool ok = true;
            try
            {
                await StopAllAsync(ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                ok = false;
            }

            if (_dnsTouched && _r._dns is not null)
            {
                try
                {
                    await _r._dns.RestoreAsync(_req.Committed.Dns, ct).ConfigureAwait(false);
                    _dnsNow = _req.Committed.Dns;
                    _dnsTouched = false;
                }
                catch (Exception)
                {
                    ok = false;
                }
            }

            if (Current is { } method)
            {
                try
                {
                    var guard = await _r._guard.EnsureStoppedAsync(ct).ConfigureAwait(false);
                    if (guard != GuardResult.Ready)
                    {
                        _lastRestoreGuard = guard;
                        return RestoreStatus.GuardBlocked;
                    }

                    await _r._engines(method.Engine).StartAsync(method, ct).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    return RestoreStatus.Failed;
                }
            }

            return ok ? RestoreStatus.Restored : RestoreStatus.Failed;
        }

        private string? ApplyMark()
        {
            if (!MarkCurrent)
                return null;
            _r._marks.Mark(_req.Isp, Current!.Id);
            return Current.Id;
        }

        private TestOutcome End(TestOutcome outcome)
        {
            Report(TestStep.Done);
            return outcome;
        }

        private static IReadOnlyList<string> Unverified(LatencyReport? latency)
            => latency?.Sites.Where(s => s.Verdict == LatencyVerdict.Unverified).Select(s => s.Target).ToList() ?? [];

        // ---- Progress ----

        private TestStep FirstCheckStep()
            => _suite.EnabledGroups.Contains(TargetGroup.Discord) ? TestStep.ConnectingToDiscord
                : _suite.EnabledGroups.Contains(TargetGroup.Roblox) ? TestStep.CheckingRoblox
                : TestStep.CheckingSites;

        private void ResetChecklist()
        {
            _checklist.Clear();
            if (_suite.EnabledGroups.Contains(TargetGroup.Discord))
                _checklist[ChecklistKeys.Discord] = null;
            if (_suite.EnabledGroups.Contains(TargetGroup.Roblox))
                _checklist[ChecklistKeys.Roblox] = null;
            _checklist[ChecklistKeys.OthersFast] = null;
        }

        private void UpdateChecklist(SuiteReport report, LatencyReport? latency)
        {
            foreach (var (group, key) in new[] { (TargetGroup.Discord, ChecklistKeys.Discord), (TargetGroup.Roblox, ChecklistKeys.Roblox) })
            {
                if (_checklist.ContainsKey(key))
                    _checklist[key] = !Scorer.FailingGroups(report).Contains(group);
            }

            if (latency is not null)
                _checklist[ChecklistKeys.OthersFast] = latency.Overall != LatencyVerdict.Fail;
        }

        private void Report(TestStep step)
        {
            bool inCandidate = step is TestStep.StartingMethod or TestStep.ConnectingToDiscord or TestStep.CheckingRoblox
                or TestStep.CheckingSites or TestStep.MeasuringSpeed or TestStep.VerifyingWinner;
            _progress?.Report(new TestProgress(
                step,
                inCandidate ? _index : 0,
                _total,
                inCandidate ? _candidateId : null,
                new Dictionary<string, bool?>(_checklist, StringComparer.Ordinal)));
        }
    }
}
