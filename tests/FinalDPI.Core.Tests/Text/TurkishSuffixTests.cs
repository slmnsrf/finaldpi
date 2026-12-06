using FinalDPI.Core.Text;

namespace FinalDPI.Core.Tests.Text;

public class TurkishSuffixTests
{
    [Theory]
    [InlineData("14.35", "'e")] // otuz beş
    [InlineData("14.30", "'a")] // otuz
    [InlineData("14.00", "'e")] // on dört
    [InlineData("09.06", "'ya")] // altı
    [InlineData("10.40", "'a")] // kırk
    [InlineData("12.50", "'ye")] // elli
    [InlineData("13.02", "'ye")] // iki
    [InlineData("20.00", "'ye")] // yirmi
    [InlineData("10.00", "'a")] // on
    [InlineData("09.00", "'a")] // dokuz
    [InlineData("00.00", "'a")] // sıfır
    [InlineData("11.01", "'e")] // bir
    [InlineData("11.03", "'e")] // üç
    [InlineData("11.07", "'ye")] // yedi
    [InlineData("11.08", "'e")] // sekiz
    [InlineData("11.09", "'a")] // dokuz
    [InlineData("11.20", "'ye")] // yirmi
    [InlineData("14:35", "'e")]
    [InlineData("100", "'e")] // yüz
    [InlineData("1000", "'e")] // bin
    [InlineData("60", "'a")] // altmış
    public void Dative_FollowsPronunciation(string time, string expected) =>
        Assert.Equal(expected, TurkishSuffix.Dative(time));

    [Theory]
    [InlineData("Ocak", "'ta")]
    [InlineData("Şubat", "'ta")]
    [InlineData("Mart", "'ta")]
    [InlineData("Nisan", "'da")]
    [InlineData("Mayıs", "'ta")]
    [InlineData("Haziran", "'da")]
    [InlineData("Temmuz", "'da")]
    [InlineData("Ağustos", "'ta")]
    [InlineData("Eylül", "'de")]
    [InlineData("Ekim", "'de")]
    [InlineData("Kasım", "'da")]
    [InlineData("Aralık", "'ta")]
    public void Locative_Months(string month, string expected) =>
        Assert.Equal(expected, TurkishSuffix.Locative(month));

    [Fact]
    public void Dative_NoDigits_Throws() => Assert.Throws<FormatException>(() => TurkishSuffix.Dative("saat"));
}
