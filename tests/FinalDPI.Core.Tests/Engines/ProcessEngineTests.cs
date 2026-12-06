using System.Collections.Concurrent;
using FinalDPI.Core.Engines;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Presets;

namespace FinalDPI.Core.Tests.Engines;

public class ProcessEngineTests
{
    private sealed class FakeProcess(EngineStartInfo info) : IEngineProcess
    {
        public EngineStartInfo Info { get; } = info;
        public bool Started { get; private set; }
        public bool Killed { get; private set; }
        public bool Disposed { get; private set; }
        public bool ExitOnKill { get; set; } = true;

        public int Id => 4242;
        public event Action<string>? OutputLine;
        public event Action<string>? ErrorLine;
        public event Action<int>? Exited;

        public void Start() => Started = true;

        public void Kill()
        {
            Killed = true;
            if (ExitOnKill) Exit(-1);
        }

        public void Emit(string line) => OutputLine?.Invoke(line);
        public void EmitError(string line) => ErrorLine?.Invoke(line);
        public void Exit(int code) => Exited?.Invoke(code);
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeLauncher : IProcessLauncher
    {
        public List<FakeProcess> Created { get; } = [];
        public FakeProcess Last => Created[^1];

        public IEngineProcess Create(EngineStartInfo info)
        {
            var p = new FakeProcess(info);
            Created.Add(p);
            return p;
        }
    }

    private static readonly string Exe = Path.Combine(Path.GetTempPath(), "FinalDPI", "goodbyedpi", "goodbyedpi.exe");

    private static readonly Candidate Gd = new("gd-standard", EngineKind.GoodbyeDpi, ["-5", "--set-ttl", "5"], [IspId.TurkTelekom],
        BlocksQuicGlobally: false, HasVoiceProfile: false, Complexity: 2, Verified: true);

    private static (ProcessEngine Engine, FakeLauncher Launcher, ConcurrentQueue<EngineEvent> Events) Create()
    {
        var launcher = new FakeLauncher();
        var engine = new ProcessEngine(EngineKind.GoodbyeDpi, Exe, c => [.. c.Args, "--fdpi-manifest", "m"], launcher);
        var events = new ConcurrentQueue<EngineEvent>();
        engine.Event += events.Enqueue;
        return (engine, launcher, events);
    }

    [Fact]
    public async Task Start_LaunchesWithBuiltArgs()
    {
        var (engine, launcher, _) = Create();

        await engine.StartAsync(Gd, CancellationToken.None);

        var p = launcher.Last;
        Assert.True(p.Started);
        Assert.Equal(Exe, p.Info.FileName);
        Assert.Equal(Path.GetDirectoryName(Exe), p.Info.WorkingDirectory);
        Assert.Equal(["-5", "--set-ttl", "5", "--fdpi-manifest", "m"], p.Info.Arguments);
        Assert.True(engine.IsRunning);
        Assert.Same(Gd, engine.Current);
        Assert.Equal(EngineKind.GoodbyeDpi, engine.Kind);
    }

    [Fact]
    public async Task Start_WrongEngineKind_Throws()
    {
        var (engine, launcher, _) = Create();
        var z2 = Gd with { Id = "z2-x", Engine = EngineKind.Zapret2 };

        await Assert.ThrowsAsync<ArgumentException>(() => engine.StartAsync(z2, CancellationToken.None));
        Assert.Empty(launcher.Created);
    }

    [Fact]
    public async Task Start_WhileRunning_Throws()
    {
        var (engine, _, _) = Create();
        await engine.StartAsync(Gd, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.StartAsync(Gd, CancellationToken.None));
    }

    [Fact]
    public async Task Output_ParsedIntoEvents()
    {
        var (engine, launcher, events) = Create();
        await engine.StartAsync(Gd, CancellationToken.None);

        launcher.Last.Emit("lists loaded: generation 3, 10 hosts, 2 ips");
        launcher.Last.Emit("autohost blocked.example");
        launcher.Last.Emit("Filter activated, GoodbyeDPI is now running!");
        launcher.Last.EmitError("Error opening filter!");

        Assert.Equal(
            [
                new ListsLoaded(3, 10, 2),
                new AutoHost("blocked.example"),
                new EngineOutput("Filter activated, GoodbyeDPI is now running!", IsError: false),
                new EngineOutput("Error opening filter!", IsError: true),
            ],
            events.ToArray());
    }

    [Fact]
    public async Task UnexpectedExit_RaisesExited_NotRequested()
    {
        var (engine, launcher, events) = Create();
        await engine.StartAsync(Gd, CancellationToken.None);

        launcher.Last.Exit(3);

        Assert.False(engine.IsRunning);
        Assert.Null(engine.Current);
        Assert.Equal(new Exited(3, Requested: false), events.Last());
        Assert.True(launcher.Last.Disposed);
    }

    [Fact]
    public async Task Stop_KillsAndWaitsForExit()
    {
        var (engine, launcher, events) = Create();
        await engine.StartAsync(Gd, CancellationToken.None);

        await engine.StopAsync(CancellationToken.None);

        Assert.True(launcher.Last.Killed);
        Assert.False(engine.IsRunning);
        Assert.Equal(new Exited(-1, Requested: true), events.Last());
    }

    [Fact]
    public async Task Stop_WaitsUntilProcessActuallyExits()
    {
        var (engine, launcher, _) = Create();
        await engine.StartAsync(Gd, CancellationToken.None);
        launcher.Last.ExitOnKill = false;

        var stop = engine.StopAsync(CancellationToken.None);
        Assert.False(stop.IsCompleted);
        launcher.Last.Exit(1);
        await stop.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task Stop_HonoursCancellation()
    {
        var (engine, launcher, _) = Create();
        await engine.StartAsync(Gd, CancellationToken.None);
        launcher.Last.ExitOnKill = false;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.StopAsync(cts.Token));
    }

    [Fact]
    public async Task Stop_WhenNotRunning_IsNoOp()
    {
        var (engine, launcher, events) = Create();

        await engine.StopAsync(CancellationToken.None);

        Assert.Empty(launcher.Created);
        Assert.Empty(events);
    }

    [Fact]
    public async Task CanRestartAfterExit()
    {
        var (engine, launcher, _) = Create();
        await engine.StartAsync(Gd, CancellationToken.None);
        launcher.Last.Exit(1);

        await engine.StartAsync(Gd, CancellationToken.None);

        Assert.Equal(2, launcher.Created.Count);
        Assert.True(engine.IsRunning);
    }

    [Fact]
    public async Task LateEventsFromOldProcessAreIgnored()
    {
        var (engine, launcher, events) = Create();
        await engine.StartAsync(Gd, CancellationToken.None);
        var old = launcher.Last;
        old.Exit(1);
        await engine.StartAsync(Gd, CancellationToken.None);
        int before = events.Count;

        old.Emit("autohost late.example");
        old.Exit(2);

        Assert.Equal(before, events.Count);
        Assert.True(engine.IsRunning);
    }

    [Fact]
    public async Task DisposeStopsEngine()
    {
        var (engine, launcher, _) = Create();
        await engine.StartAsync(Gd, CancellationToken.None);

        await engine.DisposeAsync();

        Assert.True(launcher.Last.Killed);
        Assert.False(engine.IsRunning);
    }

    /// <summary>
    /// Exercises the real launcher with cmd.exe (never an engine binary): hidden start, stdout lines, exit code, onStarted hook.
    /// </summary>
    [Fact]
    public async Task SystemLauncher_RunsHarmlessProcess()
    {
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        int hookedPid = 0;
        var launcher = new SystemProcessLauncher(p => hookedPid = p.Id);
        var engine = new ProcessEngine(EngineKind.GoodbyeDpi, cmd,
            _ => ["/d", "/c", "echo lists loaded: generation 5, 1 hosts, 0 ips& echo autohost a.example& exit 7"], launcher);
        var events = new ConcurrentQueue<EngineEvent>();
        var exited = new TaskCompletionSource();
        engine.Event += e =>
        {
            events.Enqueue(e);
            if (e is Exited) exited.TrySetResult();
        };

        await engine.StartAsync(Gd, CancellationToken.None);
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.NotEqual(0, hookedPid);
        Assert.Contains(new ListsLoaded(5, 1, 0), events);
        Assert.Contains(new AutoHost("a.example"), events);
        Assert.Equal(new Exited(7, Requested: false), events.Last());
        Assert.False(engine.IsRunning);
    }
}
