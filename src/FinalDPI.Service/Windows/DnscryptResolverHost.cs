using System.Diagnostics;
using System.Net;
using FinalDPI.Core.Dns;

namespace FinalDPI.Service.Windows;

/// <summary>Runs the bundled dnscrypt-proxy.exe as a child process of the service.</summary>
public sealed class DnscryptResolverHost(string exePath, ICommandRunner runner, Action<Process>? onStarted = null, Action<string>? log = null) : IResolverHost, IDisposable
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
            // Field bug (first install): started from the LocalSystem service with no console and no std handles,
            // dnscrypt-proxy exits at once. Redirecting gives it valid handles; its log goes to the service log.
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        psi.ArgumentList.Add("-config");
        psi.ArgumentList.Add(configPath);
        var p = Process.Start(psi) ?? throw new InvalidOperationException("dnscrypt-proxy did not start");
        p.EnableRaisingEvents = true;
        p.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log?.Invoke(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log?.Invoke(e.Data); };
        p.Exited += (_, _) =>
        {
            log?.Invoke($"dnscrypt-proxy exited ({SafeExitCode(p)})");
            if (ReferenceEquals(_process, p)) UnexpectedExit?.Invoke();
        };
        _process = p;
        onStarted?.Invoke(p);
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return Task.CompletedTask; // readiness is polled by DnsManager
    }

    private static string SafeExitCode(Process p)
    {
        try { return p.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture); }
        catch (InvalidOperationException) { return "?"; }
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
