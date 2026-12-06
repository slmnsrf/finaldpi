using FinalDPI.Core.Dns;
using FinalDPI.Core.Engines;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Presets;
using FinalDPI.Core.Probing;

namespace FinalDPI.Core.Testing;

/// <summary>Why a test runs (spec §10, amendments A1, A3).</summary>
public enum TestTrigger
{
    /// <summary>First launch ("Başlat").</summary>
    FirstRun,

    /// <summary>The user asked for a test (Ayrıntılar).</summary>
    Manual,

    /// <summary>
    /// "Sorun mu var? Başka yöntem dene" (A1). With an active method: that method is marked for this network and every
    /// remaining candidate is searched. Without one: a search runs and nothing is marked. Never ends in
    /// <see cref="TestOutcomeKind.NothingToFix"/>.
    /// </summary>
    TryAnother,

    /// <summary>Three failed health checks with the connectivity gate passing (spec §10, A12). Usually Quick.</summary>
    Health,

    /// <summary>
    /// "Ses çalışmıyor" (A3): only voice-profile candidates are tried; the current method is skipped but not marked.
    /// A winner is still a trial for voice: the service keeps the previous config until the user confirms voice (A3).
    /// </summary>
    VoiceNo,
}

/// <summary>
/// The configuration the user is relying on (A13): persisted by the service, never by the runner.
/// </summary>
/// <param name="Method">The active candidate; null = direct (no engine, e.g. after NothingToFix).</param>
/// <param name="Dns">
/// The DNS actually in effect: <see cref="DnsChoice.Keep"/> = the user's own DNS untouched, otherwise the encrypted
/// resolver FinalDPI applied (e.g. <see cref="DnsChoice.Cloudflare"/> after the Automatic policy switched).
/// Never <see cref="DnsChoice.Automatic"/>; the user's setting goes in <see cref="TestRequest.DnsSetting"/>.
/// </param>
public sealed record CommittedConfig(Candidate? Method, DnsChoice Dns = DnsChoice.Keep)
{
    public static CommittedConfig Direct(DnsChoice dns = DnsChoice.Keep) => new(null, dns);
}

/// <summary>Input of one <see cref="TestRunner.RunAsync"/> call.</summary>
/// <param name="Trigger">Why the test runs.</param>
/// <param name="Mode">Quick / Standard / Full.</param>
/// <param name="Isp">Current network; marks and ISP presets are per network.</param>
/// <param name="Committed">What is in effect now; restored on cancel, crash, failure.</param>
/// <param name="DnsSetting">The user's DNS setting. Only <see cref="DnsChoice.Automatic"/> lets the runner change DNS (A14).</param>
/// <param name="AutoAdd"><c>settings.AutoAddEnabled</c> (A20): decides <see cref="TestOutcome.RecommendObserveOnly"/>.</param>
public sealed record TestRequest(
    TestTrigger Trigger,
    TestMode Mode,
    IspId Isp,
    CommittedConfig Committed,
    DnsChoice DnsSetting = DnsChoice.Automatic,
    bool AutoAdd = true)
{
    public bool NeedVoice => Trigger == TestTrigger.VoiceNo;
}

public enum TestOutcomeKind
{
    /// <summary>A candidate passed every check and is running; persist <see cref="TestOutcome.Committed"/>.</summary>
    Winner,

    /// <summary>Every enabled target already works with no engine: engine off (A2 "Bu ağda ek yönteme gerek yok").</summary>
    NothingToFix,

    /// <summary>The connectivity gate failed (no internet, captive portal): committed config restored, nothing marked.</summary>
    Offline,

    /// <summary>
    /// The gate failed at the name lookup while well-known IPs were reachable: this computer's DNS setting is broken (e.g. a
    /// dead 127.0.0.1 left by an uninstalled resolver), and the DNS setting does not allow switching (<see cref="DnsChoice.Keep"/>)
    /// or encrypted DNS could not be turned on. Committed config restored, nothing marked.
    /// </summary>
    SystemDnsBroken,

    /// <summary>
    /// Inconclusive (A12): an enabled target failed with no engine and with every candidate tried, with the same failure,
    /// while the gate was online (e.g. Discord itself is down). Committed config and marks are kept.
    /// </summary>
    TargetOutage,

    /// <summary>No candidate passed everything, but one improved things; it is offered (<see cref="TestOutcome.BestPartial"/>), committed config restored.</summary>
    PartialOnly,

    /// <summary>Candidates were tried and none fixed anything (A2 "Denenen yöntemler bağlantıyı düzeltemedi"); committed restored.</summary>
    Failed,

    /// <summary>Nothing left to try on this network: every candidate is marked (A2 "Bu ağda denenecek başka yöntem kalmadı").</summary>
    AllMarked,

    /// <summary>Cancelled by the caller; committed config restored.</summary>
    Cancelled,

    /// <summary>The WinDivert driver did not stop (<see cref="TestOutcome.Guard"/>); no engine could start.</summary>
    DriverBusy,

    /// <summary>Unexpected exception; committed config restored. <see cref="TestOutcome.PlainReason"/> has the message.</summary>
    Error,

    /// <summary>Another run is active; this call did nothing (no marks, no engine changes).</summary>
    Busy,
}

/// <summary>How the committed config was put back after a run that did not end with a new config.</summary>
public enum RestoreStatus
{
    /// <summary>The run ended with a new config (Winner/NothingToFix) or never touched anything (Busy).</summary>
    NotNeeded,

    /// <summary>Committed engine (if any) restarted and DNS restored (if changed).</summary>
    Restored,

    /// <summary>The WinDivert driver did not stop: the committed engine could not be restarted.</summary>
    GuardBlocked,

    /// <summary>Stopping, DNS restore or the engine start failed; the service supervisor must retry.</summary>
    Failed,
}

/// <summary>Result of a run. The service persists <see cref="Committed"/> when <see cref="CommittedChanged"/>.</summary>
public sealed record TestOutcome
{
    public required TestOutcomeKind Kind { get; init; }

    /// <summary>The config in effect after the run: the new one on Winner/NothingToFix, else the request's.</summary>
    public required CommittedConfig Committed { get; init; }

    public bool CommittedChanged { get; init; }

    public Candidate? Winner { get; init; }

    /// <summary>PartialOnly/TargetOutage/Failed: the candidate that fixed the most, if it fixed anything.</summary>
    public Candidate? BestPartial { get; init; }

    /// <summary>Last baseline (no engine) report, under the DNS in effect after the DNS step.</summary>
    public SuiteReport? Baseline { get; init; }

    /// <summary>The winner's verification report, or the best partial's report.</summary>
    public SuiteReport? Report { get; init; }

    /// <summary>The winner's interleaved latency comparison (A9).</summary>
    public LatencyReport? Latency { get; init; }

    /// <summary>Popular sites whose latency could not be verified (no baseline); reported, not failed (A9).</summary>
    public IReadOnlyList<string> UnverifiedLatencySites { get; init; } = [];

    /// <summary>Enabled target groups that still fail (partial/failed/outage), for the plain sentence in the UI.</summary>
    public IReadOnlyList<TargetGroup> StillFailing { get; init; } = [];

    /// <summary>TargetOutage: the targets that failed the same way with and without every candidate.</summary>
    public IReadOnlyList<string> OutageTargets { get; init; } = [];

    /// <summary>The candidate marked "not working" for this network by this run (TryAnother), if any.</summary>
    public string? MarkedCandidateId { get; init; }

    /// <summary>True when the run switched DNS (Automatic policy, A14) and kept it (it is in <see cref="Committed"/>).</summary>
    public bool DnsChanged { get; init; }

    /// <summary>
    /// A11/A20: no method is in effect and auto-add is on, so the service should run the fork in observe-only mode
    /// (<see cref="EngineArgsOptions.ObserveOnly"/>). Always false when auto-add is off.
    /// </summary>
    public bool RecommendObserveOnly { get; init; }

    public RestoreStatus Restore { get; init; }

    /// <summary>Set when a WinDivert guard did not return Ready.</summary>
    public GuardResult? Guard { get; init; }

    /// <summary>Every candidate evaluation, in test order (Ayrıntılar / diagnostics).</summary>
    public IReadOnlyList<CandidateEvaluation> Evaluations { get; init; } = [];

    /// <summary>English diagnostic sentence for logs and Ayrıntılar; UI copy comes from resources by <see cref="Kind"/>.</summary>
    public string? PlainReason { get; init; }
}

/// <summary>Runner tuning; defaults follow the spec and amendments.</summary>
/// <param name="SuiteRepeats">Popular-site repeats per suite run (median of 3).</param>
/// <param name="LatencyRuns">Interleaved baseline/candidate runs per side (A9: 5).</param>
/// <param name="RestoreTimeout">Upper bound for restoring the committed config (real time; not cancellable by the caller).</param>
/// <param name="Readiness">Per-engine readiness policy (A5); null = <see cref="EngineReadiness.For"/>.</param>
public sealed record TestRunnerOptions(
    int SuiteRepeats = 3,
    int LatencyRuns = LatencyComparison.DefaultRuns,
    TimeSpan? RestoreTimeout = null,
    Func<EngineKind, IReadinessStrategy>? Readiness = null);
