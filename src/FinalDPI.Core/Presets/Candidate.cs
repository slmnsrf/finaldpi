using FinalDPI.Core.Isp;

namespace FinalDPI.Core.Presets;

public enum EngineKind
{
    GoodbyeDpi,
    Zapret2,
}

/// <summary>
/// One bypass method the auto-test can try.
/// </summary>
/// <param name="Id">Stable id (<c>gd-*</c>, <c>z2-*</c>); persisted in marks and settings.</param>
/// <param name="Engine">Which engine runs it.</param>
/// <param name="Args">
/// Strategy arguments only. GoodbyeDPI: modeset/fooling flags. Zapret2: in-profile strategy
/// (<c>--payload</c>, <c>--lua-desync</c>, <c>--in-range</c>, <c>--out-range</c>). Filters, lists, paths and
/// Lua init are added by <see cref="Engines.EngineArgs"/>, never stored here.
/// </param>
/// <param name="Isps">ISPs this method is known to work on; tried first for them.</param>
/// <param name="BlocksQuicGlobally">GoodbyeDPI <c>-q</c>/<c>-9</c>; such candidates are never loaded.</param>
/// <param name="HasVoiceProfile">Zapret2 only: adds a Discord voice (UDP, <c>--filter-l7=discord</c>) profile.</param>
/// <param name="Complexity">Lower is simpler; orders untagged candidates and breaks score ties.</param>
/// <param name="Verified">
/// Proven end-to-end (A10). Unverified candidates are tried only after every verified one.
/// </param>
/// <param name="VoiceArgs">Strategy for the voice profile; null uses <see cref="Engines.EngineArgs.DefaultVoiceArgs"/>.</param>
public sealed record Candidate(
    string Id,
    EngineKind Engine,
    IReadOnlyList<string> Args,
    IReadOnlyList<IspId> Isps,
    bool BlocksQuicGlobally,
    bool HasVoiceProfile,
    int Complexity,
    bool Verified,
    IReadOnlyList<string>? VoiceArgs = null);
