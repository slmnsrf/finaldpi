using FinalDPI.Service.Windows;

namespace FinalDPI.Core.Tests.Service;

public class NetshCommandsTests
{
    [Fact]
    public void SetStatic_FirstSetThenAdd()
    {
        var cmds = NetshCommands.SetStatic("ipv4", 12, ["1.1.1.1", "8.8.8.8"]);
        Assert.Equal(["interface", "ipv4", "set", "dnsservers", "name=12", "source=static", "address=1.1.1.1", "register=none", "validate=no"], cmds[0]);
        Assert.Equal(["interface", "ipv4", "add", "dnsservers", "name=12", "address=8.8.8.8", "index=2", "validate=no"], cmds[1]);
    }

    [Fact]
    public void SetStatic_EmptyMeansDhcp() =>
        Assert.Equal(["interface", "ipv6", "set", "dnsservers", "name=4", "source=dhcp"], Assert.Single(NetshCommands.SetStatic("ipv6", 4, [])));

    [Theory]
    [InlineData("1.1.1.1,8.8.8.8", 2)]
    [InlineData("1.1.1.1 8.8.8.8", 2)]
    [InlineData("", 0)]
    [InlineData(null, 0)]
    public void ParseNameServer(string? value, int count) => Assert.Equal(count, NetshCommands.ParseNameServer(value).Count);
}
