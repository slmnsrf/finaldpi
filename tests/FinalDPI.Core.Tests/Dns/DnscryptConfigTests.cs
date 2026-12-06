using FinalDPI.Core.Dns;

namespace FinalDPI.Core.Tests.Dns;

public class DnscryptConfigTests
{
    [Fact]
    public void Stamp_MatchesPublishedCloudflareStamp()
    {
        // From DNSCrypt's public-resolvers list ("cloudflare").
        Assert.Equal(
            "sdns://AgcAAAAAAAAABzEuMC4wLjEAEmRucy5jbG91ZGZsYXJlLmNvbQovZG5zLXF1ZXJ5",
            DnsStamp.Doh("1.0.0.1", "dns.cloudflare.com", "/dns-query",
                DnsStamp.Props.Dnssec | DnsStamp.Props.NoLog | DnsStamp.Props.NoFilter));
    }

    [Theory]
    [InlineData(DnsChoice.Cloudflare, "fdpi-cloudflare-1")]
    [InlineData(DnsChoice.Google, "fdpi-google-1")]
    [InlineData(DnsChoice.AdGuard, "fdpi-adguard-1")]
    public void Render_BuiltIn(DnsChoice choice, string server)
    {
        var toml = DnscryptConfig.Render(choice, null);
        Assert.Contains("listen_addresses = ['127.0.0.1:53', '[::1]:53']", toml);
        Assert.Contains($"[static.'{server}']", toml);
        Assert.DoesNotContain("[sources", toml); // no resolver-list download
    }

    [Theory]
    [InlineData("https://dns.quad9.net/dns-query")]
    [InlineData("https://1.1.1.1/dns-query")]
    [InlineData("https://doh.example.org:8443/q")]
    [InlineData("9.9.9.9")]
    [InlineData("2620:fe::fe")]
    public void Custom_Valid(string value)
    {
        Assert.Null(DnscryptConfig.ValidateCustom(value));
        Assert.Contains("[static.'fdpi-custom']", DnscryptConfig.Render(DnsChoice.Custom, value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://dns.quad9.net/dns-query")]
    [InlineData("ftp://x")]
    [InlineData("1.2.3")]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("https://user:pw@x.org/dns-query")]
    [InlineData("https://x.org/dns-query?dns=1")]
    [InlineData("https://x.org/a'b")]
    public void Custom_RejectsJunk(string value)
    {
        Assert.NotNull(DnscryptConfig.ValidateCustom(value));
        Assert.Throws<ArgumentException>(() => DnscryptConfig.Render(DnsChoice.Custom, value));
    }

    [Theory]
    [InlineData(DnsChoice.Keep)]
    [InlineData(DnsChoice.Automatic)]
    public void Render_RejectsNonResolverChoices(DnsChoice c) =>
        Assert.Throws<ArgumentException>(() => DnscryptConfig.Render(c, null));

    [Fact]
    public void Query_BuildAndMatch()
    {
        var q = DnsQuery.Build(0x1234, "discord.com");
        Assert.Equal(0x12, q[0]);
        Assert.Equal(0x34, q[1]);
        Assert.Equal(1, q[5]); // QDCOUNT

        var resp = (byte[])q.Clone();
        resp[2] = 0x81; resp[3] = 0x80; resp[7] = 1; // QR, RD, RA, NOERROR, ANCOUNT=1
        Assert.True(DnsQuery.IsAnswerFor(resp, 0x1234));
        Assert.False(DnsQuery.IsAnswerFor(resp, 0x9999));

        resp[3] = 0x83; // NXDOMAIN
        Assert.False(DnsQuery.IsAnswerFor(resp, 0x1234));
    }
}
