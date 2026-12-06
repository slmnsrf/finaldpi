using FinalDPI.Core.Engines;
using FinalDPI.Core.Presets;
using FinalDPI.Service;

namespace FinalDPI.Core.Tests.Service;

public class MethodNameTests
{
    private static Candidate C(string id, EngineKind e) => new(id, e, [], [], false, false, 1, true);

    [Theory]
    [InlineData("gd-standard", "GoodbyeDPI · Standart")]
    [InlineData("gd-07", "GoodbyeDPI · 7")]
    public void GoodbyeDpi(string id, string expected) => Assert.Equal(expected, Supervisor.DisplayName(C(id, EngineKind.GoodbyeDpi)));

    [Theory]
    [InlineData("z2-multidisorder", "Zapret2 · multidisorder")]
    [InlineData("z2-fake-ttl5-voice", "Zapret2 · fake-ttl5 (ses)")]
    public void Zapret2(string id, string expected) => Assert.Equal(expected, Supervisor.DisplayName(C(id, EngineKind.Zapret2)));
}
