using System.Diagnostics;

namespace FinalDPI.Service.Windows;

public sealed record CommandResult(int ExitCode, string Output);

/// <summary>Runs short-lived system tools (netsh, ipconfig, sc). Abstracted for tests.</summary>
public interface ICommandRunner
{
    CommandResult Run(string fileName, IReadOnlyList<string> args, TimeSpan? timeout = null);
}

public sealed class CommandRunner : ICommandRunner
{
    public CommandResult Run(string fileName, IReadOnlyList<string> args, TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {fileName}");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeout ?? TimeSpan.FromSeconds(30)))
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return new CommandResult(-1, "timeout");
        }
        return new CommandResult(p.ExitCode, stdout.Result + stderr.Result);
    }
}
