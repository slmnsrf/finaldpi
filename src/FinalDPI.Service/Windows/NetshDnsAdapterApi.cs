using System.Net.NetworkInformation;
using System.Net.Sockets;
using FinalDPI.Core.Dns;
using Microsoft.Win32;

namespace FinalDPI.Service.Windows;

/// <summary>Builds the exact netsh command lines; pure, unit-tested.</summary>
public static class NetshCommands
{
    public static IReadOnlyList<IReadOnlyList<string>> SetStatic(string family, int ifIndex, IReadOnlyList<string> servers)
    {
        if (servers.Count == 0) return [SetDhcp(family, ifIndex)];
        var cmds = new List<IReadOnlyList<string>>
        {
            new[] { "interface", family, "set", "dnsservers", $"name={ifIndex}", "source=static", $"address={servers[0]}", "register=none", "validate=no" },
        };
        for (var i = 1; i < servers.Count; i++)
            cmds.Add(new[] { "interface", family, "add", "dnsservers", $"name={ifIndex}", $"address={servers[i]}", $"index={i + 1}", "validate=no" });
        return cmds;
    }

    public static IReadOnlyList<string> SetDhcp(string family, int ifIndex) =>
        new[] { "interface", family, "set", "dnsservers", $"name={ifIndex}", "source=dhcp" };

    /// <summary>Parses a registry NameServer value ("1.1.1.1,8.8.8.8" or space separated).</summary>
    public static IReadOnlyList<string> ParseNameServer(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>Windows adapter DNS access: reads via NetworkInterface + registry, writes via netsh.</summary>
public sealed class NetshDnsAdapterApi(ICommandRunner runner) : IDnsAdapterApi
{
    private const string V4Key = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\";
    private const string V6Key = @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces\";

    public IReadOnlyList<AdapterDnsSnapshot> ReadActive()
    {
        var result = new List<AdapterDnsSnapshot>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var props = nic.GetIPProperties();
            if (!props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork || g.Address.AddressFamily == AddressFamily.InterNetworkV6)) continue;
            if (!nic.Supports(NetworkInterfaceComponent.IPv4)) continue;
            var index = props.GetIPv4Properties().Index;
            var v4 = NetshCommands.ParseNameServer(ReadNameServer(V4Key, nic.Id));
            var v6 = NetshCommands.ParseNameServer(ReadNameServer(V6Key, nic.Id));
            result.Add(new AdapterDnsSnapshot(nic.Id, index, nic.Name, v4, v4.Count == 0, v6, v6.Count == 0));
        }
        return result;
    }

    public void SetStatic(AdapterDnsSnapshot adapter, IReadOnlyList<string> v4, IReadOnlyList<string> v6)
    {
        foreach (var cmd in NetshCommands.SetStatic("ipv4", adapter.InterfaceIndex, v4)) RunOrThrow(cmd);
        // IPv6 may be disabled on the adapter: not fatal, IPv4 is decisive.
        foreach (var cmd in NetshCommands.SetStatic("ipv6", adapter.InterfaceIndex, v6)) runner.Run("netsh.exe", cmd);
    }

    public void Restore(AdapterDnsSnapshot original)
    {
        if (original.V4Dhcp) RunOrThrow(NetshCommands.SetDhcp("ipv4", original.InterfaceIndex));
        else foreach (var cmd in NetshCommands.SetStatic("ipv4", original.InterfaceIndex, original.V4)) RunOrThrow(cmd);

        if (original.V6Dhcp) runner.Run("netsh.exe", NetshCommands.SetDhcp("ipv6", original.InterfaceIndex));
        else foreach (var cmd in NetshCommands.SetStatic("ipv6", original.InterfaceIndex, original.V6)) runner.Run("netsh.exe", cmd);
    }

    public void FlushCache() => runner.Run("ipconfig.exe", ["/flushdns"]);

    private void RunOrThrow(IReadOnlyList<string> args)
    {
        var r = runner.Run("netsh.exe", args);
        if (r.ExitCode != 0) throw new InvalidOperationException($"netsh {string.Join(' ', args)} failed: {r.Output.Trim()}");
    }

    private static string? ReadNameServer(string baseKey, string id)
    {
        using var k = Registry.LocalMachine.OpenSubKey(baseKey + id);
        return k?.GetValue("NameServer") as string;
    }
}
