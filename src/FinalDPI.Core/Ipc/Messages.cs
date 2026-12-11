using System.Text.Json.Serialization;
using FinalDPI.Core.Dns;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Lists;
using FinalDPI.Core.Presets;
using FinalDPI.Core.State;

namespace FinalDPI.Core.Ipc;

// Typed payloads for the pipe (spec §7, plan Task 16 + amendments A1, A3, A5, A6, A8, A13, A16, A17, A20).
// Property names go on the wire in camelCase, enums as camelCase strings (PipeProtocol wire options).
// The service accepts these typed shapes only: no free-form engine arguments, paths or Lua.

/// <summary>Request parameters (<c>p</c>). <see cref="IsValid"/> is a cheap shape check run before dispatch.</summary>
public interface IIpcParams
{
    /// <summary>False when the request is malformed (out-of-range numbers, oversized strings); the server answers <c>bad_request</c>.</summary>
    bool IsValid() => true;
}

/// <summary>Response result (<c>r</c>).</summary>
public interface IIpcResult;

/// <summary>Event payload (<c>d</c>).</summary>
public interface IIpcEvent;

internal static class IpcLimits
{
    public const int MaxValueLength = 512;
    public const int MaxNames = 16;
    public const int MaxNameLength = 64;
    public const int MaxTokenLength = 256;
    public const int MaxPauseMinutes = 24 * 60;

    public static bool Value(string? s) => !string.IsNullOrWhiteSpace(s) && s.Length <= MaxValueLength;

    public static bool Names(IReadOnlyList<string>? names) =>
        names is { Count: > 0 and <= MaxNames } && names.All(n => !string.IsNullOrWhiteSpace(n) && n.Length <= MaxNameLength);
}

// ---------------------------------------------------------------- common results

/// <summary>Empty success result (<c>"r":{}</c>).</summary>
public sealed record Ack : IIpcResult
{
    public static Ack Instance { get; } = new();
}

/// <summary>A list change was accepted and saved as <paramref name="Revision"/>; <c>ListsApplied</c> events follow for it (A5).</summary>
public sealed record RevisionResult(long Revision) : IIpcResult;

// ---------------------------------------------------------------- Subscribe

/// <summary>What the connected caller may do, so the app can show a view-only UI to non-owners (A17).</summary>
public enum CallerRole
{
    /// <summary>Status and open events only.</summary>
    Viewer,

    /// <summary>The recorded owner: all owner methods and domain-bearing events.</summary>
    Owner,

    /// <summary>An elevated administrator: everything, including admin-only methods.</summary>
    Admin,
}

/// <summary>Result of <c>Subscribe</c>: the caller's role and a status snapshot taken after the subscription started.</summary>
public sealed record SubscribeResult(CallerRole Role, ServiceStatus Status) : IIpcResult;

// ---------------------------------------------------------------- lists (A6)

/// <summary>One list entry as shown in Siteler. <paramref name="AddedAt"/> is set for user and auto-added entries.</summary>
public sealed record ListEntryView(string Value, EntryKind Kind, DateTimeOffset? AddedAt = null);

/// <summary>
/// One group. Built-in groups (Discord, Roblox, Adult) carry only <paramref name="Count"/>: their entries are data
/// files (the adult list is ≈442k hosts) and are never sent.
/// </summary>
public sealed record ListGroupView(GroupId Id, bool Enabled, int Count, IReadOnlyList<ListEntryView> Entries);

/// <summary>Result of <c>GetLists</c> (owner/admin only: contains domains).</summary>
public sealed record ListsSnapshot(IReadOnlyList<ListGroupView> Groups, IReadOnlyList<ListEntryView> Whitelist, long Revision) : IIpcResult;

public sealed record SetGroupParams(GroupId Group, bool Enabled) : IIpcParams;

/// <summary>Paste-many input for a group (normally <see cref="GroupId.Mine"/>). Parsed server-side with <see cref="EntryParser"/>.</summary>
public sealed record AddEntriesParams(GroupId Group, string Text) : IIpcParams;

/// <summary>An input line that could not be parsed. The UI keeps it in the field ("1 satır düzeltilmeli").</summary>
public sealed record RejectedLine(string Input, ParseError Error);

/// <summary>
/// An accepted entry not added because the whitelist covers it ("Eklenmedi · üst alan adı Asla dokunma listesinde.").
/// </summary>
public sealed record WhitelistedLine(string Value, string CoveredBy);

/// <summary>
/// Result of <c>AddEntries</c> / <c>AddWhitelist</c>. <paramref name="Added"/> holds normalised values to show after paste.
/// <paramref name="Revision"/> is the saved revision, or the unchanged one when nothing was added.
/// </summary>
public sealed record AddEntriesResult(
    IReadOnlyList<string> Added,
    IReadOnlyList<string> AlreadyPresent,
    IReadOnlyList<RejectedLine> Rejected,
    IReadOnlyList<WhitelistedLine> Whitelisted,
    long Revision) : IIpcResult;

public sealed record RemoveEntryParams(GroupId Group, string Value) : IIpcParams
{
    public bool IsValid() => IpcLimits.Value(Value);
}

public sealed record AddWhitelistParams(string Text) : IIpcParams;

public sealed record RemoveWhitelistParams(string Value) : IIpcParams
{
    public bool IsValid() => IpcLimits.Value(Value);
}

/// <summary>"Asla dokunma'ya taşı": remove from the group and whitelist it as one operation, one generation (A6).</summary>
public sealed record MoveToWhitelistParams(GroupId Group, string Value) : IIpcParams
{
    public bool IsValid() => IpcLimits.Value(Value);
}

/// <summary>"Açılmayan siteleri otomatik ekle" (A20).</summary>
public sealed record SetAutoAddParams(bool Enabled) : IIpcParams;

// ---------------------------------------------------------------- DNS, tests, voice, pause

/// <summary>DNS selector (A8). <paramref name="Custom"/> is required for <see cref="DnsChoice.Custom"/> and validated by the service.</summary>
public sealed record SetDnsParams(DnsChoice Choice, string? Custom = null) : IIpcParams
{
    public bool IsValid() =>
        Choice == DnsChoice.Custom ? IpcLimits.Value(Custom) : Custom is null || Custom.Length <= IpcLimits.MaxValueLength;
}

public sealed record StartTestParams(TestMode Mode) : IIpcParams;

/// <summary>Answers to the voice prompt (A3): "Evet, ikisi de" / "Ses çalışmıyor" / "Daha sonra".</summary>
public enum VoiceAnswerKind
{
    Yes,
    No,
    Later,
}

public sealed record VoiceAnswerParams(VoiceAnswerKind Answer) : IIpcParams;

public sealed record PauseParams(int Minutes) : IIpcParams
{
    public bool IsValid() => Minutes is >= 1 and <= IpcLimits.MaxPauseMinutes;
}

/// <summary>Which marks to clear: this network's (A13 default) or every network's.</summary>
public enum MarkScope
{
    Network,
    All,
}

public sealed record ResetMarksParams(MarkScope Scope) : IIpcParams;

/// <summary>ISP override; null returns to automatic detection.</summary>
public sealed record SetIspParams(IspId? Isp) : IIpcParams;

// ---------------------------------------------------------------- other tools (A16)

/// <summary>Service names (from the service's own inventory) to stop or remove. Unknown names are refused by the service.</summary>
public sealed record OtherToolsParams(IReadOnlyList<string> Names) : IIpcParams
{
    public bool IsValid() => IpcLimits.Names(Names);
}

public enum OtherToolFailureKind
{
    NotKnown,
    StopFailed,
    StopTimedOut,
    StartFailed,
    DeleteFailed,
}

public sealed record OtherToolFailure(string Name, OtherToolFailureKind Kind);

/// <summary>Result of stopping, restoring or removing other tools: names that succeeded and those that failed.</summary>
public sealed record OtherToolsResult(IReadOnlyList<string> Succeeded, IReadOnlyList<OtherToolFailure> Failed) : IIpcResult;

// ---------------------------------------------------------------- misc

/// <summary>Path of the diagnostics zip under <c>ProgramData\FinalDPI\diagnostics\</c>; the app copies it to the Desktop.</summary>
public sealed record DiagnosticsResult(string Path) : IIpcResult;

/// <summary>One-time owner claim (A17). The token is the one the elevated installer passed to <c>FinalDPI.exe --claim</c>.</summary>
public sealed record ClaimOwnerParams(string Token) : IIpcParams
{
    public bool IsValid() => !string.IsNullOrEmpty(Token) && Token.Length <= IpcLimits.MaxTokenLength;
}

public enum UiLanguage
{
    Tr,
    En,
}

public sealed record SetLanguageParams(UiLanguage Lang) : IIpcParams;

/// <summary>"Tepsi simgesini kapat" (A8).</summary>
public sealed record SetTrayIconParams(bool Visible) : IIpcParams;

/// <summary>
/// Ayrıntılar → Yöntem: a preset id from the bundled catalog (the service refuses anything else: still no raw
/// engine arguments from the UI, spec §7), or null to hand the choice back to the automatic search.
/// </summary>
public sealed record SetMethodParams(string? CandidateId) : IIpcParams
{
    public bool IsValid() => CandidateId is null || (CandidateId.Length is > 0 and <= IpcLimits.MaxNameLength);
}

/// <summary>The on/off switch (main screen and tray). Off lasts until it is switched on again, also across restarts.</summary>
public sealed record SetEnabledParams(bool Enabled) : IIpcParams;

// ---------------------------------------------------------------- events

/// <summary>What the auto-test is doing right now; the app turns it into copy ("Discord'a bağlanılıyor…", A2).</summary>
public enum TestStep
{
    Preparing,
    CheckingConnection,
    MeasuringBaseline,
    ApplyingDns,
    StartingMethod,
    CheckingDiscord,
    CheckingRoblox,
    CheckingSpeed,

    /// <summary>"Önceki bağlantı geri yükleniyor…" (A2, A13).</summary>
    RestoringPrevious,
}

/// <summary>Live checklist rows: null = not checked yet. Only enabled groups are probed (A12).</summary>
public sealed record TestChecklist(
    bool? Discord,
    bool? Roblox,
    [property: JsonPropertyName("others_fast")] bool? OthersFast);

/// <summary><c>TestProgress</c> event. <paramref name="Index"/>/<paramref name="Total"/> are for Details only, never the main screen (A2).</summary>
public sealed record TestProgressEvent(TestStep Step, TestChecklist Checklist, int Index, int Total) : IIpcEvent;

/// <summary>Where a list revision is (A5): "Uygulanıyor…" / "Uygulandı" / "Değişiklik uygulanamadı…" / "Kaydedildi" (engine off).</summary>
public enum ListsApplyState
{
    Applying,
    Applied,
    Failed,
    Saved,
}

public sealed record ListsAppliedEvent(long Revision, ListsApplyState State) : IIpcEvent;

/// <summary>Coalesced auto-add notification (A8): "3 site otomatik eklendi · Göster". Domain-bearing: owner/admin only (A17).</summary>
public sealed record AutoAddedEvent(IReadOnlyList<string> Hosts, int Count) : IIpcEvent;

/// <summary>Known conflicting tools found running (A16).</summary>
public sealed record OtherToolsFoundEvent(IReadOnlyList<string> Names) : IIpcEvent;
