using FinalDPI.Core.Dns;
using FinalDPI.Core.Engines;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Presets;
using FinalDPI.Core.Probing;
using FinalDPI.Core.Testing;
using FinalDPI.Core.Tests.Engines.GuardFakes;
using FinalDPI.Core.Tests.Presets;

namespace FinalDPI.Core.Tests.Testing;

/// <summary>
/// A simulated network. Probes ask it for results; fake engines tell it which candidate is active.
/// Defaults: Discord and Roblox are DPI-blocked (<c>tls_reset</c>) with no engine; popular sites answer in 20 ms.
/// </summary>
internal sealed class FakeNet
{
    private readonly object _gate = new();
    private Candidate? _active;

    public List<string> Log { get; } = [];

    public Candidate? Active
    {
        get { lock (_gate) return _active; }
        set { lock (_gate) _active = value; }
    }

    public volatile bool Offline;
    public volatile bool DiscordDown;
    public volatile bool AlreadyWorking;
    public volatile bool PoisonedOnUserDns;
    public volatile bool DnsTimeout;

    /// <summary>
    /// When it returns true the computer's own DNS is dead (e.g. adapters on 127.0.0.1 with no listener): every name-based
    /// probe fails at the lookup (<c>dns_failed</c>); <c>ip:</c> probes are unaffected.
    /// </summary>
    public Func<bool>? SystemDnsDead { get; set; }

    /// <summary>The DNS-free IP reachability probes fail too.</summary>
    public volatile bool IpBlocked;

    /// <summary>The DNS-free reachability check over this network (1.1.1.1, 8.8.8.8, 9.9.9.9).</summary>
    public IpReachability IpCheck() => new(IpReachability.DefaultTargets.Select(t =>
        (IProbe)new NetProbe(this, "ip:" + t.Address, TargetGroup.Popular, ProbeKind.Reachability)));

    /// <summary>A candidate that no longer fixes anything from now on.</summary>
    public volatile string? BrokenId;

    public DnsChoice Dns { get; set; } = DnsChoice.Keep;

    /// <summary>Candidates that unblock Discord and Roblox.</summary>
    public HashSet<string> Fixes { get; } = [];

    /// <summary>Candidates that unblock Discord only.</summary>
    public HashSet<string> FixesDiscordOnly { get; } = [];

    /// <summary>Popular-site latency (ms) per candidate id; direct and unlisted candidates: 20 ms (22 ms with an engine).</summary>
    public Dictionary<string, double> Latency { get; } = [];

    /// <summary>Popular hosts that fail with no engine but work with one (baseline missing → latency Unverified).</summary>
    public HashSet<string> PopularFailDirect { get; } = [];

    /// <summary>Called before every probe with (target, active candidate id).</summary>
    public Action<string, string?>? OnProbe { get; set; }

    /// <summary>Optional async gate awaited by every probe (to hold a run in flight).</summary>
    public Func<CancellationToken, Task>? Hold { get; set; }

    public void Write(string line)
    {
        lock (_gate) Log.Add(line);
    }

    public string[] Starts()
    {
        lock (_gate) return Log.Where(l => l.StartsWith("start:", StringComparison.Ordinal)).Select(l => l[6..]).ToArray();
    }

    public ProbeResult Probe(string target, TargetGroup group, ProbeKind kind)
    {
        var active = Active;
        OnProbe?.Invoke(target, active?.Id);
        if (Offline)
            return Fail(target, kind == ProbeKind.Dns ? ProbeFailures.DnsTimeout : ProbeFailures.ConnectFailed);
        if (target.StartsWith("ip:", StringComparison.Ordinal))
            return IpBlocked ? Fail(target, ProbeFailures.ConnectFailed) : Ok(target, 15);
        if (SystemDnsDead?.Invoke() == true)
            return Fail(target, ProbeFailures.DnsFailed);

        bool poisoned = PoisonedOnUserDns && Dns == DnsChoice.Keep && group != TargetGroup.Popular;
        if (kind == ProbeKind.Dns)
        {
            if (DnsTimeout) return Fail(target, ProbeFailures.DnsTimeout);
            if (poisoned) return Fail(target, ProbeFailures.Poisoned);
            return Ok(target, 5);
        }

        if (group == TargetGroup.Popular)
        {
            if (active is null && PopularFailDirect.Contains(target))
                return Fail(target, ProbeFailures.TlsReset);
            var ms = active is null ? 20 : Latency.GetValueOrDefault(active.Id, 22);
            return Ok(target, ms);
        }

        if (DiscordDown && group == TargetGroup.Discord)
            return Fail(target, ProbeFailures.HttpFailed);
        if (poisoned)
            return Fail(target, ProbeFailures.ConnectFailed);
        if (AlreadyWorking)
            return Ok(target, 30);
        if (active is not null && active.Id == BrokenId)
            return Fail(target, ProbeFailures.TlsReset);
        if (active is not null && Fixes.Contains(active.Id))
            return Ok(target, 30);
        if (active is not null && group == TargetGroup.Discord && FixesDiscordOnly.Contains(active.Id))
            return Ok(target, 30);
        return Fail(target, ProbeFailures.TlsReset);
    }

    private static ProbeResult Ok(string target, double ms) => new(target, true, TimeSpan.FromMilliseconds(ms), null);

    private static ProbeResult Fail(string target, string code) => new(target, false, null, code);
}

internal sealed class NetProbe(FakeNet net, string target, TargetGroup group, ProbeKind kind) : IProbe
{
    public string Target { get; } = target;

    public async Task<ProbeResult> RunAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (net.Hold is { } hold)
            await hold(ct);
        var result = net.Probe(Target, group, kind);
        ct.ThrowIfCancellationRequested();
        return result;
    }
}

internal enum StartBehaviour
{
    Normal,
    NoAck,
    ExitAtOnce,
    Throw,
}

/// <summary>Fake engine: the fork acknowledges lists on start (unless told not to); Zapret2 prints nothing.</summary>
internal sealed class FakeEngine(EngineKind kind, FakeNet net) : IEngine
{
    private readonly object _gate = new();
    private Candidate? _running;

    public EngineKind Kind { get; } = kind;

    public Dictionary<string, StartBehaviour> Behaviour { get; } = [];

    public bool IsRunning
    {
        get { lock (_gate) return _running is not null; }
    }

    public Candidate? Running
    {
        get { lock (_gate) return _running; }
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
        }

        // Only one engine at a time (Global Constraints).
        Assert.Null(net.Active);
        var behaviour = Behaviour.GetValueOrDefault(c.Id, StartBehaviour.Normal);
        if (behaviour == StartBehaviour.Throw)
            throw new FileNotFoundException("engine executable missing");

        lock (_gate) _running = c;
        net.Active = c;
        net.Write("start:" + c.Id);
        if (behaviour == StartBehaviour.ExitAtOnce)
        {
            lock (_gate) _running = null;
            net.Active = null;
            net.Write("exit:" + c.Id);
            Event?.Invoke(new Exited(1));
        }
        else if (Kind == EngineKind.GoodbyeDpi && behaviour == StartBehaviour.Normal)
        {
            Event?.Invoke(new ListsLoaded(1, 10, 0));
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        Candidate? c;
        lock (_gate)
        {
            c = _running;
            _running = null;
        }

        if (c is null)
            return Task.CompletedTask;
        net.Active = null;
        net.Write("stop:" + c.Id);
        Event?.Invoke(new Exited(0, Requested: true));
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>WinDivert driver absent unless scripted; <see cref="OnQuery"/> runs on every query.</summary>
internal sealed class FakeServiceControl : IServiceControl
{
    public Action<int>? OnQuery { get; set; }

    public ServiceState State { get; set; } = ServiceState.Absent;

    public int Queries { get; private set; }

    public ServiceState Query(string name)
    {
        Queries++;
        OnQuery?.Invoke(Queries);
        return State;
    }

    public void Stop(string name) => throw new InvalidOperationException("the runner must never stop services");

    public void Delete(string name) => throw new InvalidOperationException("the runner must never delete services");

    public void Start(string name) => throw new InvalidOperationException("the runner must never start services");
}

internal sealed class FakeDnsStep(FakeNet net) : IDnsStep
{
    public List<string> Calls { get; } = [];

    public DnsChoice ApplyResult { get; set; } = DnsChoice.Cloudflare;

    public bool ThrowOnApply { get; set; }

    public Task<DnsChoice> ApplyAutomaticAsync(DnsChoice current, CancellationToken ct)
    {
        Calls.Add("apply:" + current);
        if (ThrowOnApply)
        {
            net.Dns = ApplyResult; // half-applied, then failed
            throw new IOException("adapter vanished");
        }

        net.Dns = ApplyResult;
        return Task.FromResult(ApplyResult);
    }

    public Task RestoreAsync(DnsChoice committed, CancellationToken ct)
    {
        Calls.Add("restore:" + committed);
        net.Dns = committed;
        return Task.CompletedTask;
    }
}

internal sealed class ListProgress : IProgress<TestProgress>
{
    private readonly object _gate = new();

    public List<TestProgress> Items { get; } = [];

    public void Report(TestProgress value)
    {
        lock (_gate) Items.Add(value);
    }
}

/// <summary>Wires a <see cref="TestRunner"/> to fakes. Candidates: gd-a (TT), gd-b, z2-a, z2-b, z2-va/z2-vb (voice).</summary>
internal sealed class Harness : IDisposable
{
    private readonly PresetTempDir _dir = new();

    public Harness()
    {
        Gd = new FakeEngine(EngineKind.GoodbyeDpi, Net);
        Z2 = new FakeEngine(EngineKind.Zapret2, Net);
        Dns = new FakeDnsStep(Net);
        Marks = new MarkStore(_dir.Path);
        Guard = new WinDivertGuard(Sc, Clock);
    }

    public FakeNet Net { get; } = new();

    public FakeEngine Gd { get; }

    public FakeEngine Z2 { get; }

    public FakeServiceControl Sc { get; } = new();

    public AutoAdvanceClock Clock { get; } = new();

    public WinDivertGuard Guard { get; }

    public FakeDnsStep Dns { get; }

    public MarkStore Marks { get; }

    public ListProgress Progress { get; } = new();

    public HashSet<TargetGroup> EnabledGroups { get; } = [TargetGroup.Discord, TargetGroup.Roblox];

    public List<Candidate> Candidates { get; } =
    [
        PresetTestSupport.Gd("gd-a", 1, true, IspId.TurkTelekom),
        PresetTestSupport.Gd("gd-b", 2, true),
        PresetTestSupport.Z2("z2-a", 1, true),
        PresetTestSupport.Z2("z2-b", 2, true),
        PresetTestSupport.Z2("z2-va", 1, true, voice: true),
        PresetTestSupport.Z2("z2-vb", 2, true, voice: true),
    ];

    public Candidate C(string id) => Candidates.Single(c => c.Id == id);

    public FakeEngine EngineFor(EngineKind kind) => kind == EngineKind.GoodbyeDpi ? Gd : Z2;

    public ProbeSuite Suite(TestMode mode)
    {
        var entries = new List<ProbeEntry>();
        void Add(TargetGroup g, ProbeKind k, string t) => entries.Add(new ProbeEntry(g, k, new NetProbe(Net, t, g, k)));
        foreach (var h in StandardTargets.DiscordHttpsHosts) Add(TargetGroup.Discord, ProbeKind.Reachability, h);
        Add(TargetGroup.Discord, ProbeKind.Reachability, "wss://gateway.discord.gg");
        foreach (var h in StandardTargets.DiscordDnsHosts) Add(TargetGroup.Discord, ProbeKind.Dns, "dns:" + h);
        Add(TargetGroup.Roblox, ProbeKind.Reachability, "www.roblox.com");
        Add(TargetGroup.Roblox, ProbeKind.Dns, "dns:www.roblox.com");
        foreach (var h in StandardTargets.PopularHosts) Add(TargetGroup.Popular, ProbeKind.Reachability, h);
        return new ProbeSuite(entries, EnabledGroups);
    }

    public TestRunner Runner() => new(EngineFor, Suite, Guard, Marks, Candidates, Dns, Clock, ipReachability: Net.IpCheck());

    /// <summary>Puts <paramref name="id"/> in effect as the committed method (engine running).</summary>
    public CommittedConfig Commit(string? id, DnsChoice dns = DnsChoice.Keep)
    {
        Net.Dns = dns;
        if (id is null)
            return CommittedConfig.Direct(dns);
        var c = C(id);
        EngineFor(c.Engine).StartAsync(c, CancellationToken.None).GetAwaiter().GetResult();
        Net.Log.Clear();
        return new CommittedConfig(c, dns);
    }

    public Task<TestOutcome> Run(
        TestTrigger trigger,
        CommittedConfig committed,
        TestMode mode = TestMode.Standard,
        IspId isp = IspId.TurkTelekom,
        DnsChoice setting = DnsChoice.Automatic,
        bool autoAdd = true,
        CancellationToken ct = default,
        TestRunner? runner = null)
        => (runner ?? Runner()).RunAsync(new TestRequest(trigger, mode, isp, committed, setting, autoAdd), Progress, ct);

    public void Dispose() => _dir.Dispose();
}
