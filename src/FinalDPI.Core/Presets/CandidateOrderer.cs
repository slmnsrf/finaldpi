using FinalDPI.Core.Isp;

namespace FinalDPI.Core.Presets;

/// <summary>Order in which the auto-test tries candidates (spec §10.4, A10, A12).</summary>
public static class CandidateOrderer
{
    /// <summary>
    /// Verified before unverified (A10); within each: GoodbyeDPI tagged with <paramref name="isp"/> → other GoodbyeDPI →
    /// Zapret2 tagged with <paramref name="isp"/> → other Zapret2; within a group by <see cref="Candidate.Complexity"/>,
    /// then catalog order. Marked candidates are removed. <paramref name="needVoice"/> keeps only voice-profile
    /// candidates; otherwise voice variants are left out (they are for the "voice doesn't work" path).
    /// <see cref="TestMode.Quick"/> keeps only ISP-tagged candidates, or the full order if none is left (A12).
    /// </summary>
    public static IReadOnlyList<Candidate> Order(
        IReadOnlyList<Candidate> all, IspId isp, ISet<string> marked, TestMode mode, bool needVoice)
    {
        var available = all
            .Select((c, index) => (Candidate: c, Index: index))
            .Where(x => !marked.Contains(x.Candidate.Id) && x.Candidate.HasVoiceProfile == needVoice)
            .ToList();

        bool Tagged((Candidate Candidate, int Index) x) => isp != IspId.Unknown && x.Candidate.Isps.Contains(isp);

        if (mode == TestMode.Quick && available.Any(Tagged))
            available = available.Where(Tagged).ToList();

        return available
            .OrderBy(x => x.Candidate.Verified ? 0 : 1)
            .ThenBy(x => x.Candidate.Engine == EngineKind.GoodbyeDpi ? 0 : 1)
            .ThenBy(x => Tagged(x) ? 0 : 1)
            .ThenBy(x => x.Candidate.Complexity)
            .ThenBy(x => x.Index)
            .Select(x => x.Candidate)
            .ToList();
    }
}
