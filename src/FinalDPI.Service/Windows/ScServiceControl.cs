using System.ComponentModel;
using System.Diagnostics;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using FinalDPI.Core.Engines;

namespace FinalDPI.Service.Windows;

/// <summary>Raw result of one <c>sc.exe</c> invocation.</summary>
public readonly record struct ScOutput(int ExitCode, string Text);

/// <summary>
/// Windows <see cref="IServiceControl"/>: <see cref="ServiceController"/> for ordinary services and stop requests,
/// <c>sc.exe query</c> (parsed by <see cref="ScOutputParser"/>) for kernel drivers such as WinDivert,
/// and <c>sc.exe delete</c> for deletion (ServiceController has no delete).
/// </summary>
public sealed partial class ScServiceControl : IServiceControl
{
    public static readonly IReadOnlySet<string> DefaultDriverNames =
        new HashSet<string>(["WinDivert", "WinDivert1.4", "WinDivert14"], StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan ScTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<IReadOnlyList<string>, ScOutput> _runSc;
    private readonly IReadOnlySet<string> _driverNames;

    public ScServiceControl()
        : this(RunScExe)
    {
    }

    /// <param name="runSc">Runs sc.exe with the given arguments; injectable so tests never call the real tool.</param>
    internal ScServiceControl(Func<IReadOnlyList<string>, ScOutput> runSc, IReadOnlySet<string>? driverNames = null)
    {
        _runSc = runSc;
        _driverNames = driverNames ?? DefaultDriverNames;
    }

    public ServiceState Query(string name)
    {
        Validate(name);
        if (_driverNames.Contains(name))
        {
            var o = _runSc(["query", name]);
            return ScOutputParser.ParseQuery(o.ExitCode, o.Text);
        }

        using var controller = new ServiceController(name);
        try
        {
            return Map(controller.Status);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: ScOutputParser.ErrorServiceDoesNotExist })
        {
            return ServiceState.Absent;
        }
    }

    /// <summary>True when the service's binary lives under <paramref name="directory"/> (e.g. our own WinDivert64.sys).</summary>
    public bool IsDriverFrom(string name, string directory)
    {
        Validate(name);
        var o = _runSc(["qc", name]);
        return o.ExitCode == 0 && ScOutputParser.ParseBinaryPath(o.Text) is { } path && ScOutputParser.IsUnder(path, directory);
    }

    public void Stop(string name)
    {
        Validate(name);
        using var controller = new ServiceController(name);
        controller.Stop();
    }

    public void Start(string name)
    {
        Validate(name);
        using var controller = new ServiceController(name);
        controller.Start();
    }

    public void Delete(string name)
    {
        Validate(name);
        var o = _runSc(["delete", name]);
        ScOutputParser.CheckDelete(o.ExitCode, o.Text);
    }

    internal static ServiceState Map(ServiceControllerStatus status) => status switch
    {
        ServiceControllerStatus.Stopped => ServiceState.Stopped,
        ServiceControllerStatus.StartPending => ServiceState.StartPending,
        ServiceControllerStatus.StopPending => ServiceState.StopPending,
        _ => ServiceState.Running, // Running, Paused, PausePending, ContinuePending: still loaded
    };

    private static void Validate(string name)
    {
        if (string.IsNullOrEmpty(name) || !ServiceNameRegex().IsMatch(name))
        {
            throw new ArgumentException($"Invalid service name '{name}'.", nameof(name));
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,255}$")]
    private static partial Regex ServiceNameRegex();

    private static ScOutput RunScExe(IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("sc.exe did not start");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(ScTimeout))
        {
            p.Kill();
            throw new InvalidOperationException("sc.exe timed out");
        }

        return new ScOutput(p.ExitCode, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult());
    }
}

/// <summary>
/// Pure parser for <c>sc.exe</c> output. Relies only on numeric codes (<c>STATE : 4</c>, <c>FAILED 1060</c>),
/// which stay the same on localised (e.g. Turkish) Windows.
/// </summary>
public static partial class ScOutputParser
{
    public const int ErrorServiceDoesNotExist = 1060;
    public const int ErrorServiceMarkedForDelete = 1072;

    /// <summary>BINARY_PATH_NAME from <c>sc qc</c>, without a leading <c>\??\</c> and quotes; null if missing.</summary>
    public static string? ParseBinaryPath(string? output)
    {
        foreach (var raw in (output ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("BINARY_PATH_NAME", StringComparison.OrdinalIgnoreCase)) continue;
            var colon = line.IndexOf(':');
            if (colon < 0) return null;
            var path = line[(colon + 1)..].Trim().Trim('"');
            if (path.StartsWith(@"\??\", StringComparison.Ordinal)) path = path[4..];
            return path.Length == 0 ? null : path;
        }

        return null;
    }

    public static bool IsUnder(string path, string directory)
    {
        var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(dir, StringComparison.OrdinalIgnoreCase);
    }

    public static ServiceState ParseQuery(int exitCode, string output)
    {
        var state = StateRegex().Match(output ?? "");
        if (state.Success)
        {
            return int.Parse(state.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) switch
            {
                1 => ServiceState.Stopped,
                2 => ServiceState.StartPending,
                3 => ServiceState.StopPending,
                4 or 5 or 6 or 7 => ServiceState.Running,
                var n => throw new InvalidOperationException($"sc query: unknown state {n}"),
            };
        }

        if (exitCode == ErrorServiceDoesNotExist || ErrorCode(output) == ErrorServiceDoesNotExist)
        {
            return ServiceState.Absent;
        }

        throw new InvalidOperationException($"sc query failed (exit {exitCode}): {Trim(output)}");
    }

    /// <summary>Accepts success, "already marked for deletion" and "does not exist"; throws otherwise.</summary>
    public static void CheckDelete(int exitCode, string output)
    {
        var code = exitCode != 0 ? exitCode : ErrorCode(output) ?? 0;
        if (code is 0 or ErrorServiceMarkedForDelete or ErrorServiceDoesNotExist)
        {
            return;
        }

        throw new InvalidOperationException($"sc delete failed (code {code}): {Trim(output)}");
    }

    private static int? ErrorCode(string? output)
    {
        var m = FailedRegex().Match(output ?? "");
        return m.Success ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    private static string Trim(string? s) => (s ?? "").Trim().ReplaceLineEndings(" ");

    [GeneratedRegex(@"^\s*STATE\s*:\s*(\d+)", RegexOptions.Multiline)]
    private static partial Regex StateRegex();

    // "[SC] EnumQueryServicesStatus:OpenService FAILED 1060:" (the word FAILED may be localised; the code is not)
    [GeneratedRegex(@"^\[SC\][^\r\n]*?\s(\d+):", RegexOptions.Multiline)]
    private static partial Regex FailedRegex();
}
