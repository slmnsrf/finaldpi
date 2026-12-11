using FinalDPI.Core.Dns;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Lists;
using FinalDPI.Core.Presets;
using FinalDPI.Core.State;

namespace FinalDPI.App.Services;

/// <summary>
/// What the UI needs from the FinalDPI service. <see cref="PipeClient"/> talks to the real service;
/// <c>DemoClient</c> is a scripted in-process fake for <c>--demo</c> and <c>--screenshots</c>.
/// Events may be raised on any thread. Requests throw <see cref="IpcException"/> on failure.
/// </summary>
public interface IFinalDpiClient : IAsyncDisposable
{
    event EventHandler<bool>? ConnectionChanged;

    event EventHandler<ServiceStatus>? StatusChanged;

    event EventHandler<TestProgressEvent>? TestProgress;

    event EventHandler<ListsAppliedEvent>? ListsApplied;

    event EventHandler<AutoAddedEvent>? AutoAdded;

    event EventHandler<OtherToolsFoundEvent>? OtherToolsFound;

    bool IsConnected { get; }

    CallerRole Role { get; }

    ServiceStatus? LastStatus { get; }

    /// <summary>Starts connecting (and reconnecting). Idempotent.</summary>
    void Start();

    Task ClaimOwnerAsync(string token, CancellationToken ct = default);

    Task<ListsSnapshot> GetListsAsync(CancellationToken ct = default);

    Task<RevisionResult> SetGroupAsync(GroupId group, bool enabled, CancellationToken ct = default);

    Task<AddEntriesResult> AddEntriesAsync(GroupId group, string text, CancellationToken ct = default);

    Task<RevisionResult> RemoveEntryAsync(GroupId group, string value, CancellationToken ct = default);

    Task<AddEntriesResult> AddWhitelistAsync(string text, CancellationToken ct = default);

    Task<RevisionResult> RemoveWhitelistAsync(string value, CancellationToken ct = default);

    Task<RevisionResult> MoveToWhitelistAsync(GroupId group, string value, CancellationToken ct = default);

    Task SetAutoAddAsync(bool enabled, CancellationToken ct = default);

    Task SetDnsAsync(DnsChoice choice, string? custom = null, CancellationToken ct = default);

    Task StartTestAsync(TestMode mode, CancellationToken ct = default);

    Task CancelTestAsync(CancellationToken ct = default);

    Task TryAnotherAsync(CancellationToken ct = default);

    Task VoiceAnswerAsync(VoiceAnswerKind answer, CancellationToken ct = default);

    Task PauseAsync(int minutes, CancellationToken ct = default);

    Task ResumeAsync(CancellationToken ct = default);

    Task ResetMarksAsync(MarkScope scope, CancellationToken ct = default);

    Task SetIspAsync(IspId? isp, CancellationToken ct = default);

    Task<OtherToolsResult> StopOtherToolsAsync(IReadOnlyList<string> names, CancellationToken ct = default);

    Task<OtherToolsResult> RemoveOtherToolsAsync(IReadOnlyList<string> names, CancellationToken ct = default);

    Task<DiagnosticsResult> ExportDiagnosticsAsync(CancellationToken ct = default);

    Task SetLanguageAsync(UiLanguage language, CancellationToken ct = default);

    Task SetTrayIconAsync(bool visible, CancellationToken ct = default);

    /// <summary>A bundled method's id picks it by hand; null returns to the automatic choice.</summary>
    Task SetMethodAsync(string? candidateId, CancellationToken ct = default);

    /// <summary>The on/off switch.</summary>
    Task SetEnabledAsync(bool enabled, CancellationToken ct = default);
}
