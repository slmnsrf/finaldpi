using FinalDPI.App.Services;
using FinalDPI.App.ViewModels;
using FinalDPI.Core.Dns;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Lists;
using FinalDPI.Core.Presets;
using FinalDPI.Core.State;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace FinalDPI.App.Tests;

/// <summary>Records every request; tests raise events by hand.</summary>
internal sealed class FakeClient : IFinalDpiClient, IServiceHost
{
    public List<string> Calls { get; } = [];

    public ServiceRunState ServiceState { get; set; } = ServiceRunState.Unknown;

    public Func<AddEntriesResult>? NextAdd { get; set; }

    public Exception? DnsError { get; set; }

    /// <summary>When set, <c>SetMethod</c> and <c>SetEnabled</c> fail with it.</summary>
    public Exception? RefuseWith { get; set; }

    public long Revision { get; set; } = 10;

    public event EventHandler<bool>? ConnectionChanged;

    public event EventHandler<ServiceStatus>? StatusChanged;

    public event EventHandler<TestProgressEvent>? TestProgress;

    public event EventHandler<ListsAppliedEvent>? ListsApplied;

    public event EventHandler<AutoAddedEvent>? AutoAdded { add { } remove { } }

    public event EventHandler<OtherToolsFoundEvent>? OtherToolsFound { add { } remove { } }

    public bool IsConnected { get; private set; }

    public CallerRole Role => CallerRole.Owner;

    public ServiceStatus? LastStatus { get; private set; }

    public void Connect(ServiceStatus status)
    {
        IsConnected = true;
        ConnectionChanged?.Invoke(this, true);
        Status(status);
    }

    public void Disconnect()
    {
        IsConnected = false;
        ConnectionChanged?.Invoke(this, false);
    }

    public void Status(ServiceStatus status)
    {
        LastStatus = status;
        StatusChanged?.Invoke(this, status);
    }

    public void Progress(TestProgressEvent e) => TestProgress?.Invoke(this, e);

    public void Applied(long revision, ListsApplyState state) => ListsApplied?.Invoke(this, new ListsAppliedEvent(revision, state));

    public void Start()
    {
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public ServiceRunState Query() => ServiceState;

    public Task<bool> StartElevatedAsync() => Task.FromResult(Record("StartElevated", true));

    public Task ClaimOwnerAsync(string token, CancellationToken ct = default) => Done("ClaimOwner");

    public Task<ListsSnapshot> GetListsAsync(CancellationToken ct = default) =>
        Task.FromResult(new ListsSnapshot([], [], Revision));

    public Task<RevisionResult> SetGroupAsync(GroupId group, bool enabled, CancellationToken ct = default) => Rev($"SetGroup {group} {enabled}");

    public Task<AddEntriesResult> AddEntriesAsync(GroupId group, string text, CancellationToken ct = default)
    {
        Calls.Add($"AddEntries {group}");
        return Task.FromResult(NextAdd?.Invoke() ?? new AddEntriesResult([], [], [], [], Revision));
    }

    public Task<RevisionResult> RemoveEntryAsync(GroupId group, string value, CancellationToken ct = default) => Rev($"RemoveEntry {group} {value}");

    public Task<AddEntriesResult> AddWhitelistAsync(string text, CancellationToken ct = default)
    {
        Calls.Add("AddWhitelist");
        return Task.FromResult(NextAdd?.Invoke() ?? new AddEntriesResult([], [], [], [], Revision));
    }

    public Task<RevisionResult> RemoveWhitelistAsync(string value, CancellationToken ct = default) => Rev($"RemoveWhitelist {value}");

    public Task<RevisionResult> MoveToWhitelistAsync(GroupId group, string value, CancellationToken ct = default) => Rev($"Move {group} {value}");

    public Task SetAutoAddAsync(bool enabled, CancellationToken ct = default) => Done($"SetAutoAdd {enabled}");

    public Task SetDnsAsync(DnsChoice choice, string? custom = null, CancellationToken ct = default)
    {
        Calls.Add($"SetDns {choice} {custom}");
        return DnsError is null ? Task.CompletedTask : Task.FromException(DnsError);
    }

    public Task StartTestAsync(TestMode mode, CancellationToken ct = default) => Done($"StartTest {mode}");

    public Task CancelTestAsync(CancellationToken ct = default) => Done("CancelTest");

    public Task TryAnotherAsync(CancellationToken ct = default) => Done("TryAnother");

    public Task VoiceAnswerAsync(VoiceAnswerKind answer, CancellationToken ct = default) => Done($"Voice {answer}");

    public Task PauseAsync(int minutes, CancellationToken ct = default) => Done($"Pause {minutes}");

    public Task ResumeAsync(CancellationToken ct = default) => Done("Resume");

    public Task ResetMarksAsync(MarkScope scope, CancellationToken ct = default) => Done($"ResetMarks {scope}");

    public Task SetIspAsync(IspId? isp, CancellationToken ct = default) => Done($"SetIsp {isp}");

    public Task<OtherToolsResult> StopOtherToolsAsync(IReadOnlyList<string> names, CancellationToken ct = default) =>
        Task.FromResult(Record($"StopOtherTools {string.Join(",", names)}", new OtherToolsResult(names, [])));

    public Task<OtherToolsResult> RemoveOtherToolsAsync(IReadOnlyList<string> names, CancellationToken ct = default) =>
        Task.FromResult(Record("RemoveOtherTools", new OtherToolsResult(names, [])));

    public Task<DiagnosticsResult> ExportDiagnosticsAsync(CancellationToken ct = default) =>
        Task.FromResult(Record("ExportDiagnostics", new DiagnosticsResult("x.zip")));

    public Task SetLanguageAsync(UiLanguage language, CancellationToken ct = default) => Done($"SetLanguage {language}");

    public Task SetTrayIconAsync(bool visible, CancellationToken ct = default) => Done($"SetTrayIcon {visible}");

    public Task SetMethodAsync(string? candidateId, CancellationToken ct = default)
    {
        Calls.Add($"SetMethod {candidateId ?? "auto"}");
        return RefuseWith is null ? Task.CompletedTask : Task.FromException(RefuseWith);
    }

    public Task SetEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        Calls.Add($"SetEnabled {enabled}");
        return RefuseWith is null ? Task.CompletedTask : Task.FromException(RefuseWith);
    }

    private Task Done(string call)
    {
        Calls.Add(call);
        return Task.CompletedTask;
    }

    private Task<RevisionResult> Rev(string call)
    {
        Calls.Add(call);
        return Task.FromResult(new RevisionResult(++Revision));
    }

    private T Record<T>(string call, T value)
    {
        Calls.Add(call);
        return value;
    }
}

internal sealed class FakeDesktop : IDesktop
{
    public string DesktopFolder => System.IO.Path.GetTempPath();

    public TestMode TestMode { get; set; } = TestMode.Standard;

    public string? Language { get; set; }

    public void OpenFolder(string path)
    {
    }

    public void RevealFile(string path)
    {
    }

    public Task<bool> RemoveOtherToolsElevatedAsync(IReadOnlyList<string> names) => Task.FromResult(true);
}

internal static class Statuses
{
    public static ServiceStatus Make(MainState state, bool discord = true, bool roblox = true) => new(
        State: state,
        PausedUntil: null,
        Voice: VoiceState.Unchecked,
        Isp: IspId.TurkTelekom,
        IspDetected: IspId.TurkTelekom,
        Method: new ActiveMethod("gd-standard", EngineKind.GoodbyeDpi, "GoodbyeDPI · Standart"),
        Dns: new DnsSummary(DnsChoice.Automatic, DnsChoice.Cloudflare),
        Attention: null,
        Groups:
        [
            new GroupSummary(GroupId.Discord, discord, 38),
            new GroupSummary(GroupId.Roblox, roblox, 21),
            new GroupSummary(GroupId.Adult, false, 441765),
            new GroupSummary(GroupId.Mine, true, 4),
            new GroupSummary(GroupId.AutoAdded, true, 2),
        ],
        AutoAddEnabled: true,
        OwnerClaimed: true,
        LastTest: null);

    public static ShellViewModel Shell(FakeClient client, Func<DateTimeOffset>? clock = null) =>
        new(client, client, new FakeDesktop(), new ShellOptions
        {
            Grace = TimeSpan.Zero,
            ServicePoll = TimeSpan.Zero,
            Delay = _ => Task.CompletedTask,
            Clock = clock ?? (() => DateTimeOffset.UtcNow),
            Methods = () => Methods,
        });

    /// <summary>A small catalog for the method list in Ayrıntılar.</summary>
    public static IReadOnlyList<ActiveMethod> Methods { get; } =
    [
        new("gd-standard", EngineKind.GoodbyeDpi, "GoodbyeDPI · Standart"),
        new("gd-01", EngineKind.GoodbyeDpi, "GoodbyeDPI · 1"),
        new("z2-multidisorder", EngineKind.Zapret2, "Zapret2 · multidisorder"),
    ];
}
