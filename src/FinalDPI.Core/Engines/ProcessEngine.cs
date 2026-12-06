using System.Diagnostics;
using FinalDPI.Core.Presets;

namespace FinalDPI.Core.Engines;

/// <summary>What to launch: executable, argv (passed verbatim, one element per argument) and working directory.</summary>
public sealed record EngineStartInfo(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory);

/// <summary>Creates engine processes; abstracted so <see cref="ProcessEngine"/> is testable without real engines.</summary>
public interface IProcessLauncher
{
    /// <summary>Prepares a process; it runs only after <see cref="IEngineProcess.Start"/>, so handlers can attach first.</summary>
    IEngineProcess Create(EngineStartInfo info);
}

/// <summary>A launched engine process. Events may be raised on any thread.</summary>
public interface IEngineProcess : IDisposable
{
    int Id { get; }

    /// <summary>One stdout line (without the line terminator).</summary>
    event Action<string>? OutputLine;

    /// <summary>One stderr line.</summary>
    event Action<string>? ErrorLine;

    /// <summary>Raised once, after the process exited and all its output lines were delivered.</summary>
    event Action<int>? Exited;

    void Start();

    /// <summary>Terminates the process (and its children). No-op if it already exited.</summary>
    void Kill();
}

/// <summary>
/// Real launcher on <see cref="Process"/>: hidden (<c>CreateNoWindow</c>, no shell), stdout/stderr redirected.
/// <paramref name="onStarted"/> runs right after start and before output is read; the Windows service uses it to put
/// the engine into a kill-on-close job object (<c>Service/Windows/JobObject.cs</c>) so engines die with the service.
/// Core itself makes no Windows API calls.
/// </summary>
public sealed class SystemProcessLauncher(Action<Process>? onStarted = null) : IProcessLauncher
{
    public IEngineProcess Create(EngineStartInfo info) => new SystemEngineProcess(info, onStarted);

    private sealed class SystemEngineProcess : IEngineProcess
    {
        private readonly Process _process;
        private readonly Action<Process>? _onStarted;
        private int _exitRaised;

        public SystemEngineProcess(EngineStartInfo info, Action<Process>? onStarted)
        {
            _onStarted = onStarted;
            var psi = new ProcessStartInfo
            {
                FileName = info.FileName,
                WorkingDirectory = info.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = false,
            };
            foreach (var a in info.Arguments)
                psi.ArgumentList.Add(a);
            _process = new Process { StartInfo = psi };
            _process.OutputDataReceived += (_, e) => { if (e.Data is not null) OutputLine?.Invoke(e.Data); };
            _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) ErrorLine?.Invoke(e.Data); };
        }

        public int Id => _process.Id;

        public event Action<string>? OutputLine;
        public event Action<string>? ErrorLine;
        public event Action<int>? Exited;

        public void Start()
        {
            _process.Start();
            try
            {
                _onStarted?.Invoke(_process);
            }
            catch
            {
                Kill();
                throw;
            }
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
            _ = WatchExitAsync();
        }

        private async Task WatchExitAsync()
        {
            // WaitForExitAsync also waits until redirected output reached EOF, so every line precedes Exited.
            await _process.WaitForExitAsync().ConfigureAwait(false);
            if (Interlocked.Exchange(ref _exitRaised, 1) == 0)
                Exited?.Invoke(_process.ExitCode);
        }

        public void Kill()
        {
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // already exited or never started
            }
        }

        public void Dispose() => _process.Dispose();
    }
}

/// <summary>
/// Supervises one engine process: starts it with <c>buildArgs(candidate)</c>, turns its output into
/// <see cref="EngineEvent"/>s and reports its exit. Restart decisions belong to the caller (<see cref="RestartPolicy"/>).
/// </summary>
public sealed class ProcessEngine : IEngine
{
    private readonly string _executablePath;
    private readonly Func<Candidate, IReadOnlyList<string>> _buildArgs;
    private readonly IProcessLauncher _launcher;
    private readonly object _gate = new();

    private Run? _run;

    /// <param name="kind">Engine this instance runs; candidates for another engine are rejected.</param>
    /// <param name="executablePath">Absolute path of goodbyedpi.exe / winws2.exe; its folder is the working directory.</param>
    /// <param name="buildArgs">Usually <c>c =&gt; EngineArgs.Build(c, paths, currentOptions)</c>.</param>
    /// <param name="launcher"><see cref="SystemProcessLauncher"/> in the service, a fake in tests.</param>
    public ProcessEngine(EngineKind kind, string executablePath, Func<Candidate, IReadOnlyList<string>> buildArgs, IProcessLauncher launcher)
    {
        Kind = kind;
        _executablePath = executablePath;
        _buildArgs = buildArgs;
        _launcher = launcher;
    }

    public EngineKind Kind { get; }

    public bool IsRunning
    {
        get { lock (_gate) return _run is not null; }
    }

    /// <summary>The candidate the running process was started with; null when stopped.</summary>
    public Candidate? Current
    {
        get { lock (_gate) return _run?.Candidate; }
    }

    public event Action<EngineEvent>? Event;

    public Task StartAsync(Candidate c, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        if (c.Engine != Kind)
            throw new ArgumentException($"Candidate {c.Id} is for {c.Engine}, this engine is {Kind}.", nameof(c));
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_run is not null)
                throw new InvalidOperationException($"{Kind} is already running.");

            var info = new EngineStartInfo(_executablePath, _buildArgs(c).ToArray(),
                Path.GetDirectoryName(_executablePath) ?? Environment.CurrentDirectory);
            var process = _launcher.Create(info);
            var run = new Run(c, process);
            process.OutputLine += line => OnLine(run, line, isError: false);
            process.ErrorLine += line => OnLine(run, line, isError: true);
            process.Exited += code => OnExited(run, code);
            _run = run;
            try
            {
                process.Start();
            }
            catch
            {
                _run = null;
                process.Dispose();
                throw;
            }
        }
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        Run? run;
        lock (_gate)
        {
            run = _run;
            if (run is null)
                return;
            run.StopRequested = true;
        }
        run.Process.Kill();
        await run.ExitedTask.WaitAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await StopAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // the process did not exit in time; nothing more can be done here
        }
    }

    private void OnLine(Run run, string line, bool isError)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_run, run))
                return; // late output from a previous process
        }
        Event?.Invoke(EngineOutputParser.Parse(line) ?? new EngineOutput(line, isError));
    }

    private void OnExited(Run run, int code)
    {
        bool requested;
        lock (_gate)
        {
            if (!ReferenceEquals(_run, run))
                return;
            _run = null;
            requested = run.StopRequested;
        }
        run.Process.Dispose();
        try
        {
            Event?.Invoke(new Exited(code, requested));
        }
        finally
        {
            run.MarkExited();
        }
    }

    private sealed class Run(Candidate candidate, IEngineProcess process)
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Candidate Candidate { get; } = candidate;
        public IEngineProcess Process { get; } = process;
        public bool StopRequested { get; set; }
        public Task ExitedTask => _exited.Task;
        public void MarkExited() => _exited.TrySetResult();
    }
}
