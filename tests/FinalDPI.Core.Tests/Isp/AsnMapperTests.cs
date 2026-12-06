using FinalDPI.Core.Isp;
using FinalDPI.Core.Tests.Presets;

namespace FinalDPI.Core.Tests.Isp;

public class AsnMapperTests
{
    private static AsnMapper Repo() => AsnMapper.Load(PresetTestSupport.RepoPresetsDir());

    [Theory]
    [InlineData(9121, IspId.TurkTelekom)]
    [InlineData(47331, IspId.TurkTelekom)]
    [InlineData(34984, IspId.Superonline)]
    [InlineData(15924, IspId.Vodafone)]
    [InlineData(8386, IspId.Vodafone)]
    [InlineData(47524, IspId.Kablonet)]
    [InlineData(20978, IspId.TelekomMobil)]
    [InlineData(16135, IspId.TurkcellMobil)]
    [InlineData(15897, IspId.VodafoneMobil)]
    public void Map_ByAsn(int asn, IspId expected) => Assert.Equal(expected, Repo().Map(asn, org: null));

    [Fact]
    public void Map_AsnWinsOverOrg() =>
        // AS15897 is Vodafone's mobile network even though "vodafone" alone maps to the fixed-line profile.
        Assert.Equal(IspId.VodafoneMobil, Repo().Map(15897, "Vodafone Turkey"));

    [Theory]
    [InlineData("AS34984 Superonline Iletisim", IspId.Superonline)]
    [InlineData("Turkcell Superonline", IspId.Superonline)]
    [InlineData("Turk Telekomunikasyon Anonim Sirketi", IspId.TurkTelekom)]
    [InlineData("Türk Telekom", IspId.TurkTelekom)]
    [InlineData("TTNET A.S.", IspId.TurkTelekom)]
    [InlineData("TT Mobil Iletisim Hizmetleri A.S", IspId.TelekomMobil)]
    [InlineData("TT_Mobil", IspId.TelekomMobil)]
    [InlineData("Avea Iletisim", IspId.TelekomMobil)]
    [InlineData("TURKCELL ILETISIM HIZMETLERI A.S.", IspId.TurkcellMobil)]
    [InlineData("Turksat Uydu Haberlesme Kablo TV", IspId.Kablonet)]
    [InlineData("TÜRKSAT KABLONET", IspId.Kablonet)]
    [InlineData("Vodafone Net Iletisim Hizmetler AS", IspId.Vodafone)]
    public void Map_ByOrgKeyword(string org, IspId expected) => Assert.Equal(expected, Repo().Map(asn: 64512, org));

    [Theory]
    [InlineData(null, null)]
    [InlineData(12735, "TurkNet Iletisim Hizmetleri A.S.")]
    [InlineData(13335, "Cloudflare, Inc.")]
    [InlineData(null, "")]
    public void Map_Unknown(int? asn, string? org) => Assert.Equal(IspId.Unknown, Repo().Map(asn, org));

    [Fact]
    public void Load_RejectsUnknownIspName()
    {
        using var dir = new PresetTempDir();
        dir.Write(AsnMapper.FileName, """{ "asns": [ { "asn": 1, "isp": "Nope" } ] }""");

        Assert.Throws<InvalidDataException>(() => AsnMapper.Load(dir.Path));
    }

    [Fact]
    public void DisplayNames_CoverEveryIsp()
    {
        foreach (var isp in Enum.GetValues<IspId>())
            Assert.False(string.IsNullOrWhiteSpace(IspProfile.DisplayName(isp)));
        Assert.Equal("Türk Telekom", IspProfile.DisplayName(IspId.TurkTelekom));
    }
}
