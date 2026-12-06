using System.Diagnostics;
using System.Net;
using FinalDPI.Core.Dns;

namespace FinalDPI.Service.Windows;

/// <summary>Runs the bundled dnscrypt-proxy.exe as a child process of the service.</summary>
public sealed class DnscryptResolverHost(string exePath, ICommandRunner runner, Action<Process>? onStarted = null) : IResolverHost, IDisposable
{
    private Process? _process;

    /// <summary>Raised when the resolver exits without being asked to (DnsManager restores the user's DNS).</summary>
    public event Action? UnexpectedExit;

    public bool IsRunning => _process is { HasExited: false };

    public Task<bool> CheckConfigAsync(string configPath, CancellationToken ct) =>
        Task.Run(() => runner.Run(exePath, ["-check", "-config", configPath], TimeSpan.FromSeconds(15)).ExitCode == 0, ct);

    public Task StartAsync(string configPath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(configPath)!,
        };
        psi.ArgumentList.Add("-config");
        psi.ArgumentList.Add(configPath);
        var p = Process.Start(psi) ?? throw new InvalidOperationException("dnscrypt-proxy did not start");
        p.EnableRaisingEvents = true;
        p.Exited += (_, _) => { if (ReferenceEquals(_process, p)) UnexpectedExit?.Invoke(); };
        _process = p;
        onStarted?.Invoke(p);
        return Task.Delay(TimeSpan.FromMilliseconds(500), ct); // listener bind
    }

    public async Task StopAsync(CancellationToken ct)
    {
        var p = _process;
        _process = null;
        if (p is null) return;
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                await p.WaitForExitAsync(ct);
            }
        }
        catch (InvalidOperationException) { }
        finally { p.Dispose(); }
    }

    public Task<bool> AnswersAsync(IPAddress server, string name, TimeSpan timeout, CancellationToken ct) =>
        DnsQuery.AnswersAsync(server, name, timeout, ct);

    public void Dispose() => StopAsync(CancellationToken.None).GetAwaiter().GetResult();
}
