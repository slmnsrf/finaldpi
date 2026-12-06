using FinalDPI.Service.Windows;

namespace FinalDPI.Core.Tests.Service;

public class ScBinaryPathTests
{
    private const string QcOutput = """
        [SC] QueryServiceConfig SUCCESS

        SERVICE_NAME: WinDivert
                TYPE               : 1  KERNEL_DRIVER
                START_TYPE         : 4   DISABLED
                ERROR_CONTROL      : 1   NORMAL
                BINARY_PATH_NAME   : \??\C:\Program Files\FinalDPI\engine\goodbyedpi\WinDivert64.sys
                DISPLAY_NAME       : WinDivert
        """;

    [Fact]
    public void ParsesDriverPath() =>
        Assert.Equal(@"C:\Program Files\FinalDPI\engine\goodbyedpi\WinDivert64.sys", ScOutputParser.ParseBinaryPath(QcOutput));

    [Fact]
    public void MissingPath_IsNull() => Assert.Null(ScOutputParser.ParseBinaryPath("[SC] OpenService FAILED 1060"));

    [Theory]
    [InlineData(@"C:\Program Files\FinalDPI\engine\goodbyedpi\WinDivert64.sys", @"C:\Program Files\FinalDPI\", true)]
    [InlineData(@"C:\Program Files\FinalDPI\engine\zapret2\WinDivert64.sys", @"C:\Program Files\FinalDPI", true)]
    [InlineData(@"C:\SplitWire\goodbyedpi\WinDivert64.sys", @"C:\Program Files\FinalDPI\", false)]
    [InlineData(@"C:\Program Files\FinalDPI-other\WinDivert64.sys", @"C:\Program Files\FinalDPI\", false)]
    public void IsUnder(string path, string dir, bool expected) => Assert.Equal(expected, ScOutputParser.IsUnder(path, dir));
}
