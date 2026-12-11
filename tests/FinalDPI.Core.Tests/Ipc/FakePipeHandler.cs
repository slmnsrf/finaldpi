using System.Collections.Concurrent;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Lists;
using FinalDPI.Core.State;
using FinalDPI.Service.Ipc;

namespace FinalDPI.Core.Tests.Ipc;

/// <summary>Records calls; returns fixed results. No engines, DNS or services are touched.</summary>
internal sealed class FakePipeHandler : IPipeHandler
{
    public const string Owner = "S-1-5-21-1000-1000-1000-1001";
    public const string Other = "S-1-5-21-1000-1000-1000-1002";

    public ConcurrentQueue<string> Calls { get; } = new();

    public string? OwnerSid { get; set; } = Owner;

    public string? ClaimTokenHash { get; set; }

    public ServiceStatus Status { get; set; } = MessagesTests.SampleStatus();

    /// <summary>When set, the next mutating call throws it.</summary>
    public Exception? Throw { get; set; }

    private Task<T> Record<T>(string name, T result)
    {
        Calls.Enqueue(name);
        if (Throw is { } ex)
        {
            Throw = null;
            return Task.FromException<T>(ex);
        }

        return Task.FromResult(result);
    }

    private Task Record(string name) => Record(name, 0);

    public Task<ServiceStatus> GetStatusAsync(CancellationToken ct) => Task.FromResult(Status);

    public Task ClaimOwnerAsync(string callerSid, CancellationToken ct)
    {
        OwnerSid = callerSid;
        ClaimTokenHash = null;
        return Record(IpcMethods.ClaimOwner);
    }

    public Task<ListsSnapshot> GetListsAsync(CancellationToken ct) =>
        Record(IpcMethods.GetLists, new ListsSnapshot([new ListGroupView(GroupId.Mine, true, 1, [new ListEntryView("example.com", EntryKind.Domain)])], [], 3));

    public Task<RevisionResult> SetGroupAsync(SetGroupParams p, CancellationToken ct) => Record(IpcMethods.SetGroup, new RevisionResult(4));

    public Task<AddEntriesResult> AddEntriesAsync(AddEntriesParams p, CancellationToken ct) =>
        Record(IpcMethods.AddEntries, new AddEntriesResult(["discord.com"], [], [new RejectedLine("0.0.0.0/0", ParseError.TooBroad)], [], 5));

    public Task<RevisionResult> RemoveEntryAsync(RemoveEntryParams p, CancellationToken ct) => Record(IpcMethods.RemoveEntry, new RevisionResult(6));

    public Task<AddEntriesResult> AddWhitelistAsync(AddWhitelistParams p, CancellationToken ct) =>
        Record(IpcMethods.AddWhitelist, new AddEntriesResult(["bank.com.tr"], [], [], [], 7));

    public Task<RevisionResult> RemoveWhitelistAsync(RemoveWhitelistParams p, CancellationToken ct) => Record(IpcMethods.RemoveWhitelist, new RevisionResult(8));

    public Task<RevisionResult> MoveToWhitelistAsync(MoveToWhitelistParams p, CancellationToken ct) => Record(IpcMethods.MoveToWhitelist, new RevisionResult(9));

    public Task SetAutoAddAsync(SetAutoAddParams p, CancellationToken ct) => Record(IpcMethods.SetAutoAdd);

    public Task SetDnsAsync(SetDnsParams p, CancellationToken ct) => Record(IpcMethods.SetDns);

    public Task StartTestAsync(StartTestParams p, CancellationToken ct) => Record(IpcMethods.StartTest);

    public Task CancelTestAsync(CancellationToken ct) => Record(IpcMethods.CancelTest);

    public Task TryAnotherAsync(CancellationToken ct) => Record(IpcMethods.TryAnother);

    public Task VoiceAnswerAsync(VoiceAnswerParams p, CancellationToken ct) => Record(IpcMethods.VoiceAnswer);

    public Task PauseAsync(PauseParams p, CancellationToken ct) => Record(IpcMethods.Pause);

    public Task ResumeAsync(CancellationToken ct) => Record(IpcMethods.Resume);

    public Task ResetMarksAsync(ResetMarksParams p, CancellationToken ct) => Record(IpcMethods.ResetMarks);

    public Task SetIspAsync(SetIspParams p, CancellationToken ct) => Record(IpcMethods.SetIsp);

    public Task<OtherToolsResult> StopOtherToolsAsync(OtherToolsParams p, CancellationToken ct) =>
        Record(IpcMethods.StopOtherTools, new OtherToolsResult(p.Names, []));

    public Task<OtherToolsResult> RestoreOtherToolsAsync(CancellationToken ct) => Record(IpcMethods.RestoreOtherTools, new OtherToolsResult([], []));

    public Task<OtherToolsResult> RemoveOtherToolsAsync(OtherToolsParams p, CancellationToken ct) =>
        Record(IpcMethods.RemoveOtherTools, new OtherToolsResult(p.Names, []));

    public Task<DiagnosticsResult> ExportDiagnosticsAsync(CancellationToken ct) => Record(IpcMethods.ExportDiagnostics, new DiagnosticsResult(@"C:\x\diag.zip"));

    public Task SetLanguageAsync(SetLanguageParams p, CancellationToken ct) => Record(IpcMethods.SetLanguage);

    public Task SetTrayIconAsync(SetTrayIconParams p, CancellationToken ct) => Record(IpcMethods.SetTrayIcon);

    public Task SetMethodAsync(SetMethodParams p, CancellationToken ct) => Record(IpcMethods.SetMethod);

    public Task SetEnabledAsync(SetEnabledParams p, CancellationToken ct) => Record(IpcMethods.SetEnabled);
}
