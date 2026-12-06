using System.Net.NetworkInformation;
using System.Security.AccessControl;
using System.Security.Principal;
using FinalDPI.Core.Presets;
using FinalDPI.Core.Probing;

namespace FinalDPI.Service;

/// <summary>Network change notifications (health checks, ISP re-detection, retry on reconnect).</summary>
public interface INetworkMonitor
{
    /// <summary>Raised from any thread when addresses or availability change. Handlers must not block.</summary>
    event Action? Changed;

    /// <summary>True when Windows reports at least one usable network.</summary>
    bool IsAvailable { get; }
}

/// <summary>File-system permissions on <c>ProgramData\FinalDPI</c> (A17).</summary>
public interface IAclService
{
    /// <summary>Grants <paramref name="sid"/> read access to <paramref name="directory"/> and everything below it.</summary>
    void GrantRead(string directory, string sid);

    /// <summary>Makes <paramref name="file"/> SYSTEM + Administrators only (no inheritance).</summary>
    void RestrictToAdmins(string file);
}

/// <summary>Builds probe suites (Core <see cref="ProbeSuite"/>) for the enabled groups, and the cheap health probe.</summary>
public interface IProbeFactory
{
    /// <param name="mode">Test mode; user entries are probed in <see cref="TestMode.Full"/> only.</param>
    /// <param name="groups">Enabled target groups (A12).</param>
    /// <param name="userHosts">Host names from "Sitelerim".</param>
    ProbeSuite Suite(TestMode mode, IReadOnlySet<TargetGroup> groups, IReadOnlyList<string> userHosts);

    HealthProbe Health();

    /// <summary>DNS-free reachability check (well-known IPs over TLS) that tells a broken system DNS from an offline network.</summary>
    IpReachability IpReachabilityCheck();
}

/// <summary>Real probes: <see cref="StandardTargets"/> with the bundled sinkhole set.</summary>
public sealed class StandardProbeFactory(SinkholeSet sinkholes) : IProbeFactory
{
    public ProbeSuite Suite(TestMode mode, IReadOnlySet<TargetGroup> groups, IReadOnlyList<string> userHosts)
        => new(StandardTargets.Build(sinkholes, mode == TestMode.Full ? userHosts : null), groups);

    public HealthProbe Health() => StandardTargets.Health();

    public IpReachability IpReachabilityCheck() => IpReachability.Default();
}

/// <summary><see cref="NetworkChange"/> based monitor.</summary>
public sealed class WindowsNetworkMonitor : INetworkMonitor, IDisposable
{
    public WindowsNetworkMonitor()
    {
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
    }

    public event Action? Changed;

    public bool IsAvailable => NetworkInterface.GetIsNetworkAvailable();

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
    }

    private void OnAddressChanged(object? sender, EventArgs e) => Changed?.Invoke();

    private void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => Changed?.Invoke();
}

/// <summary>Windows ACLs via <see cref="FileSystemAclExtensions"/>.</summary>
public sealed class WindowsAclService : IAclService
{
    public void GrantRead(string directory, string sid)
    {
        var info = new DirectoryInfo(directory);
        info.Create();
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(sid),
            FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    public void RestrictToAdmins(string file)
    {
        var info = new FileInfo(file);
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var who in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(who, null), FileSystemRights.FullControl, AccessControlType.Allow));
        }

        info.SetAccessControl(security);
    }
}

/// <summary>No-op ACLs (tests, console runs outside ProgramData).</summary>
public sealed class NullAclService : IAclService
{
    public static NullAclService Instance { get; } = new();

    public void GrantRead(string directory, string sid)
    {
    }

    public void RestrictToAdmins(string file)
    {
    }
}

/// <summary>No network events (tests).</summary>
public sealed class NullNetworkMonitor : INetworkMonitor
{
    public static NullNetworkMonitor Instance { get; } = new();

    public event Action? Changed
    {
        add { }
        remove { }
    }

    public bool IsAvailable => true;
}
