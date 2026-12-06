using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FinalDPI.App.Services;

/// <summary>What the Windows service manager says about the FinalDPI service.</summary>
public enum ServiceRunState
{
    /// <summary>Could not be determined (access denied, SCM error). The UI keeps reconnecting.</summary>
    Unknown,
    Running,
    Pending,

    /// <summary>Confirmed stopped: only now is "Hizmeti başlat" offered (Astra review #3).</summary>
    Stopped,
    NotInstalled,
}

/// <summary>Queries and starts the FinalDPI Windows service. Separate from the pipe so the demo can fake it.</summary>
public interface IServiceHost
{
    ServiceRunState Query();

    /// <summary>Runs <c>sc start FinalDPI</c> elevated (one UAC prompt). False when the user declined.</summary>
    Task<bool> StartElevatedAsync();
}

/// <summary>Real implementation: SCM query (read-only, no elevation) and <c>runas</c> for the start.</summary>
public sealed class WindowsServiceHost : IServiceHost
{
    public const string ServiceName = "FinalDPI";

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorCancelled = 1223;

    public ServiceRunState Query()
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return ServiceRunState.Unknown;
        try
        {
            var svc = OpenServiceW(scm, ServiceName, ServiceQueryStatus);
            if (svc == IntPtr.Zero)
            {
                return Marshal.GetLastWin32Error() == ErrorServiceDoesNotExist ? ServiceRunState.NotInstalled : ServiceRunState.Unknown;
            }

            try
            {
                if (!QueryServiceStatus(svc, out var status)) return ServiceRunState.Unknown;
                return status.CurrentState switch
                {
                    1 => ServiceRunState.Stopped,
                    4 => ServiceRunState.Running,
                    _ => ServiceRunState.Pending,
                };
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public async Task<bool> StartElevatedAsync()
    {
        var sc = Path.Combine(Environment.SystemDirectory, "sc.exe");
        var info = new ProcessStartInfo(sc, $"start {ServiceName}")
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var p = Process.Start(info);
            if (p is null) return false;
            await p.WaitForExitAsync().ConfigureAwait(false);
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusNative
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatusNative status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
