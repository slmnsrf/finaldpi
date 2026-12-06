using FinalDPI.Core.Engines;

namespace FinalDPI.Core.Tests.Engines;

public class EngineOutputParserTests
{
    [Theory]
    [InlineData("lists loaded: generation 7, 12 hosts, 3 ips", 7, 12, 3)]
    [InlineData("lists loaded: generation 1, 441765 hosts, 0 ips\r", 1, 441765, 0)]
    public void Parser_ListsLoaded(string line, int gen, int hosts, int ips) =>
        Assert.Equal(new ListsLoaded(gen, hosts, ips), EngineOutputParser.Parse(line));

    [Theory]
    [InlineData("autohost foo.com", "foo.com")]
    [InlineData("autohost Blocked.Example.COM\r", "blocked.example.com")]
    [InlineData("autohost xn--irket-n4a3e.com.tr", "xn--irket-n4a3e.com.tr")]
    public void Parser_AutoHost(string line, string host) =>
        Assert.Equal(new AutoHost(host), EngineOutputParser.Parse(line));

    [Theory]
    [InlineData(@"Loaded 12 hosts from C:\ProgramData\FinalDPI\lists\zapret\hosts.txt", @"C:\ProgramData\FinalDPI\lists\zapret\hosts.txt", 12, false)]
    [InlineData(@"Loaded 0 ip/subnets from C:\ProgramData\FinalDPI\lists\zapret\ips.txt", @"C:\ProgramData\FinalDPI\lists\zapret\ips.txt", 0, true)]
    public void Parser_Zapret2ListFileLoaded(string line, string path, int count, bool isIpset) =>
        Assert.Equal(new ListFileLoaded(path, count, isIpset), EngineOutputParser.Parse(line));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("GoodbyeDPI 0.2.3rc3: Passive DPI blocker and Active DPI circumvention utility")]
    [InlineData("Filter activated, GoodbyeDPI is now running!")]
    [InlineData("lists loaded: generation x, 1 hosts, 1 ips")]
    [InlineData("lists loaded: generation 1, 2 hosts")]
    [InlineData("autohost")]
    [InlineData("autohost foo.com extra")]
    [InlineData("autohost foo;rm.com")]
    [InlineData("autohost ../../etc")]
    [InlineData("xautohost foo.com")]
    [InlineData("Loading hostlist C:\\x\\hosts.txt")]
    [InlineData("lists loaded: generation 99999999999, 1 hosts, 1 ips")]
    public void Parser_IgnoresNoise(string line) => Assert.Null(EngineOutputParser.Parse(line));
}
