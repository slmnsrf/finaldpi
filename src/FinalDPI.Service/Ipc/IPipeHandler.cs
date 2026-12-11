using FinalDPI.Core.Ipc;
using FinalDPI.Core.State;

namespace FinalDPI.Service.Ipc;

/// <summary>
/// What the pipe server dispatches to (implemented by the Supervisor). One method per request; the server has already
/// checked authorization (<see cref="IpcMethods"/>), deserialised and shape-validated the parameters.
/// Throw <see cref="IpcException"/> to answer with a specific code (<see cref="IpcErrors.InvalidState"/>,
/// <see cref="IpcErrors.NotFound"/>, <see cref="IpcErrors.BadRequest"/>, <see cref="IpcErrors.Busy"/>); any other
/// exception is logged and answered with <see cref="IpcErrors.Internal"/>.
/// The token passed in is the server's stopping token, not the connection's: a client that disconnects mid-call does
/// not cancel a mutation halfway. Methods returning <see cref="Task"/> answer <see cref="Ack"/>.
/// Calls arrive concurrently (several connections, several in-flight requests per connection); the handler serialises
/// mutations itself (A13: <see cref="CancelTestAsync"/> must bypass the mutation queue).
/// </summary>
public interface IPipeHandler
{
    /// <summary>The recorded owner SID (A17), or null before the claim. Read on every request.</summary>
    string? OwnerSid { get; }

    /// <summary>Hex SHA-256 of the installer's claim token (<see cref="PipeAuthorization.HashToken"/>), or null.</summary>
    string? ClaimTokenHash { get; }

    Task<ServiceStatus> GetStatusAsync(CancellationToken ct);

    /// <summary>
    /// Records <paramref name="callerSid"/> as owner. Called only after <see cref="PipeAuthorization.CanClaim"/> held for
    /// the presented token; the handler must persist the SID and discard the token hash so the claim cannot repeat.
    /// </summary>
    Task ClaimOwnerAsync(string callerSid, CancellationToken ct);

    Task<ListsSnapshot> GetListsAsync(CancellationToken ct);

    Task<RevisionResult> SetGroupAsync(SetGroupParams p, CancellationToken ct);

    Task<AddEntriesResult> AddEntriesAsync(AddEntriesParams p, CancellationToken ct);

    Task<RevisionResult> RemoveEntryAsync(RemoveEntryParams p, CancellationToken ct);

    Task<AddEntriesResult> AddWhitelistAsync(AddWhitelistParams p, CancellationToken ct);

    Task<RevisionResult> RemoveWhitelistAsync(RemoveWhitelistParams p, CancellationToken ct);

    Task<RevisionResult> MoveToWhitelistAsync(MoveToWhitelistParams p, CancellationToken ct);

    Task SetAutoAddAsync(SetAutoAddParams p, CancellationToken ct);

    Task SetDnsAsync(SetDnsParams p, CancellationToken ct);

    Task StartTestAsync(StartTestParams p, CancellationToken ct);

    Task CancelTestAsync(CancellationToken ct);

    Task TryAnotherAsync(CancellationToken ct);

    Task VoiceAnswerAsync(VoiceAnswerParams p, CancellationToken ct);

    Task PauseAsync(PauseParams p, CancellationToken ct);

    Task ResumeAsync(CancellationToken ct);

    Task ResetMarksAsync(ResetMarksParams p, CancellationToken ct);

    Task SetIspAsync(SetIspParams p, CancellationToken ct);

    Task<OtherToolsResult> StopOtherToolsAsync(OtherToolsParams p, CancellationToken ct);

    Task<OtherToolsResult> RestoreOtherToolsAsync(CancellationToken ct);

    /// <summary>Admin only (A16). Acts only on names from the service's own verified inventory.</summary>
    Task<OtherToolsResult> RemoveOtherToolsAsync(OtherToolsParams p, CancellationToken ct);

    Task<DiagnosticsResult> ExportDiagnosticsAsync(CancellationToken ct);

    Task SetLanguageAsync(SetLanguageParams p, CancellationToken ct);

    Task SetTrayIconAsync(SetTrayIconParams p, CancellationToken ct);

    /// <summary>Commits a catalog method chosen by the owner, or (null id) returns to the automatic choice.</summary>
    Task SetMethodAsync(SetMethodParams p, CancellationToken ct);

    /// <summary>The on/off switch.</summary>
    Task SetEnabledAsync(SetEnabledParams p, CancellationToken ct);
}

/// <summary>Events the Supervisor pushes to subscribed clients. Implemented by <see cref="PipeServer"/>; never blocks.</summary>
public interface IPipeEventSink
{
    void PublishStatus(ServiceStatus status);

    void PublishTestProgress(TestProgressEvent e);

    /// <summary>Owner/admin connections only (A17).</summary>
    void PublishListsApplied(ListsAppliedEvent e);

    /// <summary>Owner/admin connections only (A17). Coalesce before publishing (A8).</summary>
    void PublishAutoAdded(AutoAddedEvent e);

    void PublishOtherToolsFound(OtherToolsFoundEvent e);
}
