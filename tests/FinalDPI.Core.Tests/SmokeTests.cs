namespace FinalDPI.Core.Tests;

public class SmokeTests
{
    [Fact]
    public void CoreAssemblyLoads() => Assert.NotNull(typeof(FinalDPI.Core.Marker).Assembly);
}
