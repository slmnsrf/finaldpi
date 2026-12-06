namespace FinalDPI.Core.Testing;

/// <summary>
/// What the runner is doing now. The main screen shows a localised sentence per step (A2: "Discord'a bağlanılıyor…"),
/// never candidate numbers.
/// </summary>
public enum TestStep
{
    Preparing,

    /// <summary>Baseline with no engine + connectivity gate.</summary>
    CheckingConnection,

    /// <summary>Turning on encrypted DNS (Automatic policy, A14).</summary>
    SwitchingDns,

    /// <summary>Starting a candidate and waiting until it is ready.</summary>
    StartingMethod,

    ConnectingToDiscord,

    CheckingRoblox,

    /// <summary>Reachability of the popular sites (when no Discord/Roblox group is enabled).</summary>
    CheckingSites,

    /// <summary>Interleaved latency comparison (A9).</summary>
    MeasuringSpeed,

    /// <summary>Full mode: re-activating and re-verifying the winner (A13).</summary>
    VerifyingWinner,

    /// <summary>"Önceki bağlantı geri yükleniyor…" (A2).</summary>
    RestoringPrevious,

    Done,
}

/// <summary>Stable checklist keys (A2 rows: Discord, Roblox sitesi, Diğer sitelerin hızı).</summary>
public static class ChecklistKeys
{
    public const string Discord = "discord";
    public const string Roblox = "roblox";
    public const string OthersFast = "others_fast";
}

/// <summary>
/// Progress of a run.
/// </summary>
/// <param name="Step">Current activity.</param>
/// <param name="Index">1-based index of the candidate being tested; 0 outside candidate testing. Ayrıntılar only.</param>
/// <param name="Total">Number of candidates in this run's order. Ayrıntılar only.</param>
/// <param name="CandidateId">Candidate being tested, if any. Ayrıntılar only.</param>
/// <param name="Checklist">
/// For the attempt in progress: <c>null</c> = pending, true/false = result. Keys are <see cref="ChecklistKeys"/>;
/// <c>discord</c>/<c>roblox</c> appear only when their group is enabled, <c>others_fast</c> always.
/// </param>
public sealed record TestProgress(TestStep Step, int Index, int Total, string? CandidateId, IReadOnlyDictionary<string, bool?> Checklist);
