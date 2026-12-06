using FinalDPI.Core.Isp;
using FinalDPI.Core.Presets;
using static FinalDPI.Core.Tests.Presets.PresetTestSupport;

namespace FinalDPI.Core.Tests.Presets;

public class CandidateOrdererTests
{
    private static readonly IReadOnlyList<Candidate> All =
    [
        Z2("z2-rest", complexity: 1),
        Gd("gd-rest-complex", complexity: 3),
        Z2("z2-tt", complexity: 1, isps: IspId.TurkTelekom),
        Gd("gd-rest-simple", complexity: 1),
        Gd("gd-tt", complexity: 2, isps: IspId.TurkTelekom),
        Z2("z2-tt-voice", complexity: 2, voice: true, isps: IspId.TurkTelekom),
        Z2("z2-rest-voice", complexity: 2, voice: true),
    ];

    private static IReadOnlyList<string> Ids(IReadOnlyList<Candidate> c) => c.Select(x => x.Id).ToList();

    [Fact]
    public void Order_IspFirstThenRest()
    {
        var order = CandidateOrderer.Order(All, IspId.TurkTelekom, new HashSet<string>(), TestMode.Standard, needVoice: false);

        Assert.Equal(["gd-tt", "gd-rest-simple", "gd-rest-complex", "z2-tt", "z2-rest"], Ids(order));
    }

    [Fact]
    public void Order_FullUsesSameOrderAsStandard()
    {
        var standard = CandidateOrderer.Order(All, IspId.TurkTelekom, new HashSet<string>(), TestMode.Standard, false);
        var full = CandidateOrderer.Order(All, IspId.TurkTelekom, new HashSet<string>(), TestMode.Full, false);

        Assert.Equal(Ids(standard), Ids(full));
    }

    [Fact]
    public void Order_QuickOnlyIsp()
    {
        var order = CandidateOrderer.Order(All, IspId.TurkTelekom, new HashSet<string>(), TestMode.Quick, needVoice: false);

        Assert.Equal(["gd-tt", "z2-tt"], Ids(order));
    }

    [Fact]
    public void Order_QuickWithNoIspCandidates_ContinuesIntoStandard()
    {
        var unknown = CandidateOrderer.Order(All, IspId.Unknown, new HashSet<string>(), TestMode.Quick, false);
        // No ISP tier: GoodbyeDPI by complexity, then Zapret2 by complexity (ties keep catalog order).
        Assert.Equal(["gd-rest-simple", "gd-tt", "gd-rest-complex", "z2-rest", "z2-tt"], Ids(unknown));

        var untagged = CandidateOrderer.Order(All, IspId.Superonline, new HashSet<string>(), TestMode.Quick, false);
        Assert.Equal(Ids(unknown), Ids(untagged));

        var allIspMarked = CandidateOrderer.Order(All, IspId.TurkTelekom, new HashSet<string> { "gd-tt", "z2-tt" }, TestMode.Quick, false);
        Assert.Equal(["gd-rest-simple", "gd-rest-complex", "z2-rest"], Ids(allIspMarked));
    }

    [Fact]
    public void Order_SkipsMarked()
    {
        var order = CandidateOrderer.Order(All, IspId.TurkTelekom, new HashSet<string> { "gd-tt", "z2-rest" }, TestMode.Standard, false);

        Assert.Equal(["gd-rest-simple", "gd-rest-complex", "z2-tt"], Ids(order));
    }

    [Fact]
    public void Order_NeedVoice_OnlyVoiceProfiles()
    {
        var order = CandidateOrderer.Order(All, IspId.TurkTelekom, new HashSet<string>(), TestMode.Standard, needVoice: true);

        Assert.Equal(["z2-tt-voice", "z2-rest-voice"], Ids(order));
    }

    [Fact]
    public void Order_UnverifiedAfterVerified()
    {
        IReadOnlyList<Candidate> all =
        [
            Gd("gd-tt-unverified", verified: false, isps: IspId.TurkTelekom),
            Z2("z2-rest-verified", verified: true),
            Gd("gd-rest-verified", verified: true),
            Z2("z2-tt-unverified", verified: false, isps: IspId.TurkTelekom),
        ];

        var order = CandidateOrderer.Order(all, IspId.TurkTelekom, new HashSet<string>(), TestMode.Standard, false);

        Assert.Equal(["gd-rest-verified", "z2-rest-verified", "gd-tt-unverified", "z2-tt-unverified"], Ids(order));
    }

    [Fact]
    public void Order_SameComplexityKeepsCatalogOrder()
    {
        IReadOnlyList<Candidate> all = [Gd("gd-b"), Gd("gd-a"), Gd("gd-c")];

        var order = CandidateOrderer.Order(all, IspId.Unknown, new HashSet<string>(), TestMode.Standard, false);

        Assert.Equal(["gd-b", "gd-a", "gd-c"], Ids(order));
    }
}
