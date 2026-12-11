using FinalDPI.Core.Dns;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Isp;

namespace FinalDPI.Core.State;

/// <summary>
/// The owner's preferences, persisted to <c>%ProgramData%\FinalDPI\settings.json</c> (plan Task 17). Written only by the
/// service. Contains the owner SID, so it is never exported as is (diagnostics strip it, see <see cref="WithoutIdentity"/>).
/// </summary>
/// <param name="OwnerSid">The account that claimed the service (A17); null until the one-time claim.</param>
/// <param name="AutoAddEnabled">"Açılmayan siteleri otomatik ekle" (A20, default on).</param>
/// <param name="Dns">The user's DNS setting; <see cref="DnsChoice.Automatic"/> by default (spec §11).</param>
/// <param name="DnsCustom">DoH URL or IP for <see cref="DnsChoice.Custom"/>, validated by the service.</param>
/// <param name="IspOverride">ISP chosen in Ayrıntılar; null = automatic detection.</param>
/// <param name="Language">UI language (the app reads it from status).</param>
/// <param name="TrayIconVisible">"Tepsi simgesini kapat" (A8).</param>
/// <param name="Enabled">The on/off switch; false keeps the engine and every search off, also after a restart.</param>
public sealed record AppSettings(
    string? OwnerSid = null,
    bool AutoAddEnabled = true,
    DnsChoice Dns = DnsChoice.Automatic,
    string? DnsCustom = null,
    IspId? IspOverride = null,
    UiLanguage Language = UiLanguage.Tr,
    bool TrayIconVisible = true,
    bool Enabled = true)
{
    public static AppSettings Default { get; } = new();

    /// <summary>Copy without the owner SID, for diagnostics.</summary>
    public AppSettings WithoutIdentity() => this with { OwnerSid = null };
}

/// <summary>
/// A persisted configuration: the method (by preset id; null = direct, no engine) and the DNS in effect with it.
/// The service turns it into a <see cref="Testing.CommittedConfig"/> by looking the id up in the preset catalog.
/// </summary>
/// <param name="Manual">
/// The owner picked this method in Ayrıntılar: the health check does not replace it. Any search the owner starts
/// commits its own result, which is automatic again.
/// </param>
public sealed record SavedConfig(string? CandidateId, DnsChoice Dns = DnsChoice.Keep, bool Manual = false);

/// <summary>Voice confirmation (A3), bound to the network and the method it was given for.</summary>
public sealed record VoiceRecord(IspId Isp, string? CandidateId, VoiceState State)
{
    /// <summary>The state for <paramref name="isp"/> + <paramref name="candidateId"/>: unchecked when the binding differs.</summary>
    public static VoiceState For(VoiceRecord? record, IspId isp, string? candidateId) =>
        record is not null && record.Isp == isp && string.Equals(record.CandidateId, candidateId, StringComparison.Ordinal)
            ? record.State
            : VoiceState.Unchecked;
}

/// <summary>
/// What the service has decided, persisted to <c>%ProgramData%\FinalDPI\state.json</c> (A13, A16). Separate from
/// <see cref="AppSettings"/> because it is written by the supervisor's state machine, not by the user.
/// </summary>
/// <param name="Committed">
/// The committed configuration (A13): what boot starts. Null = no test has ever concluded (First run). A config with a
/// null <see cref="SavedConfig.CandidateId"/> = "Bu ağda ek yönteme gerek yok" (persisted across reboot, A2).
/// A voice trial (A3) is never stored here until the user confirms it.
/// </param>
/// <param name="Previous">The committed configuration before the latest commit; restored when the engine keeps crashing (spec §13, A13).</param>
/// <param name="DnsEffective">DNS FinalDPI has applied right now (never Automatic); re-applied at boot.</param>
/// <param name="Voice">Voice confirmation for a network + method.</param>
/// <param name="StoppedTools">Other tools' services FinalDPI stopped while they were running (A16): restored on request or uninstall.</param>
/// <param name="LastTest">Last concluded auto-test.</param>
public sealed record PersistedState(
    SavedConfig? Committed = null,
    SavedConfig? Previous = null,
    DnsChoice DnsEffective = DnsChoice.Keep,
    VoiceRecord? Voice = null,
    IReadOnlyList<string>? StoppedTools = null,
    LastTestSummary? LastTest = null)
{
    public static PersistedState Default { get; } = new();

    /// <summary>Never null.</summary>
    public IReadOnlyList<string> Tools => StoppedTools ?? [];
}

/// <summary>
/// Reads and writes <see cref="AppSettings"/> and <see cref="PersistedState"/> (atomic temp file + rename). A corrupt file
/// is reported and replaced by defaults rather than stopping the service: losing preferences is better than losing the
/// bypass. Not thread-safe; the supervisor serialises writes.
/// </summary>
public sealed class SettingsStore
{
    public const string SettingsFileName = "settings.json";
    public const string StateFileName = "state.json";

    public SettingsStore(string dataDir)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataDir);
        SettingsPath = Path.Combine(dataDir, SettingsFileName);
        StatePath = Path.Combine(dataDir, StateFileName);
    }

    public string SettingsPath { get; }

    public string StatePath { get; }

    /// <summary>Set when the last load found a corrupt file and fell back to defaults.</summary>
    public string? LastError { get; private set; }

    public AppSettings LoadSettings() => Load(SettingsPath, AppSettings.Default);

    public PersistedState LoadState() => Load(StatePath, PersistedState.Default);

    public void Save(AppSettings settings) => JsonFile.Write(SettingsPath, settings);

    public void Save(PersistedState state) => JsonFile.Write(StatePath, state);

    private T Load<T>(string path, T fallback)
        where T : class
    {
        try
        {
            return JsonFile.Read<T>(path) ?? fallback;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or NotSupportedException)
        {
            LastError = $"{Path.GetFileName(path)}: {ex.Message}";
            return fallback;
        }
    }
}
