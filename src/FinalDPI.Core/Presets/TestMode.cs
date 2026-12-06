namespace FinalDPI.Core.Presets;

/// <summary>
/// Auto-test depth (spec §10). Defined here because <see cref="CandidateOrderer"/> needs it; the test runner uses this type.
/// </summary>
public enum TestMode
{
    /// <summary>ISP-tagged candidates only; continues into <see cref="Standard"/> when there are none (A12).</summary>
    Quick,

    /// <summary>Default: stop at the first candidate that passes.</summary>
    Standard,

    /// <summary>Same order as Standard, but every candidate is tested and the best wins.</summary>
    Full,
}
