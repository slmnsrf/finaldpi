using FinalDPI.Core.Lists;

namespace FinalDPI.Core.Tests.Lists;

public class EntryParserTests
{
    [Theory]
    [InlineData("https://Discord.com/app?x=1", EntryKind.Domain, "discord.com")]
    [InlineData(" discord.com. ", EntryKind.Domain, "discord.com")]
    [InlineData("*.foo.com", EntryKind.Domain, "foo.com")]
    [InlineData("^foo.com", EntryKind.ExactDomain, "^foo.com")]
    [InlineData("^FOO.com.", EntryKind.ExactDomain, "^foo.com")]
    [InlineData("discord.com:443", EntryKind.Domain, "discord.com")]
    [InlineData("http://user@cdn.Discord.com:8080/x#frag", EntryKind.Domain, "cdn.discord.com")]
    [InlineData("discord.com/app", EntryKind.Domain, "discord.com")]
    // Turkish-aware: İ is the capital of i, so ŞİRKET -> şirket -> punycode.
    [InlineData("ŞİRKET.com.tr", EntryKind.Domain, "xn--irket-idb.com.tr")]
    [InlineData("xn--irket-idb.com.tr", EntryKind.Domain, "xn--irket-idb.com.tr")]
    [InlineData("1.2.3.4:443", EntryKind.IpAddress, "1.2.3.4")]
    [InlineData(" 1.2.3.4 ", EntryKind.IpAddress, "1.2.3.4")]
    [InlineData("[2606:4700::1111]:443", EntryKind.IpAddress, "2606:4700::1111")]
    [InlineData("2606:4700:0::1111", EntryKind.IpAddress, "2606:4700::1111")]
    [InlineData("::ffff:1.2.3.4", EntryKind.IpAddress, "1.2.3.4")]
    [InlineData("10.0.0.0/8", EntryKind.Cidr, "10.0.0.0/8")]
    [InlineData("10.0.0.1/8", EntryKind.Cidr, "10.0.0.0/8")]
    [InlineData("2606:4700::/32", EntryKind.Cidr, "2606:4700::/32")]
    [InlineData("2606:4700:ffff::1/32", EntryKind.Cidr, "2606:4700::/32")]
    [InlineData("162.159.130.1/19", EntryKind.Cidr, "162.159.128.0/19")]
    public void Parse_Normalises(string input, EntryKind kind, string expected)
    {
        var r = EntryParser.Parse(input);

        Assert.Null(r.Error);
        Assert.NotNull(r.Entry);
        Assert.Equal(kind, r.Entry!.Kind);
        Assert.Equal(expected, r.Entry.Value);
        Assert.Equal(input, r.Input);
    }

    [Theory]
    [InlineData("", ParseError.Empty)]
    [InlineData("   ", ParseError.Empty)]
    [InlineData("com", ParseError.BareTopLevelDomain)]
    [InlineData("*.com", ParseError.BareTopLevelDomain)]
    [InlineData("localhost", ParseError.Localhost)]
    [InlineData("LOCALHOST.", ParseError.Localhost)]
    [InlineData("foo.localhost", ParseError.Localhost)]
    [InlineData("0.0.0.0/0", ParseError.TooBroad)]
    [InlineData("::/0", ParseError.TooBroad)]
    [InlineData("1.0.0.0/7", ParseError.TooBroad)]
    [InlineData("2000::/15", ParseError.TooBroad)]
    [InlineData("hello world", ParseError.NotADomainOrIp)]
    [InlineData("foo..com", ParseError.NotADomainOrIp)]
    [InlineData("-foo.com", ParseError.NotADomainOrIp)]
    [InlineData("foo_bar.com", ParseError.NotADomainOrIp)]
    [InlineData("1.2.3", ParseError.NotADomainOrIp)]
    [InlineData("1.2.3.4.5", ParseError.NotADomainOrIp)]
    [InlineData("256.1.1.1", ParseError.NotADomainOrIp)]
    [InlineData("10.0.0.0/33", ParseError.NotADomainOrIp)]
    [InlineData("1.2.3.4:abc", ParseError.NotADomainOrIp)]
    [InlineData("^*.foo.com", ParseError.NotADomainOrIp)]
    [InlineData("xn--zz.com", ParseError.NotADomainOrIp)]
    [InlineData("foo.com\nbar.com", ParseError.NotADomainOrIp)]
    [InlineData("fe80::1%12", ParseError.NotADomainOrIp)]
    public void Parse_Rejects(string input, ParseError expected)
    {
        var r = EntryParser.Parse(input);

        Assert.Null(r.Entry);
        Assert.Equal(expected, r.Error);
    }

    [Fact]
    public void Parse_254CharDomain_TooLong()
    {
        // 4 labels of 62 chars + 3 dots = 251, plus ".com" = 255 > 253
        var label = new string('a', 62);
        var domain = $"{label}.{label}.{label}.{label}.co";
        Assert.Equal(254, domain.Length);

        Assert.Equal(ParseError.TooLong, EntryParser.Parse(domain).Error);
    }

    [Fact]
    public void Parse_253CharDomain_Accepted()
    {
        var label = new string('a', 62);
        var domain = $"{label}.{label}.{label}.{label}.c";
        Assert.Equal(253, domain.Length);

        Assert.NotNull(EntryParser.Parse(domain).Entry);
    }

    [Fact]
    public void Parse_LabelOver63_TooLong()
    {
        var domain = new string('a', 64) + ".com";

        Assert.Equal(ParseError.TooLong, EntryParser.Parse(domain).Error);
    }

    [Fact]
    public void ParseMany_CollapsesDuplicatesAndSkipsBlanks()
    {
        var results = EntryParser.ParseMany("a.com\nb.com\na.com\n\njunk junk");

        var ok = results.Where(r => r.Entry is not null).Select(r => r.Entry!.Value).ToList();
        var errors = results.Where(r => r.Error is not null).ToList();
        Assert.Equal(["a.com", "b.com"], ok);
        Assert.Single(errors);
        Assert.Equal("junk junk", errors[0].Input);
        Assert.Equal(ParseError.NotADomainOrIp, errors[0].Error);
        Assert.Equal(3, results.Count);
    }

    [Fact]
    public void ParseMany_HandlesCrLfAndComments()
    {
        var results = EntryParser.ParseMany("# my list\r\nA.com\r\n  \r\nhttps://a.com/x\r\n1.2.3.4");

        Assert.Equal(["a.com", "1.2.3.4"], results.Select(r => r.Entry!.Value));
    }

    [Fact]
    public void Entry_Covers_ParentDomainAndCidr()
    {
        var parent = EntryParser.Parse("foo.com").Entry!;
        var exact = EntryParser.Parse("^foo.com").Entry!;
        var child = EntryParser.Parse("a.foo.com").Entry!;
        var lookalike = EntryParser.Parse("notfoo.com").Entry!;
        var net = EntryParser.Parse("10.0.0.0/8").Entry!;
        var ip = EntryParser.Parse("10.1.2.3").Entry!;
        var subnet = EntryParser.Parse("10.1.0.0/16").Entry!;
        var otherIp = EntryParser.Parse("11.0.0.1").Entry!;

        Assert.True(parent.Covers(child));
        Assert.True(parent.Covers(exact));
        Assert.True(parent.Covers(parent));
        Assert.False(parent.Covers(lookalike));
        Assert.False(exact.Covers(parent)); // exact excludes only foo.com, not its subdomains
        Assert.True(exact.Covers(exact));
        Assert.False(exact.Covers(child));
        Assert.True(net.Covers(ip));
        Assert.True(net.Covers(subnet));
        Assert.False(subnet.Covers(net));
        Assert.False(net.Covers(otherIp));
        Assert.False(net.Covers(parent));
    }
}
