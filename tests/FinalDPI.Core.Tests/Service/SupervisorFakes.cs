using System.Diagnostics;
using System.Net;
using FinalDPI.Core.Dns;
using FinalDPI.Core.Engines;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Lists;
using FinalDPI.Core.Presets;
using FinalDPI.Core.Probing;
using FinalDPI.Core.State;
using FinalDPI.Core.Testing;
using FinalDPI.Core.Tests.Presets;
using FinalDPI.Core.Tests.Testing;
using FinalDPI.Service;
using FinalDPI.Service.Ipc;

namespace FinalDPI.Core.Tests.Service;

/// <summary>Virtual time that only moves on <see cref="Advance"/>; due timers fire in order, on the caller's thread.</summary>
internal sealed class ManualClock : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate) return _now;
    }

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => GetUtcNow().UtcTicks;

    /// <summary>Timers that will fire on a future <see cref="Advance"/>.</summary>
    public int PendingTimers
    {
        get { lock (_gate) return _timers.Count(t => t.Due is not null); }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var t = new ManualTimer(this, callback, state);
        t.Change(dueTime, period);
        lock (_gate) _timers.Add(t);
        return t;
    }

    public void Advance(TimeSpan by)
    {
        DateTimeOffset target;
        lock (_gate) target = _now + by;
        while (true)
        {
            ManualTimer? next;
            lock (_gate)
            {
                next = _timers.Where(t => t.Due is { } d && d <= target).OrderBy(t => t.Due).FirstOrDefault();
                if (next is null)
                {
                    _now = target;
                    return;
                }

                _now = next.Due!.Value;
                next.Due = next.Period is { } p && p > TimeSpan.Zero ? _now + p : null;
            }

            next.Fire();
        }
    }

    private void Remove(ManualTimer t)
    {
        lock (_gate) _timers.Remove(t);
    }

    private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? Due { get; set; }

        public TimeSpan? Period { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                Period = period == Timeout.InfiniteTimeSpan ? null : period;
            }

            return true;
        }

        public void Fire() => callback(state);

        public void Dispose() => clock.Remove(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// Fake engine for the supervisor: drives <see cref="FakeNet.Active"/> like the runner's fake, acknowledges the current
/// list manifest on start (fork), records the arguments options of every start, and can crash or emit events on demand.
/// </summary>
internal sealed class SupEngine(EngineKind kind, FakeNet net, string listsDir) : IEngine
{
    private readonly object _gate = new();
    private Candidate? _running;

    public EngineKind Kind { get; } = kind;

    public Func<Candidate, EngineArgsOptions>? Options { get; set; }

    public List<(Candidate Candidate, EngineArgsOptions? Options)> Starts { get; } = [];

    public int Stops { get; private set; }

    public bool AckOnStart { get; set; } = true;

    public bool IsRunning
    {
        get { lock (_gate) return _running is not null; }
    }

    public Candidate? Running
    {
        get { lock (_gate) return _running; }
    }

    public string[] StartedIds
    {
        get { lock (_gate) return Starts.Select(s => s.Candidate.Id).ToArray(); }
    }

    public event Action<EngineEvent>? Event;

    public Task StartAsync(Candidate c, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Assert.Equal(Kind, c.Engine);
        lock (_gate)
        {
            if (_running is not null)
                throw new InvalidOperationException("already running");
            Assert.Null(net.Active); // one engine at a time
            Starts.Add((c, Options?.Invoke(c)));
            _running = c;
        }

        net.Active = c;
        net.Write("start:" + c.Id);
        if (Kind == EngineKind.GoodbyeDpi && AckOnStart)
            AckManifest();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        Candidate? c;
        lock (_gate)
        {
            c = _running;
            _running = null;
            if (c is not null) Stops++;
        }

        if (c is null)
            return Task.CompletedTask;
        net.Active = null;
        net.Write("stop:" + c.Id);
        Event?.Invoke(new Exited(0, Requested: true));
        return Task.CompletedTask;
    }

    /// <summary>The process dies on its own.</summary>
    public void Crash()
    {
        lock (_gate)
        {
            if (_running is null) return;
            _running = null;
        }

        net.Active = null;
        Event?.Invoke(new Exited(1, Requested: false));
    }

    public void Emit(EngineEvent e) => Event?.Invoke(e);

    /// <summary>Prints <c>lists loaded: generation G</c> for the manifest's current generation.</summary>
    public int AckManifest()
    {
        var manifest = Path.Combine(listsDir, GenerationWriter.ManifestFileName);
        var gen = File.Exists(manifest) ? int.Parse(File.ReadAllText(manifest).Trim()["gen-".Length..], System.Globalization.CultureInfo.InvariantCulture) : 0;
        Event?.Invoke(new ListsLoaded(gen, 10, 0));
        return gen;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Ready as soon as the engine runs (Zapret2 has no ack; its real 1.5 s window needs real time).</summary>
internal sealed class ImmediateReadiness : IReadinessStrategy
{
    public IReadinessWait Begin(IEngine engine, TimeProvider clock) => new Wait(engine);

    private sealed class Wait(IEngine engine) : IReadinessWait
    {
        public Task<ReadinessResult> WaitAsync(CancellationToken ct) =>
            Task.FromResult(engine.IsRunning ? ReadinessResult.Ready : ReadinessResult.Exited);

        public void Dispose()
        {
        }
    }
}

/// <summary>Windows services by name; Stop is immediate. Records mutating calls.</summary>
internal sealed class SupServices : IServiceControl
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ServiceState> _states = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Calls { get; } = [];

    public HashSet<string> FailStart { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Set(string name, ServiceState state)
    {
        lock (_gate) _states[name] = state;
    }

    public ServiceState Query(string name)
    {
        lock (_gate) return _states.GetValueOrDefault(name, ServiceState.Absent);
    }

    public void Stop(string name)
    {
        lock (_gate)
        {
            Calls.Add("stop:" + name);
            _states[name] = ServiceState.Stopped;
        }
    }

    public void Start(string name)
    {
        lock (_gate)
        {
            Calls.Add("start:" + name);
            if (FailStart.Contains(name))
                throw new InvalidOperationException("cannot start");
            _states[name] = ServiceState.Running;
        }
    }

    public void Delete(string name)
    {
        lock (_gate)
        {
            Calls.Add("delete:" + name);
            _states.Remove(name);
        }
    }

    public string[] CallList()
    {
        lock (_gate) return Calls.ToArray();
    }
}

internal sealed class FakeAdapters(params AdapterDnsSnapshot[] adapters) : IDnsAdapterApi
{
    private readonly object _gate = new();
    private readonly Dictionary<string, AdapterDnsSnapshot> _a = adapters.ToDictionary(a => a.InterfaceId);

    public IReadOnlyList<AdapterDnsSnapshot> ReadActive()
    {
        lock (_gate) return _a.Values.OrderBy(a => a.InterfaceIndex).ToList();
    }

    public void SetStatic(AdapterDnsSnapshot adapter, IReadOnlyList<string> v4, IReadOnlyList<string> v6)
    {
        lock (_gate) _a[adapter.InterfaceId] = _a[adapter.InterfaceId] with { V4 = v4, V4Dhcp = false, V6 = v6, V6Dhcp = false };
    }

    public void Restore(AdapterDnsSnapshot original)
    {
        lock (_gate) _a[original.InterfaceId] = original;
    }

    public void FlushCache()
    {
    }

    public AdapterDnsSnapshot Get(string id)
    {
        lock (_gate) return _a[id];
    }

    public static AdapterDnsSnapshot Wifi(params string[] v4) => new("{wifi}", 7, "Wi-Fi", v4, v4.Length == 0, [], true);
}

/// <summary>dnscrypt-proxy stand-in. <see cref="ForeignAnswers"/> = another resolver (e.g. SplitWire's) answers on loopback.</summary>
internal sealed class FakeResolver : IResolverHost
{
    public bool Healthy { get; set; } = true;

    public bool ForeignAnswers { get; set; }

    public bool IsRunning { get; private set; }

    public int Starts { get; private set; }

    public Task<bool> CheckConfigAsync(string configPath, CancellationToken ct) => Task.FromResult(true);

    public Task StartAsync(string configPath, CancellationToken ct)
    {
        IsRunning = true;
        Starts++;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        IsRunning = false;
        return Task.CompletedTask;
    }

    public void Crash() => IsRunning = false;

    public Task<bool> AnswersAsync(IPAddress server, string name, TimeSpan timeout, CancellationToken ct) =>
        Task.FromResult(IsRunning ? Healthy : ForeignAnswers);
}

internal sealed class FakeBuiltIns : IBuiltInLists
{
    public List<Entry> Adult { get; set; } = [];

    public IReadOnlyList<Entry> Get(GroupId id) => id switch
    {
        GroupId.Discord => [E("discord.com"), E("discord.gg")],
        GroupId.Roblox => [E("roblox.com")],
        GroupId.Adult => Adult,
        _ => throw new ArgumentException("not built in"),
    };

    public int Count(GroupId id) => Get(id).Count;

    public Task<bool> RefreshAdultIfDueAsync(CancellationToken ct) => Task.FromResult(false);

    public static Entry E(string value) => EntryParser.Parse(value).Entry!;
}

internal sealed class FakeAcl : IAclService
{
    public List<(string Dir, string Sid)> Grants { get; } = [];

    public void GrantRead(string directory, string sid) => Grants.Add((directory, sid));

    public void RestrictToAdmins(string file)
    {
    }
}

internal sealed class FakeNetwork : INetworkMonitor
{
    public event Action? Changed;

    public bool IsAvailable { get; set; } = true;

    public void Raise() => Changed?.Invoke();
}

internal sealed class NetProbeFactory(FakeNet net) : IProbeFactory
{
    public ProbeSuite Suite(TestMode mode, IReadOnlySet<TargetGroup> groups, IReadOnlyList<string> userHosts)
    {
        var entries = new List<ProbeEntry>();
        void Add(TargetGroup g, ProbeKind k, string t) => entries.Add(new ProbeEntry(g, k, new NetProbe(net, t, g, k)));
        foreach (var h in StandardTargets.DiscordHttpsHosts) Add(TargetGroup.Discord, ProbeKind.Reachability, h);
        Add(TargetGroup.Discord, ProbeKind.Reachability, "wss://gateway.discord.gg");
        foreach (var h in StandardTargets.DiscordDnsHosts) Add(TargetGroup.Discord, ProbeKind.Dns, "dns:" + h);
        Add(TargetGroup.Roblox, ProbeKind.Reachability, "www.roblox.com");
        Add(TargetGroup.Roblox, ProbeKind.Dns, "dns:www.roblox.com");
        foreach (var h in StandardTargets.PopularHosts) Add(TargetGroup.Popular, ProbeKind.Reachability, h);
        return new ProbeSuite(entries, groups);
    }

    public HealthProbe Health() => new(
        new NetProbe(net, "wss://gateway.discord.gg", TargetGroup.Discord, ProbeKind.Reachability),
        new NetProbe(net, StandardTargets.HealthPopularHost, TargetGroup.Popular, ProbeKind.Reachability));

    public IpReachability IpReachabilityCheck() => net.IpCheck();
}

internal sealed class RecordingSink : IPipeEventSink
{
    private readonly object _gate = new();
    private readonly List<object> _events = [];

    public void PublishStatus(ServiceStatus status) => Add(status);

    public void PublishTestProgress(TestProgressEvent e) => Add(e);

    public void PublishListsApplied(ListsAppliedEvent e) => Add(e);

    public void PublishAutoAdded(AutoAddedEvent e) => Add(e);

    public void PublishOtherToolsFound(OtherToolsFoundEvent e) => Add(e);

    public T[] Of<T>()
    {
        lock (_gate) return _events.OfType<T>().ToArray();
    }

    private void Add(object e)
    {
        lock (_gate) _events.Add(e);
    }
}

/// <summary>Wires a <see cref="Supervisor"/> to fakes in a temp data folder. Candidates: gd-a, gd-b (both TT), z2-a, z2-va (voice).</summary>
internal sealed class SupHarness : IAsyncDisposable
{
    private readonly PresetTempDir _dir = new();
    private Supervisor? _sup;

    public SupHarness()
    {
        Paths = new ServicePaths(Path.Combine(_dir.Path, "bin"), Path.Combine(_dir.Path, "data"));
        Directory.CreateDirectory(Paths.DataDir);
        Gd = new SupEngine(EngineKind.GoodbyeDpi, Net, Paths.ListsDir);
        Z2 = new SupEngine(EngineKind.Zapret2, Net, Paths.ListsDir);
        Dns = new DnsManager(Adapters, Resolver, Paths.DataDir, readyTimeout: TimeSpan.FromMilliseconds(300));
    }

    public ServicePaths Paths { get; }

    public FakeNet Net { get; } = new();

    public SupEngine Gd { get; }

    public SupEngine Z2 { get; }

    public SupServices Sc { get; } = new();

    public ManualClock Clock { get; } = new();

    public FakeAdapters Adapters { get; } = new(FakeAdapters.Wifi("192.168.1.1"));

    public FakeResolver Resolver { get; } = new();

    public DnsManager Dns { get; }

    public FakeBuiltIns BuiltIns { get; } = new();

    public FakeAcl Acl { get; } = new();

    public FakeNetwork Network { get; } = new();

    public RecordingSink Sink { get; } = new();

    public IspId Isp { get; set; } = IspId.TurkTelekom;

    public List<Candidate> Candidates { get; } =
    [
        PresetTestSupport.Gd("gd-a", 1, true, IspId.TurkTelekom),
        PresetTestSupport.Gd("gd-b", 2, true, IspId.TurkTelekom),
        PresetTestSupport.Z2("z2-a", 1, true),
        PresetTestSupport.Z2("z2-va", 1, true, voice: true),
    ];

    public Supervisor Sup => _sup ?? throw new InvalidOperationException("not booted");

    public SettingsStore Store => new(Paths.DataDir);

    public SupEngine EngineFor(EngineKind kind) => kind == EngineKind.GoodbyeDpi ? Gd : Z2;

    public void Seed(PersistedState state) => Store.Save(state);

    public void Seed(AppSettings settings) => Store.Save(settings);

    /// <summary>Committed method <paramref name="id"/> (null = direct / NothingToFix).</summary>
    public void SeedCommitted(string? id, string? previous = null) =>
        Seed(PersistedState.Default with { Committed = new SavedConfig(id), Previous = previous is null ? null : new SavedConfig(previous) });

    public Supervisor Create()
    {
        var sup = new Supervisor(new SupervisorDeps
        {
            Paths = Paths,
            Engines = EngineFor,
            Probes = new NetProbeFactory(Net),
            Services = Sc,
            Candidates = Candidates,
            Dns = Dns,
            DnsAdapters = Adapters,
            BuiltIns = BuiltIns,
            DetectIsp = _ => Task.FromResult(Isp),
            ResolveHost = (h, _) => Task.FromResult(h.EndsWith("example.org", StringComparison.Ordinal) ? [IPAddress.Parse("203.0.113.7")] : Array.Empty<IPAddress>()),
            Acl = Acl,
            Network = Network,
            Clock = Clock,
            RunnerOptions = new TestRunnerOptions(SuiteRepeats: 1, LatencyRuns: 1, Readiness: k => k == EngineKind.GoodbyeDpi ? new AckReadiness(TimeSpan.FromSeconds(5)) : new ImmediateReadiness()),
            BackgroundLoops = false,
        });
        sup.AttachSink(Sink);
        Gd.Options = sup.OptionsFor;
        Z2.Options = sup.OptionsFor;
        _sup = sup;
        return sup;
    }

    public async Task<Supervisor> BootAsync()
    {
        var sup = Create();
        await sup.StartAsync(CancellationToken.None);
        await sup.Booted.WaitAsync(TimeSpan.FromSeconds(10));
        return sup;
    }

    /// <summary>Waits for the running (or last) test's outcome to be handled.</summary>
    public Task TestDone() => Sup.TestDone.WaitAsync(TimeSpan.FromSeconds(20));

    public async ValueTask DisposeAsync()
    {
        if (_sup is not null)
            await _sup.DisposeAsync();
        _dir.Dispose();
    }

    /// <summary>Polls <paramref name="condition"/> (real time) until true; fails after <paramref name="timeoutMs"/>.</summary>
    public static async Task Until(Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                Assert.Fail("Timed out waiting for: " + what);
            await Task.Delay(5);
        }
    }
}
