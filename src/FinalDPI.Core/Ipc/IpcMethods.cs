using FinalDPI.Core.State;

namespace FinalDPI.Core.Ipc;

/// <summary>Who may call a method (spec §7, A16, A17). Checked per request, never per connection.</summary>
public enum MethodAccess
{
    /// <summary>Any connected user.</summary>
    Open,

    /// <summary>Any connected user, but only succeeds when <see cref="PipeAuthorization.CanClaim"/> holds.</summary>
    Claim,

    /// <summary>The recorded owner or an elevated administrator (<see cref="PipeAuthorization.CanMutate"/>).</summary>
    Owner,

    /// <summary>Elevated administrators only.</summary>
    Admin,
}

/// <summary>Contract of one pipe method: name, access, parameter type (null = none) and result type.</summary>
public sealed record IpcMethod(string Name, MethodAccess Access, Type? Params, Type Result);

/// <summary>Method names (<c>"m"</c>) and their contracts.</summary>
public static class IpcMethods
{
    public const string GetStatus = "GetStatus";
    public const string Subscribe = "Subscribe";
    public const string ClaimOwner = "ClaimOwner";
    public const string GetLists = "GetLists";
    public const string SetGroup = "SetGroup";
    public const string AddEntries = "AddEntries";
    public const string RemoveEntry = "RemoveEntry";
    public const string AddWhitelist = "AddWhitelist";
    public const string RemoveWhitelist = "RemoveWhitelist";
    public const string MoveToWhitelist = "MoveToWhitelist";
    public const string SetAutoAdd = "SetAutoAdd";
    public const string SetDns = "SetDns";
    public const string StartTest = "StartTest";
    public const string CancelTest = "CancelTest";
    public const string TryAnother = "TryAnother";
    public const string VoiceAnswer = "VoiceAnswer";
    public const string Pause = "Pause";
    public const string Resume = "Resume";
    public const string ResetMarks = "ResetMarks";
    public const string SetIsp = "SetIsp";
    public const string StopOtherTools = "StopOtherTools";
    public const string RestoreOtherTools = "RestoreOtherTools";
    public const string RemoveOtherTools = "RemoveOtherTools";
    public const string ExportDiagnostics = "ExportDiagnostics";
    public const string SetLanguage = "SetLanguage";
    public const string SetTrayIcon = "SetTrayIcon";
    public const string SetMethod = "SetMethod";
    public const string SetEnabled = "SetEnabled";

    public static IReadOnlyList<IpcMethod> All { get; } =
    [
        new(GetStatus, MethodAccess.Open, null, typeof(ServiceStatus)),
        new(Subscribe, MethodAccess.Open, null, typeof(SubscribeResult)),
        new(ClaimOwner, MethodAccess.Claim, typeof(ClaimOwnerParams), typeof(Ack)),
        new(GetLists, MethodAccess.Owner, null, typeof(ListsSnapshot)),
        new(SetGroup, MethodAccess.Owner, typeof(SetGroupParams), typeof(RevisionResult)),
        new(AddEntries, MethodAccess.Owner, typeof(AddEntriesParams), typeof(AddEntriesResult)),
        new(RemoveEntry, MethodAccess.Owner, typeof(RemoveEntryParams), typeof(RevisionResult)),
        new(AddWhitelist, MethodAccess.Owner, typeof(AddWhitelistParams), typeof(AddEntriesResult)),
        new(RemoveWhitelist, MethodAccess.Owner, typeof(RemoveWhitelistParams), typeof(RevisionResult)),
        new(MoveToWhitelist, MethodAccess.Owner, typeof(MoveToWhitelistParams), typeof(RevisionResult)),
        new(SetAutoAdd, MethodAccess.Owner, typeof(SetAutoAddParams), typeof(Ack)),
        new(SetDns, MethodAccess.Owner, typeof(SetDnsParams), typeof(Ack)),
        new(StartTest, MethodAccess.Owner, typeof(StartTestParams), typeof(Ack)),
        new(CancelTest, MethodAccess.Owner, null, typeof(Ack)),
        new(TryAnother, MethodAccess.Owner, null, typeof(Ack)),
        new(VoiceAnswer, MethodAccess.Owner, typeof(VoiceAnswerParams), typeof(Ack)),
        new(Pause, MethodAccess.Owner, typeof(PauseParams), typeof(Ack)),
        new(Resume, MethodAccess.Owner, null, typeof(Ack)),
        new(ResetMarks, MethodAccess.Owner, typeof(ResetMarksParams), typeof(Ack)),
        new(SetIsp, MethodAccess.Owner, typeof(SetIspParams), typeof(Ack)),
        new(StopOtherTools, MethodAccess.Owner, typeof(OtherToolsParams), typeof(OtherToolsResult)),
        new(RestoreOtherTools, MethodAccess.Owner, null, typeof(OtherToolsResult)),
        new(RemoveOtherTools, MethodAccess.Admin, typeof(OtherToolsParams), typeof(OtherToolsResult)),
        new(ExportDiagnostics, MethodAccess.Owner, null, typeof(DiagnosticsResult)),
        new(SetLanguage, MethodAccess.Owner, typeof(SetLanguageParams), typeof(Ack)),
        new(SetTrayIcon, MethodAccess.Owner, typeof(SetTrayIconParams), typeof(Ack)),
        new(SetMethod, MethodAccess.Owner, typeof(SetMethodParams), typeof(Ack)),
        new(SetEnabled, MethodAccess.Owner, typeof(SetEnabledParams), typeof(Ack)),
    ];

    private static readonly Dictionary<string, IpcMethod> ByName = All.ToDictionary(m => m.Name, StringComparer.Ordinal);

    /// <summary>The contract for <paramref name="name"/> (case-sensitive), or null for an unknown method.</summary>
    public static IpcMethod? Find(string? name) => name is not null && ByName.TryGetValue(name, out var m) ? m : null;

    /// <summary>
    /// The per-request gate. <see cref="MethodAccess.Claim"/> passes here; the server then requires
    /// <see cref="PipeAuthorization.CanClaim"/> with the presented token.
    /// </summary>
    public static bool IsAllowed(MethodAccess access, string callerSid, bool isAdmin, string? ownerSid) => access switch
    {
        MethodAccess.Open or MethodAccess.Claim => true,
        MethodAccess.Owner => PipeAuthorization.CanMutate(callerSid, isAdmin, ownerSid),
        MethodAccess.Admin => isAdmin,
        _ => false,
    };

    /// <summary>The role reported to the caller in <see cref="SubscribeResult"/>.</summary>
    public static CallerRole RoleOf(string callerSid, bool isAdmin, string? ownerSid) =>
        isAdmin ? CallerRole.Admin
        : PipeAuthorization.CanMutate(callerSid, false, ownerSid) ? CallerRole.Owner
        : CallerRole.Viewer;
}

/// <summary>Event names (<c>"ev"</c>) and which carry domains.</summary>
public static class IpcEvents
{
    public const string Status = "Status";
    public const string TestProgress = "TestProgress";
    public const string ListsApplied = "ListsApplied";
    public const string AutoAdded = "AutoAdded";
    public const string OtherToolsFound = "OtherToolsFound";

    /// <summary>Every event and its payload type.</summary>
    public static IReadOnlyDictionary<string, Type> All { get; } = new Dictionary<string, Type>(StringComparer.Ordinal)
    {
        [Status] = typeof(ServiceStatus),
        [TestProgress] = typeof(TestProgressEvent),
        [ListsApplied] = typeof(ListsAppliedEvent),
        [AutoAdded] = typeof(AutoAddedEvent),
        [OtherToolsFound] = typeof(OtherToolsFoundEvent),
    };

    /// <summary>
    /// Domain-bearing or list events, delivered only to owner/admin connections (A17). Unknown events are treated
    /// as restricted (fail closed).
    /// </summary>
    public static bool IsRestricted(string eventName) => eventName switch
    {
        Status or TestProgress or OtherToolsFound => false,
        _ => true,
    };

    /// <summary>Whether a connection with this identity receives <paramref name="eventName"/>.</summary>
    public static bool MayReceive(string eventName, string callerSid, bool isAdmin, string? ownerSid) =>
        !IsRestricted(eventName) || PipeAuthorization.CanMutate(callerSid, isAdmin, ownerSid);
}
