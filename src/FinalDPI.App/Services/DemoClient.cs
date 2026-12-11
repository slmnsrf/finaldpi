using FinalDPI.Core.Dns;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Lists;
using FinalDPI.Core.Presets;
using FinalDPI.Core.State;

namespace FinalDPI.App.Services;

/// <summary>Service-side situations the demo can be put into (UI-only steps such as the voice prompt are driven by the view model).</summary>
public enum DemoScenario
{
    FirstRun,
    Testing,
    TestingRestoring,
    Working,
    WorkingVoiceUnchecked,
    VoiceSearching,
    VoiceTrial,
    Partial,
    NothingToFix,
    Paused,
    Off,
    Exhausted,
    Failed,
    Offline,
    OfflineQueued,
    ServiceUnknown,
    ServiceStopped,
    OtherToolRunning,
    RestartRequired,
    ResolverFailed,
    EngineFailed,
    SystemDnsBroken,
}

/// <summary>
/// A scripted, in-process stand-in for the FinalDPI service: no pipe, no network, no engine. Used by <c>--demo</c>
/// (interactive: buttons work, tests run on timers, auto-adds arrive) and <c>--screenshots</c> (synchronous:
/// <see cref="Apply"/> sets an exact situation and raises its events on the calling thread).
/// </summary>
public sealed class DemoClient : IFinalDpiClient, IServiceHost
{
    private readonly object _gate = new();
    private readonly bool _interactive;
    private readonly List<ListEntryView> _mine = [];
    private readonly List<ListEntryView> _auto = [];
    private readonly List<ListEntryView> _whitelist = [];
    private readonly Dictionary<GroupId, bool> _enabled = new()
    {
        [GroupId.Discord] = true,
        [GroupId.Roblox] = true,
        [GroupId.Adult] = false,
        [GroupId.Mine] = true,
        [GroupId.AutoAdded] = true,
    };

    private ServiceStatus _status;
    private bool _connected;
    private bool _started;
    private long _revision = 41;
    private ServiceRunState _serviceState = ServiceRunState.Running;
    private CancellationTokenSource? _run;
    private DemoScenario _scenario = DemoScenario.FirstRun;
    private ActiveMethod? _previousMethod;

    /// <param name="interactive">True for <c>--demo</c>: timers run tests and send auto-adds. False for screenshots.</param>
    public DemoClient(bool interactive)
    {
        _interactive = interactive;
        Now = () => DateTimeOffset.Now;
        _status = BaseStatus(MainState.FirstRun);
        SeedLists(longLists: false);
    }

    public event EventHandler<bool>? ConnectionChanged;

    public event EventHandler<ServiceStatus>? StatusChanged;

    public event EventHandler<TestProgressEvent>? TestProgress;

    public event EventHandler<ListsAppliedEvent>? ListsApplied;

    public event EventHandler<AutoAddedEvent>? AutoAdded;

    public event EventHandler<OtherToolsFoundEvent>? OtherToolsFound;

    /// <summary>Clock for list dates and pause times (fixed in screenshots so images are stable).</summary>
    public Func<DateTimeOffset> Now { get; set; }

    /// <summary>Multiplies every scripted delay (tests set 0).</summary>
    public double Speed { get; set; } = 1.0;

    public bool IsConnected => _connected;

    public CallerRole Role => CallerRole.Owner;

    public ServiceStatus? LastStatus => _connected ? _status : null;

    public DemoScenario Scenario => _scenario;

    public void Start()
    {
        if (_started) return;
        _started = true;
        if (!_interactive)
        {
            Connect();
            return;
        }

        _ = Task.Run(async () =>
        {
            await DelayAsync(400).ConfigureAwait(false);
            Connect();
            await DelayAsync(1500).ConfigureAwait(false);
            OtherToolsFound?.Invoke(this, new OtherToolsFoundEvent(["GoodbyeDPI"]));
        });
    }

    public ValueTask DisposeAsync()
    {
        _run?.Cancel();
        return ValueTask.CompletedTask;
    }

    // ------------------------------------------------------------------ scenario control

    /// <summary>Puts the fake service into <paramref name="scenario"/> and raises the matching events synchronously.</summary>
    public void Apply(DemoScenario scenario, bool longLists = false)
    {
        _run?.Cancel();
        _scenario = scenario;
        SeedLists(longLists);
        lock (_gate)
        {
            _enabled[GroupId.Discord] = true;
            _enabled[GroupId.Roblox] = true;
            _enabled[GroupId.Adult] = false;
        }

        _status = _status with { AutoAddEnabled = true, TrayIconVisible = true, MethodManual = false };
        var today = Now();
        var discordOk = new TestChecklist(true, true, true);
        switch (scenario)
        {
            case DemoScenario.ServiceUnknown or DemoScenario.ServiceStopped:
                _serviceState = scenario == DemoScenario.ServiceStopped ? ServiceRunState.Stopped : ServiceRunState.Unknown;

                // Always announce the drop so the app asks the service manager again.
                _connected = false;
                ConnectionChanged?.Invoke(this, false);
                return;
        }

        _serviceState = ServiceRunState.Running;
        var s = scenario switch
        {
            DemoScenario.FirstRun => BaseStatus(MainState.FirstRun) with { Method = null },
            DemoScenario.Testing or DemoScenario.TestingRestoring or DemoScenario.VoiceSearching => BaseStatus(MainState.Testing),
            DemoScenario.Working => BaseStatus(MainState.Working) with { Voice = VoiceState.Confirmed, LastTest = new(today, LastTestOutcome.Winner, discordOk) },
            DemoScenario.WorkingVoiceUnchecked => BaseStatus(MainState.Working) with { LastTest = new(today, LastTestOutcome.Winner, discordOk) },
            DemoScenario.VoiceTrial => BaseStatus(MainState.Working) with { VoiceTrial = true, Method = new ActiveMethod("gd-06", EngineKind.GoodbyeDpi, "GoodbyeDPI · 6") },
            DemoScenario.Partial => BaseStatus(MainState.Working) with
            {
                Voice = VoiceState.Confirmed,
                LastTest = new(today, LastTestOutcome.PartialOnly, new TestChecklist(true, false, true)),
            },
            DemoScenario.NothingToFix => BaseStatus(MainState.NothingToFix) with { Method = null, LastTest = new(today, LastTestOutcome.NothingToFix, discordOk) },
            DemoScenario.Paused => BaseStatus(MainState.Paused) with { PausedUntil = new DateTimeOffset(today.Year, today.Month, today.Day, 14, 35, 0, today.Offset) },
            DemoScenario.Off => BaseStatus(MainState.Off),
            DemoScenario.Exhausted => Attention(AttentionReason.AllMarked) with { HasMarkedMethods = true, LastTest = new(today, LastTestOutcome.AllMarked) },
            DemoScenario.Failed => Attention(AttentionReason.NoneWorked) with
            {
                LastTest = new(today, LastTestOutcome.Failed, new TestChecklist(false, false, true)),
            },
            DemoScenario.Offline => Attention(AttentionReason.Offline) with { Method = null },
            DemoScenario.OfflineQueued => Attention(AttentionReason.Offline) with { Method = null, RetryOnReconnect = true },
            DemoScenario.OtherToolRunning => Attention(AttentionReason.OtherToolRunning) with { Method = null },
            DemoScenario.RestartRequired => Attention(AttentionReason.RestartRequired),
            DemoScenario.ResolverFailed => Attention(AttentionReason.ResolverFailed) with { Dns = new DnsSummary(DnsChoice.Automatic, DnsChoice.Keep) },
            DemoScenario.EngineFailed => Attention(AttentionReason.EngineFailed),
            DemoScenario.SystemDnsBroken => Attention(AttentionReason.SystemDnsBroken) with { Method = null, Dns = new DnsSummary(DnsChoice.Keep, DnsChoice.Keep) },
            _ => BaseStatus(MainState.Working),
        };

        SetConnected(true);
        Publish(s);
        switch (scenario)
        {
            case DemoScenario.Testing:
                TestProgress?.Invoke(this, new TestProgressEvent(TestStep.CheckingRoblox, new TestChecklist(true, null, null), 3, 12));
                break;
            case DemoScenario.TestingRestoring:
                TestProgress?.Invoke(this, new TestProgressEvent(TestStep.RestoringPrevious, new TestChecklist(true, false, null), 12, 12));
                break;
            case DemoScenario.VoiceSearching:
                TestProgress?.Invoke(this, new TestProgressEvent(TestStep.StartingMethod, new TestChecklist(null, null, null), 5, 12));
                break;
            case DemoScenario.OtherToolRunning:
                OtherToolsFound?.Invoke(this, new OtherToolsFoundEvent(["GoodbyeDPI", "dnscrypt-proxy"]));
                break;
        }
    }

    /// <summary>Interactive demo: the next scenario in order (Ctrl+Shift+N).</summary>
    public DemoScenario Next()
    {
        var all = Enum.GetValues<DemoScenario>();
        var next = all[(Array.IndexOf(all, _scenario) + 1) % all.Length];
        Apply(next);
        if (next is DemoScenario.Testing) RunTest(TestMode.Standard, continueFromIndex: 3);
        return next;
    }

    /// <summary>Raises a test progress event as the service would (screenshots).</summary>
    public void RaiseProgress(TestProgressEvent e) => TestProgress?.Invoke(this, e);

    /// <summary>Raises "other tools found" (screenshots of Gelişmiş).</summary>
    public void RaiseOtherTools(IReadOnlyList<string> names) => OtherToolsFound?.Invoke(this, new OtherToolsFoundEvent(names));

    /// <summary>Adds hosts to Otomatik eklenenler and raises AutoAdded (no notification is shown: owner decision).</summary>
    public void SimulateAutoAdd(params string[] hosts)
    {
        var now = Now();
        lock (_gate)
        {
            foreach (var h in hosts) _auto.Insert(0, new ListEntryView(h, EntryKind.Domain, now));
        }

        AutoAdded?.Invoke(this, new AutoAddedEvent(hosts, hosts.Length));
        BumpRevision();
    }

    // ------------------------------------------------------------------ IServiceHost

    public ServiceRunState Query() => _serviceState;

    public async Task<bool> StartElevatedAsync()
    {
        await DelayAsync(900).ConfigureAwait(false);
        _serviceState = ServiceRunState.Running;
        _scenario = DemoScenario.Working;
        SetConnected(true);
        Publish(BaseStatus(MainState.Working) with { Voice = VoiceState.Confirmed });
        return true;
    }

    // ------------------------------------------------------------------ requests

    public Task ClaimOwnerAsync(string token, CancellationToken ct = default) => Ok();

    public Task<ListsSnapshot> GetListsAsync(CancellationToken ct = default)
    {
        EnsureConnected();
        lock (_gate)
        {
            var groups = new List<ListGroupView>
            {
                new(GroupId.Discord, _enabled[GroupId.Discord], 38, []),
                new(GroupId.Roblox, _enabled[GroupId.Roblox], 21, []),
                new(GroupId.Adult, _enabled[GroupId.Adult], 441765, []),
                new(GroupId.Mine, true, _mine.Count, [.. _mine]),
                new(GroupId.AutoAdded, true, _auto.Count, [.. _auto]),
            };
            return Task.FromResult(new ListsSnapshot(groups, [.. _whitelist], _revision));
        }
    }

    public Task<RevisionResult> SetGroupAsync(GroupId group, bool enabled, CancellationToken ct = default)
    {
        EnsureConnected();
        lock (_gate) _enabled[group] = enabled;
        Publish(_status with { Groups = Groups() });
        return Task.FromResult(new RevisionResult(BumpRevision()));
    }

    public Task<AddEntriesResult> AddEntriesAsync(GroupId group, string text, CancellationToken ct = default) =>
        Task.FromResult(Add(group == GroupId.AutoAdded ? _auto : _mine, text, checkWhitelist: true));

    public Task<RevisionResult> RemoveEntryAsync(GroupId group, string value, CancellationToken ct = default)
    {
        EnsureConnected();
        lock (_gate) (group == GroupId.AutoAdded ? _auto : _mine).RemoveAll(e => e.Value == value);
        return Task.FromResult(new RevisionResult(BumpRevision()));
    }

    public Task<AddEntriesResult> AddWhitelistAsync(string text, CancellationToken ct = default) =>
        Task.FromResult(Add(_whitelist, text, checkWhitelist: false));

    public Task<RevisionResult> RemoveWhitelistAsync(string value, CancellationToken ct = default)
    {
        EnsureConnected();
        lock (_gate) _whitelist.RemoveAll(e => e.Value == value);
        return Task.FromResult(new RevisionResult(BumpRevision()));
    }

    public Task<RevisionResult> MoveToWhitelistAsync(GroupId group, string value, CancellationToken ct = default)
    {
        EnsureConnected();
        lock (_gate)
        {
            var list = group == GroupId.AutoAdded ? _auto : _mine;
            var entry = list.FirstOrDefault(e => e.Value == value);
            list.RemoveAll(e => e.Value == value);
            if (entry is not null && _whitelist.All(w => w.Value != value)) _whitelist.Add(entry with { AddedAt = Now() });
        }

        return Task.FromResult(new RevisionResult(BumpRevision()));
    }

    public Task SetAutoAddAsync(bool enabled, CancellationToken ct = default)
    {
        EnsureConnected();
        Publish(_status with { AutoAddEnabled = enabled });
        return Task.CompletedTask;
    }

    public Task SetDnsAsync(DnsChoice choice, string? custom = null, CancellationToken ct = default)
    {
        EnsureConnected();
        if (choice == DnsChoice.Custom && !System.Net.IPAddress.TryParse(custom?.Trim(), out _) && !(custom ?? "").StartsWith("sdns://", StringComparison.Ordinal))
        {
            throw new IpcException(IpcErrors.BadRequest);
        }

        var effective = choice switch
        {
            DnsChoice.Automatic => DnsChoice.Cloudflare,
            _ => choice,
        };
        var next = _status with { Dns = new DnsSummary(choice, effective, choice == DnsChoice.Custom ? custom?.Trim() : null) };
        if (next is { State: MainState.NeedsAttention, Attention: AttentionReason.SystemDnsBroken } && effective != DnsChoice.Keep)
        {
            // Encrypted DNS fixed the lookups: the attention is over and the first search can start.
            _scenario = DemoScenario.FirstRun;
            next = next with { State = MainState.FirstRun, Attention = null };
        }

        Publish(next);
        return Task.CompletedTask;
    }

    public Task StartTestAsync(TestMode mode, CancellationToken ct = default)
    {
        EnsureConnected();
        if (_status.State == MainState.NeedsAttention && _status.Attention == AttentionReason.Offline)
        {
            Publish(_status with { RetryOnReconnect = true });
            return Task.CompletedTask;
        }

        RunTest(mode);
        return Task.CompletedTask;
    }

    public Task CancelTestAsync(CancellationToken ct = default)
    {
        EnsureConnected();
        _run?.Cancel();
        if (_status.VoiceTrial)
        {
            Publish(_status with { VoiceTrial = false, Method = _previousMethod ?? _status.Method, Voice = VoiceState.NotWorking });
            return Task.CompletedTask;
        }

        if (_status.State != MainState.Testing) return Task.CompletedTask;
        var cts = new CancellationTokenSource();
        _run = cts;
        _ = Task.Run(async () =>
        {
            TestProgress?.Invoke(this, new TestProgressEvent(TestStep.RestoringPrevious, new TestChecklist(null, null, null), 0, 0));
            await DelayAsync(1200).ConfigureAwait(false);
            if (cts.IsCancellationRequested) return;
            Publish(BaseStatus(MainState.Working) with { Voice = VoiceState.Confirmed, LastTest = new(Now(), LastTestOutcome.Cancelled) });
        });
        return Task.CompletedTask;
    }

    public Task TryAnotherAsync(CancellationToken ct = default)
    {
        EnsureConnected();
        if (_status.State == MainState.Testing) return Task.CompletedTask;
        return StartTestAsync(TestMode.Standard, ct);
    }

    public Task VoiceAnswerAsync(VoiceAnswerKind answer, CancellationToken ct = default)
    {
        EnsureConnected();
        switch (answer)
        {
            case VoiceAnswerKind.Yes:
                Publish(_status with { Voice = VoiceState.Confirmed, VoiceTrial = false });
                break;
            case VoiceAnswerKind.Later:
                Publish(_status with { Voice = VoiceState.Later });
                break;
            case VoiceAnswerKind.No when _status.VoiceTrial:
                // Like the service: No during a trial keeps the previous setup.
                Publish(_status with { VoiceTrial = false, Method = _previousMethod ?? _status.Method, Voice = VoiceState.NotWorking });
                break;
            case VoiceAnswerKind.No:
                _previousMethod = _status.Method;
                RunVoiceSearch();
                break;
        }

        return Task.CompletedTask;
    }

    public Task PauseAsync(int minutes, CancellationToken ct = default)
    {
        EnsureConnected();
        if (_status.State == MainState.Off) throw new IpcException(IpcErrors.InvalidState);
        Publish(_status with { State = MainState.Paused, PausedUntil = Now().AddMinutes(minutes) });
        return Task.CompletedTask;
    }

    public Task ResumeAsync(CancellationToken ct = default)
    {
        EnsureConnected();
        Publish(BaseStatus(MainState.Working) with { Voice = VoiceState.Confirmed, LastTest = new(Now(), LastTestOutcome.Winner, new TestChecklist(true, true, true)) });
        return Task.CompletedTask;
    }

    public Task ResetMarksAsync(MarkScope scope, CancellationToken ct = default)
    {
        EnsureConnected();
        Publish(_status with { HasMarkedMethods = false });
        return Task.CompletedTask;
    }

    public Task SetIspAsync(IspId? isp, CancellationToken ct = default)
    {
        EnsureConnected();
        Publish(_status with { Isp = isp ?? _status.IspDetected });
        return Task.CompletedTask;
    }

    public async Task<OtherToolsResult> StopOtherToolsAsync(IReadOnlyList<string> names, CancellationToken ct = default)
    {
        EnsureConnected();
        await DelayAsync(700).ConfigureAwait(false);
        RunTest(TestMode.Standard);
        return new OtherToolsResult(names, []);
    }

    public Task<OtherToolsResult> RemoveOtherToolsAsync(IReadOnlyList<string> names, CancellationToken ct = default) =>
        Task.FromResult(new OtherToolsResult(names, []));

    public async Task<DiagnosticsResult> ExportDiagnosticsAsync(CancellationToken ct = default)
    {
        EnsureConnected();
        await DelayAsync(800).ConfigureAwait(false);
        var path = Path.Combine(Path.GetTempPath(), $"FinalDPI-demo-diagnostics-{Now():yyyyMMdd-HHmm}.zip");
        await File.WriteAllBytesAsync(path, [0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], ct).ConfigureAwait(false);
        return new DiagnosticsResult(path);
    }

    public Task SetLanguageAsync(UiLanguage language, CancellationToken ct = default)
    {
        EnsureConnected();
        Publish(_status with { Language = language });
        return Task.CompletedTask;
    }

    public Task SetTrayIconAsync(bool visible, CancellationToken ct = default)
    {
        EnsureConnected();
        Publish(_status with { TrayIconVisible = visible });
        return Task.CompletedTask;
    }

    public Task SetMethodAsync(string? candidateId, CancellationToken ct = default)
    {
        EnsureConnected();
        if (candidateId is null)
        {
            Publish(_status with { MethodManual = false });
            return Task.CompletedTask;
        }

        var method = PresetText.Methods().FirstOrDefault(m => m.CandidateId == candidateId) ?? throw new IpcException(IpcErrors.NotFound);
        var next = _status with { Method = method, MethodManual = true, VoiceTrial = false, Voice = VoiceState.Unchecked };
        if (next.State is MainState.NothingToFix or MainState.FirstRun or MainState.NeedsAttention) next = next with { State = MainState.Working, Attention = null };
        Publish(next);
        return Task.CompletedTask;
    }

    public Task SetEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        EnsureConnected();
        if (enabled == (_status.State != MainState.Off)) return Task.CompletedTask;
        _run?.Cancel();
        _scenario = enabled ? DemoScenario.Working : DemoScenario.Off;
        Publish(_status with
        {
            State = enabled ? (_status.Method is null ? MainState.NothingToFix : MainState.Working) : MainState.Off,
            PausedUntil = null,
            Attention = null,
            VoiceTrial = false,
        });
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ script

    private void RunTest(TestMode mode, int continueFromIndex = 0)
    {
        _run?.Cancel();
        var cts = new CancellationTokenSource();
        _run = cts;
        Publish(_status with { State = MainState.Testing, Attention = null, VoiceTrial = false });
        if (!_interactive) return;
        _ = Task.Run(async () =>
        {
            (TestStep Step, TestChecklist List)[] script =
            [
                (TestStep.Preparing, new(null, null, null)),
                (TestStep.CheckingConnection, new(null, null, null)),
                (TestStep.MeasuringBaseline, new(null, null, null)),
                (TestStep.StartingMethod, new(null, null, null)),
                (TestStep.CheckingDiscord, new(null, null, null)),
                (TestStep.CheckingRoblox, new(true, null, null)),
                (TestStep.CheckingSpeed, new(true, true, null)),
            ];
            var index = Math.Max(1, continueFromIndex);
            foreach (var (step, list) in script)
            {
                if (cts.IsCancellationRequested) return;
                TestProgress?.Invoke(this, new TestProgressEvent(step, list, step >= TestStep.StartingMethod ? index : 0, 12));
                await DelayAsync(900).ConfigureAwait(false);
            }

            if (cts.IsCancellationRequested) return;
            TestProgress?.Invoke(this, new TestProgressEvent(TestStep.CheckingSpeed, new TestChecklist(true, true, true), index, 12));
            await DelayAsync(400).ConfigureAwait(false);
            if (cts.IsCancellationRequested) return;
            _scenario = DemoScenario.WorkingVoiceUnchecked;
            Publish(BaseStatus(MainState.Working) with
            {
                Voice = VoiceState.Unchecked,
                LastTest = new(Now(), LastTestOutcome.Winner, new TestChecklist(true, true, true)),
                Dns = _status.Dns,
            });

            // A little later, three sites that failed to open get added automatically.
            await DelayAsync(6000).ConfigureAwait(false);
            if (!cts.IsCancellationRequested) SimulateAutoAdd("deviantart.com", "archive.org", "bsky.app");
        });
    }

    private void RunVoiceSearch()
    {
        _run?.Cancel();
        var cts = new CancellationTokenSource();
        _run = cts;
        Publish(_status with { State = MainState.Testing, VoiceTrial = false });
        if (!_interactive) return;
        _ = Task.Run(async () =>
        {
            TestStep[] steps = [TestStep.StartingMethod, TestStep.CheckingDiscord, TestStep.CheckingSpeed];
            var list = new TestChecklist(null, null, null);
            foreach (var step in steps)
            {
                if (cts.IsCancellationRequested) return;
                TestProgress?.Invoke(this, new TestProgressEvent(step, list, 6, 12));
                await DelayAsync(900).ConfigureAwait(false);
                list = step == TestStep.CheckingDiscord ? list with { Discord = true } : list;
            }

            if (cts.IsCancellationRequested) return;
            Publish(BaseStatus(MainState.Working) with
            {
                VoiceTrial = true,
                Method = new ActiveMethod("gd-06", EngineKind.GoodbyeDpi, "GoodbyeDPI · 6"),
                LastTest = new(Now(), LastTestOutcome.Winner, new TestChecklist(true, true, true)),
            });
        });
    }

    private AddEntriesResult Add(List<ListEntryView> target, string text, bool checkWhitelist)
    {
        EnsureConnected();
        var added = new List<string>();
        var present = new List<string>();
        var rejected = new List<RejectedLine>();
        var whitelisted = new List<WhitelistedLine>();
        lock (_gate)
        {
            foreach (var r in EntryParser.ParseMany(text))
            {
                if (r.Entry is null)
                {
                    rejected.Add(new RejectedLine(r.Input.Trim(), r.Error ?? ParseError.NotADomainOrIp));
                    continue;
                }

                var cover = checkWhitelist
                    ? _whitelist.Select(w => EntryParser.Parse(w.Value).Entry).FirstOrDefault(w => w is not null && w.Covers(r.Entry))
                    : null;
                if (cover is not null)
                {
                    whitelisted.Add(new WhitelistedLine(r.Entry.Value, cover.Value));
                }
                else if (target.Any(e => e.Value == r.Entry.Value))
                {
                    present.Add(r.Entry.Value);
                }
                else
                {
                    target.Add(new ListEntryView(r.Entry.Value, r.Entry.Kind, Now()));
                    added.Add(r.Entry.Value);
                }
            }
        }

        var revision = added.Count > 0 ? BumpRevision() : _revision;
        return new AddEntriesResult(added, present, rejected, whitelisted, revision);
    }

    private long BumpRevision()
    {
        long rev;
        lock (_gate) rev = ++_revision;
        if (!_interactive) return rev;
        ListsApplied?.Invoke(this, new ListsAppliedEvent(rev, ListsApplyState.Applying));
        _ = Task.Run(async () =>
        {
            await DelayAsync(700).ConfigureAwait(false);
            var engineOff = _status.State is MainState.Paused or MainState.Off or MainState.NothingToFix || _status.Method is null;
            ListsApplied?.Invoke(this, new ListsAppliedEvent(rev, engineOff ? ListsApplyState.Saved : ListsApplyState.Applied));
        });
        return rev;
    }

    private void SeedLists(bool longLists)
    {
        var d = Now();
        DateTimeOffset On(int day) => new(d.Year, 12, day, 10, 0, 0, d.Offset);
        lock (_gate)
        {
            _mine.Clear();
            _auto.Clear();
            _whitelist.Clear();
            _mine.AddRange(
            [
                new("wattpad.com", EntryKind.Domain, On(1)),
                new("imgur.com", EntryKind.Domain, On(1)),
                new("pastebin.com", EntryKind.Domain, On(2)),
                new("185.199.108.0/22", EntryKind.Cidr, On(3)),
            ]);
            if (longLists)
            {
                string[] more = ["archive.org", "bsky.app", "deviantart.com", "flickr.com", "medium.com", "patreon.com", "proton.me", "scribd.com", "substack.com", "tumblr.com", "vimeo.com", "wikipedia.org"];
                _mine.AddRange(more.Select(h => new ListEntryView(h, EntryKind.Domain, On(4))));
            }

            _auto.AddRange(
            [
                new("pixiv.net", EntryKind.Domain, On(6)),
                new("soundcloud.com", EntryKind.Domain, On(2)),
            ]);
            _whitelist.Add(new("status.discord.com", EntryKind.Domain, On(1)));
        }
    }

    private ServiceStatus BaseStatus(MainState state) => new(
        State: state,
        PausedUntil: null,
        Voice: VoiceState.Unchecked,
        Isp: IspId.TurkTelekom,
        IspDetected: IspId.TurkTelekom,
        Method: new ActiveMethod("gd-standard", EngineKind.GoodbyeDpi, "GoodbyeDPI · Standart"),
        Dns: new DnsSummary(DnsChoice.Automatic, DnsChoice.Cloudflare),
        Attention: null,
        Groups: Groups(),
        AutoAddEnabled: _status?.AutoAddEnabled ?? true,
        OwnerClaimed: true,
        LastTest: null,
        HasMarkedMethods: true,
        Language: _status?.Language ?? UiLanguage.Tr,
        TrayIconVisible: _status?.TrayIconVisible ?? true,
        MethodManual: _status?.MethodManual ?? false);

    private ServiceStatus Attention(AttentionReason reason) => BaseStatus(MainState.NeedsAttention) with { Attention = reason };

    private List<GroupSummary> Groups()
    {
        lock (_gate)
        {
            return
            [
                new(GroupId.Discord, _enabled[GroupId.Discord], 38),
                new(GroupId.Roblox, _enabled[GroupId.Roblox], 21),
                new(GroupId.Adult, _enabled[GroupId.Adult], 441765),
                new(GroupId.Mine, true, _mine.Count),
                new(GroupId.AutoAdded, true, _auto.Count),
            ];
        }
    }

    private void Connect()
    {
        SetConnected(true);
        StatusChanged?.Invoke(this, _status);
    }

    private void SetConnected(bool connected)
    {
        if (_connected == connected) return;
        _connected = connected;
        ConnectionChanged?.Invoke(this, connected);
    }

    private void Publish(ServiceStatus status)
    {
        _status = status;
        if (_connected) StatusChanged?.Invoke(this, status);
    }

    private void EnsureConnected()
    {
        if (!_connected) throw new IpcException(IpcErrors.Disconnected);
    }

    private Task Ok()
    {
        EnsureConnected();
        return Task.CompletedTask;
    }

    private Task DelayAsync(int ms) => Speed <= 0 ? Task.CompletedTask : Task.Delay(TimeSpan.FromMilliseconds(ms * Speed));
}
