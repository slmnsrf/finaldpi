using FinalDPI.Core.Engines;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Lists;
using FinalDPI.Core.Presets;
using FinalDPI.Core.State;
using FinalDPI.Core.Testing;
using FinalDPI.Service.Ipc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FinalDPI.Service;

/// <summary>
/// The service's brain (spec §7–§13, plan Task 17, amendments A1–A20): owns the engines, lists, tests, DNS, health and the
/// other-tools handover, and answers the pipe (<see cref="IPipeHandler"/>).
/// </summary>
/// <remarks>
/// <para><b>One queue.</b> Every mutation runs as a work item on <see cref="CommandQueue"/>, one at a time, in arrival
/// order. Long work that must not block it runs outside and re-enters through the queue: an auto-test runs on its own
/// task and its outcome is handled as a queue item; fork list acknowledgements are awaited off-queue.
/// <see cref="CancelTestAsync"/> bypasses the queue (A13). Engine events arrive on thread-pool threads and are turned into
/// queue items.</para>
///
/// <para><b>State.</b> The main state is derived, never stored: Testing while a test runs, else Paused while paused,
/// else NeedsAttention when an attention reason is set, else from the committed configuration — none: FirstRun; a method
/// (or a voice trial): Working; direct: NothingToFix. Every change publishes a <see cref="ServiceStatus"/>.</para>
///
/// <para><b>Engines.</b> The supervisor computes the desired engine (committed or trial method; the observe-only fork when
/// no method is needed and auto-add is on, A11/A20; nothing while testing, paused, blocked by other tools or after giving
/// up) and reconciles: stop all → WinDivert guard → start → readiness. Unexpected exits restart with back-off; three in
/// five minutes give up and restore the previous committed configuration (spec §13, A13).</para>
/// </remarks>
public sealed partial class Supervisor : IPipeHandler, IHostedService, IAsyncDisposable
{
    /// <summary>The fork in observe-only mode (A11): no packet modification, auto-add detection only.</summary>
    public static readonly Candidate ObserveCandidate =
        new("gd-observe", EngineKind.GoodbyeDpi, [], [], BlocksQuicGlobally: false, HasVoiceProfile: false, Complexity: 0, Verified: true);

    /// <summary>A second "Başka yöntem dene" within this window is a double click (window + tray, A1).</summary>
    public static readonly TimeSpan TryAnotherDebounce = TimeSpan.FromSeconds(3);

    private readonly SupervisorDeps _d;
    private readonly ILogger _log;
    private readonly TimeProvider _clock;
    private readonly CommandQueue _queue = new();
    private readonly SettingsStore _store;
    private readonly ListStore _listStore;
    private readonly GenerationWriter _writer;
    private readonly MarkStore _marks;
    private readonly WinDivertGuard _guard;
    private readonly OtherToolsCoordinator _tools;
    private readonly TestRunner _runner;
    private readonly HealthMonitor _health;
    private readonly AutoAddWatcher _autoAdd;
    private readonly RestartPolicy _restarts;
    private readonly ServiceDnsStep _dnsStep;
    private readonly Dictionary<string, Candidate> _catalog;
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource _booted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _coreBooted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Task> _background = [];

    private IPipeEventSink _sink = NullEventSink.Instance;
    private volatile AppSettings _settings = AppSettings.Default;
    private volatile PersistedState _state = PersistedState.Default;
    private volatile ListState _lists = ListState.Default;
    private volatile ServiceStatus _status;
    private IspId _ispDetected = IspId.Unknown;
    private AttentionReason? _attention;
    private bool _toolsBlocking;
    private DateTimeOffset? _pausedUntil;
    private ITimer? _pauseTimer;
    private ITimer? _restartTimer;
    private SavedConfig? _trial;
    private Running? _running;
    private bool _engineGaveUp;
    private bool _observeGaveUp;

    private Task<IspId>? _ispDetection;

    public Supervisor(SupervisorDeps deps)
    {
        _d = deps ?? throw new ArgumentNullException(nameof(deps));
        _log = deps.Logger;
        _clock = deps.Clock;
        Directory.CreateDirectory(deps.Paths.DataDir);
        _store = new SettingsStore(deps.Paths.DataDir);
        _listStore = new ListStore(deps.Paths.DataDir, _clock);
        _writer = new GenerationWriter(deps.Paths.ListsDir);
        _marks = new MarkStore(deps.Paths.DataDir);
        _guard = new WinDivertGuard(deps.Services, _clock, deps.GuardTimeout, isOwnDriver: deps.IsOwnDriver, consumersRunning: deps.WinDivertConsumersRunning);
        _tools = new OtherToolsCoordinator(
            new OtherToolsDetector(deps.Services, _guard, _clock), deps.Services, _guard, deps.Dns, deps.DnsAdapters, deps.Paths.DataDir, _clock, _log);
        _dnsStep = new ServiceDnsStep(deps.Dns, () => _settings.DnsCustom);
        _catalog = deps.Candidates.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var ip = deps.Probes.IpReachabilityCheck();
        _runner = new TestRunner(deps.Engines, BuildSuite, _guard, _marks, deps.Candidates, _dnsStep, _clock, deps.RunnerOptions, ip);
        _health = new HealthMonitor(deps.Probes.Health, () => BuildSuite(TestMode.Quick), ip);
        _autoAdd = new AutoAddWatcher(FlushAutoAddedAsync, _clock, deps.AutoAddWindow);
        _autoAdd.FlushFailed += ex => _log.LogError(ex, "Auto-add flush failed");
        _restarts = new RestartPolicy(_clock);
        _status = BuildStatus();

        foreach (var kind in Enum.GetValues<EngineKind>())
        {
            var k = kind;
            deps.Engines(kind).Event += e => OnEngineEvent(k, e);
        }

        deps.Network.Changed += OnNetworkChanged;
    }

    /// <summary>Completes when boot (settings, lists, DNS, engine, ISP) has finished.</summary>
    public Task Booted => _booted.Task;

    /// <summary>The last published status.</summary>
    public ServiceStatus Status => _status;

    /// <summary>Lists as they stand (immutable snapshot).</summary>
    public ListState Lists => _lists;

    /// <summary>Persisted decisions as they stand.</summary>
    public PersistedState State => _state;

    public AppSettings Settings => _settings;

    /// <summary>Highest list generation written so far.</summary>
    public int LastGeneration { get; private set; }

    /// <summary>The auto-add batcher (exposed for tests and the Zapret2 file watch).</summary>
    public AutoAddWatcher AutoAdd => _autoAdd;

    /// <summary>The health judge (exposed for tests).</summary>
    public HealthMonitor Health => _health;

    /// <summary>Connects the pipe server's event sink (they reference each other).</summary>
    public void AttachSink(IPipeEventSink sink) => _sink = sink ?? NullEventSink.Instance;

    // ------------------------------------------------------------------ hosting

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = Task.Run(BootAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_stopping.IsCancellationRequested)
        {
            return;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        await CancelTestAndWaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        try
        {
            await _queue.RunAsync(async () =>
            {
                _pauseTimer?.Dispose();
                _restartTimer?.Dispose();
                _autoAdd.Dispose();
                await StopAllEnginesAsync().ConfigureAwait(false);
                _running = null;

                // Never leave adapters on a loopback resolver that dies with the service; boot re-applies DnsEffective.
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await _d.Dns.RestoreAsync(cts.Token).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogError(ex, "Shutdown failed");
        }

        try
        {
            await Task.WhenAll(_background).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _queue.Dispose();
        _stopping.Dispose();
    }

    /// <summary>Loads state, checks for other tools, restores DNS and the committed engine, detects the ISP.</summary>
    public async Task BootAsync()
    {
        try
        {
            try
            {
                await _queue.RunAsync(BootCoreAsync, _stopping.Token).ConfigureAwait(false);
            }
            finally
            {
                _coreBooted.TrySetResult();
            }

            _ispDetection = _d.DetectIsp(_stopping.Token);
            var isp = await _ispDetection.ConfigureAwait(false);
            await _queue.RunAsync(() =>
            {
                _ispDetected = isp;
                Publish();
                return Task.CompletedTask;
            }, _stopping.Token).ConfigureAwait(false);

            if (_d.BackgroundLoops)
            {
                StartBackgroundLoops();
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log.LogCritical(ex, "Boot failed");
        }
        finally
        {
            _booted.TrySetResult();
        }
    }

    private async Task BootCoreAsync()
    {
        _settings = _store.LoadSettings();
        _state = _store.LoadState();
        if (_store.LastError is { } err)
        {
            _log.LogWarning("Settings/state reset to defaults: {Error}", err);
        }

        _lists = LoadLists();
        if (_state.Committed is { CandidateId: { } id } && Resolve(id) is null)
        {
            // The method no longer exists (preset catalog changed in an update): start over honestly.
            _log.LogWarning("Committed method {Candidate} is not in the catalog any more; back to first run", id);
            SaveState(_state with { Committed = null, Previous = null });
        }

        _log.LogInformation("Boot: committed {Committed}, DNS {Dns}, lists revision {Revision}",
            _state.Committed?.CandidateId ?? (_state.Committed is null ? "(none)" : "(direct)"), _state.DnsEffective, _lists.Revision);

        // A16: never start an engine while another WinDivert tool runs.
        var running = SafeRunningTools();
        if (running.Count > 0)
        {
            _toolsBlocking = true;
            _attention = AttentionReason.OtherToolRunning;
            _log.LogWarning("Other tools running: {Tools}; engine held back", string.Join(", ", running));
            _sink.PublishOtherToolsFound(new OtherToolsFoundEvent(running));
        }

        await RestoreDnsAtBootAsync().ConfigureAwait(false);
        await CheckSystemDnsAtBootAsync().ConfigureAwait(false);
        await ApplyListsAsync(revision: null).ConfigureAwait(false);
        await ReconcileEngineAsync().ConfigureAwait(false);
        Publish();
    }

    private ListState LoadLists()
    {
        try
        {
            return _listStore.Load();
        }
        catch (InvalidDataException ex)
        {
            var backup = _listStore.StatePath + ".corrupt-" + _clock.GetUtcNow().ToUnixTimeSeconds();
            _log.LogError(ex, "List state unreadable; kept as {Backup}, starting from defaults", backup);
            try
            {
                File.Move(_listStore.StatePath, backup, overwrite: true);
            }
            catch (IOException)
            {
            }

            return ListState.Default;
        }
    }

    private IReadOnlyList<string> SafeRunningTools()
    {
        try
        {
            return _tools.RunningTools();
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _log.LogWarning(ex, "Other-tool detection failed");
            return [];
        }
    }

    // ------------------------------------------------------------------ status

    /// <summary>The ISP in effect: the owner's override, else what detection found.</summary>
    public IspId Isp => _settings.IspOverride ?? _ispDetected;

    private SavedConfig? InEffect => _trial ?? _state.Committed;

    private Candidate? Resolve(string? id) => id is not null && _catalog.TryGetValue(id, out var c) ? c : null;

    private ServiceStatus BuildStatus()
    {
        var settings = _settings;
        var state = _state;
        var lists = _lists;
        var config = _trial ?? state.Committed;
        var method = Resolve(config?.CandidateId);
        var main = _testing ? MainState.Testing
            : _pausedUntil is not null ? MainState.Paused
            : _attention is not null ? MainState.NeedsAttention
            : config is null ? MainState.FirstRun
            : method is not null ? MainState.Working
            : MainState.NothingToFix;
        var isp = Isp;
        var groups = lists.Groups.Select(g => new GroupSummary(g.Id, g.Enabled, g.IsBuiltIn ? SafeCount(g.Id) : g.Entries.Count)).ToList();
        return new ServiceStatus(
            main,
            _pausedUntil,
            VoiceRecord.For(state.Voice, isp, method?.Id),
            isp,
            _ispDetected,
            method is null ? null : new ActiveMethod(method.Id, method.Engine, DisplayName(method)),
            new DnsSummary(settings.Dns, state.DnsEffective, settings.DnsCustom),
            main == MainState.NeedsAttention ? _attention : null,
            groups,
            settings.AutoAddEnabled,
            !string.IsNullOrEmpty(settings.OwnerSid),
            state.LastTest,
            HasMarkedMethods: _marks.Get(isp).Count > 0,
            RetryOnReconnect: _retry is not null,
            Language: settings.Language,
            TrayIconVisible: settings.TrayIconVisible,
            VoiceTrial: _trial is not null);
    }

    /// <summary>Short readable name for Details: "GoodbyeDPI · Standart", "GoodbyeDPI · 7", "Zapret2 · multidisorder (ses)".</summary>
    internal static string DisplayName(Candidate c)
    {
        var engine = c.Engine == EngineKind.GoodbyeDpi ? "GoodbyeDPI" : "Zapret2";
        var rest = c.Id.Contains('-') ? c.Id[(c.Id.IndexOf('-') + 1)..] : c.Id;
        rest = rest == "standard" ? "Standart"
            : int.TryParse(rest, out var n) ? n.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : rest.EndsWith("-voice", StringComparison.Ordinal) ? rest[..^"-voice".Length] + " (ses)"
            : rest;
        return $"{engine} · {rest}";
    }

    private int SafeCount(GroupId id)
    {
        try
        {
            return _d.BuiltIns.Count(id);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Cannot count {Group}", id);
            return 0;
        }
    }

    /// <summary>Rebuilds the status and publishes it when it changed. Call inside the queue.</summary>
    private void Publish()
    {
        var next = BuildStatus();
        var prev = _status;
        _status = next;
        if (prev with { Groups = next.Groups } == next && prev.Groups.SequenceEqual(next.Groups))
        {
            return;
        }

        _sink.PublishStatus(next);
    }

    private void SaveState(PersistedState state)
    {
        _state = state;
        _store.Save(state);
    }

    private void SaveSettings(AppSettings settings)
    {
        _settings = settings;
        _store.Save(settings);
    }

    // ------------------------------------------------------------------ engines

    private sealed record Running(Candidate Candidate, bool Observe, bool AutoAdd);

    private IEngine Engine(EngineKind kind) => _d.Engines(kind);

    /// <summary>
    /// Arguments options for an engine start (A11, A20, LEAD): the observe-only fork; candidates tried during a test run
    /// with auto-add off; everything else (committed method, voice trial, restoring the committed config at the end of a
    /// test) follows <see cref="AppSettings.AutoAddEnabled"/>. Called by the engines' argument builders.
    /// </summary>
    public EngineArgsOptions OptionsFor(Candidate c)
    {
        ArgumentNullException.ThrowIfNull(c);
        if (c.Id == ObserveCandidate.Id)
        {
            return new EngineArgsOptions(AutoAdd: true, ObserveOnly: true);
        }

        if (_testing && !_testRestoring)
        {
            return new EngineArgsOptions(AutoAdd: false);
        }

        return new EngineArgsOptions(AutoAdd: _settings.AutoAddEnabled);
    }

    private Running? Desired()
    {
        if (_testing || _pausedUntil is not null || _toolsBlocking || _engineGaveUp)
        {
            return null;
        }

        var config = InEffect;
        if (Resolve(config?.CandidateId) is { } method)
        {
            return new Running(method, Observe: false, _settings.AutoAddEnabled);
        }

        var decided = config is not null || _state.LastTest is not null;
        if (decided && _settings.AutoAddEnabled && !_observeGaveUp)
        {
            return new Running(ObserveCandidate, Observe: true, AutoAdd: true);
        }

        return null;
    }

    /// <summary>Brings the engines to <see cref="Desired"/>. Call inside the queue.</summary>
    private async Task ReconcileEngineAsync(bool force = false)
    {
        _restartTimer?.Dispose();
        _restartTimer = null;
        var desired = Desired();
        var actualAlive = _running is not null && Engine(_running.Candidate.Engine).IsRunning;
        if (!force && actualAlive && _running == desired)
        {
            return;
        }

        if (desired is null && !AnyEngineRunning())
        {
            _running = null;
            return;
        }

        await StopAllEnginesAsync().ConfigureAwait(false);
        _running = null;
        if (desired is null)
        {
            return;
        }

        var guard = await _guard.EnsureStoppedAsync(_stopping.Token).ConfigureAwait(false);
        if (guard != GuardResult.Ready)
        {
            _log.LogError("WinDivert driver not ready ({Guard}); engine not started", guard);
            _attention = guard == GuardResult.StuckStopPending ? AttentionReason.RestartRequired : AttentionReason.OtherToolRunning;
            return;
        }

        if (desired.Candidate.Engine == EngineKind.Zapret2)
        {
            PrepareZapret();
        }

        if (await StartEngineAsync(desired.Candidate).ConfigureAwait(false))
        {
            _running = desired;
            _log.LogInformation("Engine {Engine} running {Candidate}{Observe}", desired.Candidate.Engine, desired.Candidate.Id,
                desired.Observe ? " (observe-only)" : "");
            return;
        }

        await OnEngineDownAsync(desired).ConfigureAwait(false);
    }

    /// <summary>Starts a candidate and waits for readiness (A5). False when it failed to start or to become ready.</summary>
    private async Task<bool> StartEngineAsync(Candidate c)
    {
        var engine = Engine(c.Engine);
        var strategy = _d.RunnerOptions?.Readiness?.Invoke(c.Engine) ?? EngineReadiness.For(c.Engine);
        using var wait = strategy.Begin(engine, _clock);
        try
        {
            await engine.StartAsync(c, _stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogError(ex, "Engine {Candidate} failed to start", c.Id);
            return false;
        }

        var ready = await wait.WaitAsync(_stopping.Token).ConfigureAwait(false);
        if (ready == ReadinessResult.Ready)
        {
            return true;
        }

        _log.LogError("Engine {Candidate} not ready: {Result}", c.Id, ready);
        await engine.StopAsync(_stopping.Token).ConfigureAwait(false);
        return false;
    }

    private bool AnyEngineRunning() => Enum.GetValues<EngineKind>().Any(k => Engine(k).IsRunning);

    private async Task StopAllEnginesAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        foreach (var kind in Enum.GetValues<EngineKind>())
        {
            try
            {
                await Engine(kind).StopAsync(cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || cts.IsCancellationRequested)
            {
                _log.LogError(ex, "Stopping {Engine} failed", kind);
            }
        }
    }

    private void OnEngineEvent(EngineKind kind, EngineEvent e)
    {
        switch (e)
        {
            case ListsLoaded loaded:
                OnListsLoaded(loaded.Generation);
                _log.LogInformation("{Engine}: lists loaded, generation {Generation}, {Hosts} hosts, {Ips} ips", kind, loaded.Generation, loaded.Hosts, loaded.Ips);
                break;
            case AutoHost host:
                if (_settings.AutoAddEnabled && !_testing)
                {
                    _autoAdd.OnHost(host.Host);
                }

                break;
            case ListFileLoaded file:
                _log.LogInformation("{Engine}: loaded {Count} entries from {File}", kind, file.Count, file.Path);
                break;
            case EngineOutput { IsError: true } error:
                _log.LogInformation("{Engine} (stderr): {Line}", kind, error.Line);
                break;
            case EngineOutput output:
                _log.LogDebug("{Engine}: {Line}", kind, output.Line);
                break;
            case Exited { Requested: false } exited:
                _log.LogWarning("{Engine} exited unexpectedly with code {Code}", kind, exited.Code);
                Enqueue(() => OnEngineExitedAsync(kind));
                break;
        }
    }

    private async Task OnEngineExitedAsync(EngineKind kind)
    {
        if (_testing || _running is not { } run || run.Candidate.Engine != kind || Engine(kind).IsRunning)
        {
            return; // a test owns the engines, or the exit is already handled
        }

        _running = null;
        await OnEngineDownAsync(run).ConfigureAwait(false);
        Publish();
    }

    /// <summary>Crash back-off (spec §13): restart after 1/5/15 s; the third failure in 5 min gives up.</summary>
    private async Task OnEngineDownAsync(Running run)
    {
        _restarts.RecordExit();
        if (!_restarts.ShouldGiveUp)
        {
            var delay = _restarts.NextDelay;
            _log.LogWarning("Restarting {Candidate} in {Delay}", run.Candidate.Id, delay);
            _restartTimer?.Dispose();
            _restartTimer = _clock.CreateTimer(_ => Enqueue(async () =>
            {
                await ReconcileEngineAsync().ConfigureAwait(false);
                Publish();
            }), null, delay, Timeout.InfiniteTimeSpan);
            return;
        }

        _restarts.Reset();
        if (run.Observe)
        {
            // Observe-only is a convenience (A11): stop trying until settings change or a test runs.
            _log.LogError("Observe-only engine keeps failing; auto-add detection is off until the next test");
            _observeGaveUp = true;
            return;
        }

        _attention = AttentionReason.EngineFailed;
        if (_trial is not null)
        {
            _log.LogError("Voice trial {Candidate} keeps crashing; back to the committed setup", run.Candidate.Id);
            _trial = null;
            await RestoreCommittedDnsAsync().ConfigureAwait(false);
        }
        else if (_state.Previous is { } previous && previous.CandidateId != _state.Committed?.CandidateId)
        {
            _log.LogError("{Candidate} keeps crashing; restoring previous {Previous}", run.Candidate.Id, previous.CandidateId ?? "(direct)");
            SaveState(_state with { Committed = previous with { Dns = _state.DnsEffective }, Previous = null });
        }
        else
        {
            _log.LogError("{Candidate} keeps crashing; no previous setup, engine stays off", run.Candidate.Id);
            _engineGaveUp = true;
        }

        await ReconcileEngineAsync().ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Fire-and-forget queue item with error logging.</summary>
    private void Enqueue(Func<Task> work)
    {
        if (_stopping.IsCancellationRequested)
        {
            return;
        }

        _ = RunLoggedAsync(work);
    }

    private async Task RunLoggedAsync(Func<Task> work)
    {
        try
        {
            await _queue.RunAsync(work, _stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Supervisor work item failed");
        }
    }

    /// <summary>Runs a mutation for the pipe: serialised, with the result published afterwards.</summary>
    private Task<T> Mutate<T>(Func<Task<T>> work, CancellationToken ct) =>
        _queue.RunAsync(async () =>
        {
            try
            {
                return await work().ConfigureAwait(false);
            }
            finally
            {
                Publish();
            }
        }, ct);

    private Task Mutate(Func<Task> work, CancellationToken ct) =>
        Mutate(async () =>
        {
            await work().ConfigureAwait(false);
            return true;
        }, ct);

    private void StartBackgroundLoops()
    {
        _background.Add(LoopAsync(HealthMonitor.Interval, () => RunHealthCheckAsync(_stopping.Token)));
        _background.Add(LoopAsync(WhitelistRefreshInterval, RefreshWhitelistAsync));
        _background.Add(LoopAsync(AdultCheckInterval, RefreshAdultAsync));
    }

    private async Task LoopAsync(TimeSpan interval, Func<Task> body)
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, _clock, _stopping.Token).ConfigureAwait(false);
                await body().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Background task failed");
            }
        }
    }

    private sealed class NullEventSink : IPipeEventSink
    {
        public static NullEventSink Instance { get; } = new();

        public void PublishStatus(ServiceStatus status)
        {
        }

        public void PublishTestProgress(TestProgressEvent e)
        {
        }

        public void PublishListsApplied(ListsAppliedEvent e)
        {
        }

        public void PublishAutoAdded(AutoAddedEvent e)
        {
        }

        public void PublishOtherToolsFound(OtherToolsFoundEvent e)
        {
        }
    }
}
