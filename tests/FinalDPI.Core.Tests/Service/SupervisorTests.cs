using System.Diagnostics;
using FinalDPI.Core.Dns;
using FinalDPI.Core.Engines;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Lists;
using FinalDPI.Core.Presets;
using FinalDPI.Core.State;
using FinalDPI.Service;
using FinalDPI.Service.Ipc;

namespace FinalDPI.Core.Tests.Service;

public sealed class SupervisorTests
{
    // ------------------------------------------------------------------ boot

    [Fact]
    public async Task Boot_WithCommitted_StartsEngine()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");

        var sup = await h.BootAsync();

        Assert.Equal(["gd-a"], h.Gd.StartedIds);
        Assert.Equal(new EngineArgsOptions(AutoAdd: true), h.Gd.Starts[0].Options);
        Assert.Equal(MainState.Working, sup.Status.State);
        Assert.Equal("gd-a", sup.Status.Method?.CandidateId);
        Assert.Equal(IspId.TurkTelekom, sup.Status.Isp);
        Assert.True(sup.LastGeneration >= 1);
        Assert.True(File.Exists(Path.Combine(h.Paths.ListsDir, GenerationWriter.ManifestFileName)));
        Assert.Contains("discord.com", File.ReadAllLines(Path.Combine(h.Paths.ListsDir, "gen-" + sup.LastGeneration, GenerationWriter.HostsFile)));
    }

    [Fact]
    public async Task Boot_NoCommitted_FirstRun()
    {
        await using var h = new SupHarness();

        var sup = await h.BootAsync();

        Assert.Equal(MainState.FirstRun, sup.Status.State);
        Assert.Empty(h.Gd.Starts);
        Assert.Empty(h.Z2.Starts);
        Assert.False(sup.Status.OwnerClaimed);
        Assert.True(sup.Status.AutoAddEnabled);
        Assert.Equal(5, sup.Status.Groups.Count);
    }

    [Fact]
    public async Task Boot_OtherToolRunning_NeedsAttentionNoEngine()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        h.Sc.Set("GoodbyeDPI", ServiceState.Running);

        var sup = await h.BootAsync();

        Assert.Equal(MainState.NeedsAttention, sup.Status.State);
        Assert.Equal(AttentionReason.OtherToolRunning, sup.Status.Attention);
        Assert.Empty(h.Gd.Starts);
        Assert.Equal(["GoodbyeDPI"], Assert.Single(h.Sink.Of<OtherToolsFoundEvent>()).Names);
        var ex = await Assert.ThrowsAsync<IpcException>(() => sup.StartTestAsync(new StartTestParams(TestMode.Standard), default));
        Assert.Equal(IpcErrors.InvalidState, ex.Code);
        await sup.TryAnotherAsync(default).ContinueWith(_ => { }); // also refused, never starts an engine
        Assert.Empty(h.Gd.Starts);
    }

    [Fact]
    public async Task Boot_CommittedMethodGoneFromCatalog_FirstRun()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-removed-in-update");

        var sup = await h.BootAsync();

        Assert.Equal(MainState.FirstRun, sup.Status.State);
        Assert.Null(h.Store.LoadState().Committed);
        Assert.Empty(h.Gd.Starts);
    }

    [Fact]
    public async Task NetworkChangeEvent_SettlesThenRetries()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        h.Net.Fixes.UnionWith(["gd-a", "gd-b"]);
        var sup = await h.BootAsync();
        h.Net.Offline = true;
        await sup.TryAnotherAsync(default);
        await h.TestDone();
        Assert.True(sup.Status.RetryOnReconnect);
        h.Net.Offline = false;

        h.Network.Raise();
        h.Network.Raise(); // a burst of address changes is handled once
        await SupHarness.Until(() => h.Clock.PendingTimers > 0, "settle delay");
        h.Clock.Advance(Supervisor.NetworkSettleDelay);

        await SupHarness.Until(() => sup.State.Committed?.CandidateId == "gd-b", "retry ran");
        await h.TestDone();
        Assert.Equal(["gd-a"], new MarkStore(h.Paths.DataDir).Get(IspId.TurkTelekom));
    }

    // ------------------------------------------------------------------ other tools (A16)

    [Fact]
    public async Task StopOtherTools_ThenRestore()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        h.Sc.Set("GoodbyeDPI", ServiceState.Running);
        h.Sc.Set("zapret", ServiceState.Stopped);
        var sup = await h.BootAsync();

        var stop = await sup.StopOtherToolsAsync(new OtherToolsParams(["GoodbyeDPI", "notepad"]), default);

        Assert.Equal(["GoodbyeDPI"], stop.Succeeded);
        Assert.Equal(OtherToolFailureKind.NotKnown, Assert.Single(stop.Failed).Kind);
        Assert.DoesNotContain("stop:notepad", h.Sc.CallList());
        Assert.Equal(["GoodbyeDPI"], sup.State.Tools);
        Assert.Equal(["GoodbyeDPI"], h.Store.LoadState().Tools);
        Assert.Equal(MainState.Working, sup.Status.State);
        Assert.Equal("gd-a", h.Gd.Running?.Id);

        var restore = await sup.RestoreOtherToolsAsync(default);

        Assert.Equal(["GoodbyeDPI"], restore.Succeeded);
        Assert.Contains("start:GoodbyeDPI", h.Sc.CallList());
        Assert.False(h.Gd.IsRunning);
        Assert.Empty(sup.State.Tools);
        Assert.Equal(AttentionReason.OtherToolRunning, sup.Status.Attention);
    }

    [Fact]
    public async Task StopOtherTools_DnscryptHandover_KeepsDnsWorking()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        h.Sc.Set("dnscrypt-proxy", ServiceState.Running);
        h.Adapters.Restore(FakeAdapters.Wifi("127.0.0.1")); // SplitWire's resolver serves the adapter
        h.Resolver.ForeignAnswers = true;
        var sup = await h.BootAsync();
        Assert.Equal(AttentionReason.OtherToolRunning, sup.Status.Attention);

        h.Resolver.ForeignAnswers = false; // their resolver is about to stop
        var stop = await sup.StopOtherToolsAsync(new OtherToolsParams(["dnscrypt-proxy"]), default);

        Assert.Equal(["dnscrypt-proxy"], stop.Succeeded);
        Assert.True(h.Resolver.IsRunning); // ours took over loopback at once
        Assert.Equal(["127.0.0.1"], h.Adapters.Get("{wifi}").V4);
        Assert.Equal(DnsChoice.Cloudflare, sup.Status.Dns.Effective);
        Assert.Equal(MainState.Working, sup.Status.State);

        await sup.RestoreOtherToolsAsync(default);

        Assert.False(h.Resolver.IsRunning);
        Assert.Contains("start:dnscrypt-proxy", h.Sc.CallList());
        Assert.Equal(["127.0.0.1"], h.Adapters.Get("{wifi}").V4); // their loopback setting is back, now served by them
        Assert.Equal(DnsChoice.Keep, sup.Status.Dns.Effective);
    }

    // ------------------------------------------------------------------ owner claim (A17)

    [Fact]
    public async Task Claim_OnlyOnce_AndGrantsListsRead()
    {
        await using var h = new SupHarness();
        var sup = await h.BootAsync();
        Assert.Equal(0, InstallClaim.Run("s3cret-token", h.Paths, h.Acl));
        Assert.Equal(PipeAuthorization.HashToken("s3cret-token"), sup.ClaimTokenHash);
        var dispatcher = new PipeDispatcher(sup);
        var owner = new PipeCaller("S-1-5-21-1-2-3-1001", false);
        var other = new PipeCaller("S-1-5-21-1-2-3-1002", false);

        // Ownerless: no mutation is allowed.
        Assert.Equal(IpcErrors.Forbidden, (await Call(dispatcher, owner, IpcMethods.SetLanguage, new SetLanguageParams(UiLanguage.En))).Error);
        Assert.Equal(IpcErrors.Forbidden, (await Call(dispatcher, owner, IpcMethods.ClaimOwner, new ClaimOwnerParams("wrong"))).Error);

        Assert.True((await Call(dispatcher, owner, IpcMethods.ClaimOwner, new ClaimOwnerParams("s3cret-token"))).Ok);

        Assert.Equal(owner.Sid, sup.OwnerSid);
        Assert.Equal(owner.Sid, h.Store.LoadSettings().OwnerSid);
        Assert.Null(sup.ClaimTokenHash);
        Assert.Contains((h.Paths.ListsDir, owner.Sid), h.Acl.Grants);
        Assert.True(sup.Status.OwnerClaimed);
        Assert.Equal(IpcErrors.Forbidden, (await Call(dispatcher, other, IpcMethods.ClaimOwner, new ClaimOwnerParams("s3cret-token"))).Error);
        await Assert.ThrowsAsync<IpcException>(() => sup.ClaimOwnerAsync(other.Sid, default));
        Assert.Equal(IpcErrors.Forbidden, (await Call(dispatcher, other, IpcMethods.SetLanguage, new SetLanguageParams(UiLanguage.En))).Error);
        Assert.True((await Call(dispatcher, owner, IpcMethods.SetLanguage, new SetLanguageParams(UiLanguage.En))).Ok);
        Assert.Equal(UiLanguage.En, sup.Status.Language);
    }

    [Fact]
    public async Task InstallClaim_NeverResetsExistingOwner()
    {
        await using var h = new SupHarness();
        h.Seed(AppSettings.Default with { OwnerSid = "S-1-5-21-9" });

        Assert.Equal(2, InstallClaim.Run("has space", h.Paths, h.Acl));
        Assert.Equal(0, InstallClaim.Run("tok", h.Paths, h.Acl));

        Assert.Equal("S-1-5-21-9", h.Store.LoadSettings().OwnerSid);
        Assert.False(PipeAuthorization.CanClaim("S-1-5-21-9", File.ReadAllText(h.Paths.ClaimFile), "tok"));
    }

    private static async Task<ResponseEnvelope> Call(PipeDispatcher d, PipeCaller caller, string method, object p)
    {
        var line = PipeProtocol.Serialize(new RequestEnvelope(1, method, PipeProtocol.ToNode(p, p.GetType())!.AsObject()));
        return PipeProtocol.Deserialize<ResponseEnvelope>(await d.HandleAsync(line, caller, () => { }, default))!;
    }

    // ------------------------------------------------------------------ lists (A5, A8)

    [Fact]
    public async Task AddEntry_WritesGenerationAndEmitsApplied()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        var sup = await h.BootAsync();
        var genBefore = sup.LastGeneration;

        var r = await sup.AddEntriesAsync(new AddEntriesParams(GroupId.Mine, "https://Example.com/x\njunk junk\ndiscord.com"), default);

        Assert.Equal(["example.com", "discord.com"], r.Added);
        Assert.Equal(ParseError.NotADomainOrIp, Assert.Single(r.Rejected).Error);
        Assert.Contains(h.Sink.Of<ListsAppliedEvent>(), e => e.Revision == r.Revision && e.State == ListsApplyState.Applying);
        await SupHarness.Until(() => sup.LastGeneration > genBefore, "new generation");
        Assert.Contains("example.com", File.ReadAllLines(Path.Combine(h.Paths.ListsDir, "gen-" + sup.LastGeneration, GenerationWriter.HostsFile)));
        Assert.DoesNotContain(h.Sink.Of<ListsAppliedEvent>(), e => e.State == ListsApplyState.Applied);

        h.Gd.AckManifest();

        await SupHarness.Until(() => h.Sink.Of<ListsAppliedEvent>().Any(e => e.Revision == r.Revision && e.State == ListsApplyState.Applied), "Applied");
        Assert.Equal(2, sup.Status.Groups.Single(g => g.Id == GroupId.Mine).Count);
        var lists = await sup.GetListsAsync(default);
        Assert.Equal(r.Revision, lists.Revision);
        Assert.NotNull(lists.Groups.Single(g => g.Id == GroupId.Mine).Entries[0].AddedAt);
    }

    [Fact]
    public async Task AddEntry_NoAck_ReportsFailed()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        var sup = await h.BootAsync();
        var genBefore = sup.LastGeneration;

        var r = await sup.AddEntriesAsync(new AddEntriesParams(GroupId.Mine, "example.com"), default);
        await SupHarness.Until(() => sup.LastGeneration > genBefore && h.Clock.PendingTimers > 0, "ack wait");
        h.Clock.Advance(TimeSpan.FromSeconds(6));

        await SupHarness.Until(() => h.Sink.Of<ListsAppliedEvent>().Any(e => e.Revision == r.Revision && e.State == ListsApplyState.Failed), "Failed");
    }

    [Fact]
    public async Task AddEntry_EngineOff_EmitsSaved()
    {
        await using var h = new SupHarness();
        var sup = await h.BootAsync();

        var r = await sup.AddEntriesAsync(new AddEntriesParams(GroupId.Mine, "example.com"), default);

        await SupHarness.Until(() => h.Sink.Of<ListsAppliedEvent>().Any(e => e.Revision == r.Revision && e.State == ListsApplyState.Saved), "Saved");
        Assert.Equal(1, h.Store.LoadState() is not null ? new ListStore(h.Paths.DataDir).Load().Group(GroupId.Mine).Entries.Count : 0);
    }

    [Fact]
    public async Task Whitelist_ResolvedIntoSoftExclude_AndCoversAdds()
    {
        await using var h = new SupHarness();
        var sup = await h.BootAsync();

        await sup.AddWhitelistAsync(new AddWhitelistParams("example.org"), default);
        var r = await sup.AddEntriesAsync(new AddEntriesParams(GroupId.Mine, "status.example.org\nfine.example.net"), default);

        Assert.Equal(["fine.example.net"], r.Added);
        Assert.Equal(new WhitelistedLine("status.example.org", "example.org"), Assert.Single(r.Whitelisted));
        await SupHarness.Until(() => h.Sink.Of<ListsAppliedEvent>().Any(e => e.Revision == r.Revision && e.State == ListsApplyState.Saved), "Saved");
        var gen = Path.Combine(h.Paths.ListsDir, "gen-" + sup.LastGeneration);
        Assert.Equal(["203.0.113.7"], File.ReadAllLines(Path.Combine(gen, GenerationWriter.IpsSoftExcludeFile)));
        Assert.Equal(["example.org"], File.ReadAllLines(Path.Combine(gen, GenerationWriter.HostsExcludeFile)));
    }

    [Fact]
    public async Task AddEntry_AdultListOn_AppliedWithin2s()
    {
        await using var h = new SupHarness();
        h.BuiltIns.Adult = Enumerable.Range(0, 450_000).Select(i => new Entry(EntryKind.Domain, $"site{i:D6}.example")).ToList();
        h.SeedCommitted("gd-a");
        var sup = await h.BootAsync();
        await sup.SetGroupAsync(new SetGroupParams(GroupId.Adult, true), default);
        await SupHarness.Until(() => h.Sink.Of<ListsAppliedEvent>().Length > 0, "adult applying");
        var genBefore = sup.LastGeneration;
        await SupHarness.Until(() => sup.LastGeneration > genBefore, "adult generation", 30_000);
        h.Gd.AckManifest();

        var sw = Stopwatch.StartNew();
        var r = await sup.AddEntriesAsync(new AddEntriesParams(GroupId.Mine, "example.com"), default);
        var gen = sup.LastGeneration;
        await SupHarness.Until(() => sup.LastGeneration > gen, "edit generation", 10_000);
        h.Gd.AckManifest(); // the fork acknowledges as soon as the manifest changes
        await SupHarness.Until(() => h.Sink.Of<ListsAppliedEvent>().Any(e => e.Revision == r.Revision && e.State == ListsApplyState.Applied), "Applied", 10_000);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"edit took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task AutoHost_AddsUnlessWhitelisted_Coalesced()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        var sup = await h.BootAsync();
        await sup.AddWhitelistAsync(new AddWhitelistParams("example.org"), default);
        await SupHarness.Until(() => h.Sink.Of<ListsAppliedEvent>().Any(e => e.State != ListsApplyState.Applying) || sup.LastGeneration > 1, "whitelist generation");
        h.Gd.AckManifest();
        var genBefore = sup.LastGeneration;

        h.Gd.Emit(new AutoHost("a.example.com"));
        h.Gd.Emit(new AutoHost("b.example.net"));
        h.Gd.Emit(new AutoHost("x.example.org")); // whitelisted parent: never auto-added
        h.Gd.Emit(new AutoHost("a.example.com")); // duplicate within the window

        Assert.Equal(3, sup.AutoAdd.PendingCount);
        Assert.Empty(h.Sink.Of<AutoAddedEvent>());

        h.Clock.Advance(TimeSpan.FromSeconds(10));

        await SupHarness.Until(() => h.Sink.Of<AutoAddedEvent>().Length == 1, "one coalesced event");
        var e = Assert.Single(h.Sink.Of<AutoAddedEvent>());
        Assert.Equal(2, e.Count);
        Assert.Equal(["a.example.com", "b.example.net"], e.Hosts);
        Assert.Equal(["a.example.com", "b.example.net"], sup.Lists.Group(GroupId.AutoAdded).Entries.Select(x => x.Value));
        Assert.Equal(genBefore + 1, sup.LastGeneration); // one generation for the batch
    }

    [Fact]
    public async Task AutoHost_AutoAddOff_Ignored()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        h.Seed(AppSettings.Default with { AutoAddEnabled = false });
        var sup = await h.BootAsync();

        h.Gd.Emit(new AutoHost("a.example.com"));

        Assert.Equal(0, sup.AutoAdd.PendingCount);
        Assert.Equal(new EngineArgsOptions(AutoAdd: false), h.Gd.Starts[0].Options);
    }

    [Fact]
    public async Task ZapretAutoFile_MirroredIntoAutoAdded()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("z2-a");
        var sup = await h.BootAsync();
        Assert.Equal("z2-a", h.Z2.Running?.Id);
        var auto = EngineArgs.ZapretListPath(new EnginePaths(h.Paths.Zapret2Dir, h.Paths.ListsDir), EngineArgs.ZapretAutoHosts);
        Assert.True(File.Exists(auto));
        Assert.True(File.Exists(EngineArgs.ZapretListPath(new EnginePaths(h.Paths.Zapret2Dir, h.Paths.ListsDir), EngineArgs.ZapretHosts)));

        File.WriteAllText(auto, "blocked.example.com\n");
        sup.AutoAdd.ScanZapretFile(auto);
        h.Clock.Advance(TimeSpan.FromSeconds(10));

        await SupHarness.Until(() => sup.Lists.Group(GroupId.AutoAdded).Entries.Count == 1, "mirrored");
        Assert.Single(h.Z2.Starts); // auto-add regeneration does not restart winws2

        // Removing it also removes it from Zapret2's own auto list.
        await sup.RemoveEntryAsync(new RemoveEntryParams(GroupId.AutoAdded, "blocked.example.com"), default);
        Assert.DoesNotContain("blocked.example.com", File.ReadAllText(auto));
    }

    [Fact]
    public async Task ListEdit_Zapret2_RestartsAndReportsApplied()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("z2-a");
        var sup = await h.BootAsync();

        var r = await sup.AddEntriesAsync(new AddEntriesParams(GroupId.Mine, "example.com"), default);

        await SupHarness.Until(() => h.Sink.Of<ListsAppliedEvent>().Any(e => e.Revision == r.Revision && e.State == ListsApplyState.Applied), "Applied");
        Assert.Equal(2, h.Z2.Starts.Count);
        var hosts = EngineArgs.ZapretListPath(new EnginePaths(h.Paths.Zapret2Dir, h.Paths.ListsDir), EngineArgs.ZapretHosts);
        Assert.Contains("example.com", File.ReadAllLines(hosts));
    }

    // ------------------------------------------------------------------ crashes (spec §13, A13)

    [Fact]
    public async Task EngineCrash3x_NeedsAttention_RestoresPrevious()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-b", previous: "gd-a");
        var sup = await h.BootAsync();
        Assert.Equal(["gd-b"], h.Gd.StartedIds);

        h.Gd.Crash();
        await SupHarness.Until(() => h.Clock.PendingTimers > 0, "restart scheduled (1 s)");
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await SupHarness.Until(() => h.Gd.StartedIds.Length == 2, "restart 1");

        h.Gd.Crash();
        await SupHarness.Until(() => h.Clock.PendingTimers > 0, "restart scheduled (5 s)");
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await SupHarness.Until(() => h.Gd.StartedIds.Length == 3, "restart 2");
        Assert.Equal(MainState.Working, sup.Status.State);

        h.Gd.Crash();
        await SupHarness.Until(() => h.Gd.StartedIds.Length == 4, "previous started");

        Assert.Equal(["gd-b", "gd-b", "gd-b", "gd-a"], h.Gd.StartedIds);
        await SupHarness.Until(() => sup.Status.Attention == AttentionReason.EngineFailed, "attention");
        Assert.Equal(MainState.NeedsAttention, sup.Status.State);
        Assert.Equal("gd-a", sup.Status.Method?.CandidateId);
        Assert.Equal("gd-a", h.Store.LoadState().Committed?.CandidateId);
        Assert.Null(h.Store.LoadState().Previous);
    }

    [Fact]
    public async Task EngineCrash3x_NoPrevious_StaysOff()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        var sup = await h.BootAsync();

        h.Gd.Crash();
        await SupHarness.Until(() => h.Clock.PendingTimers > 0, "restart 1 scheduled");
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await SupHarness.Until(() => h.Gd.StartedIds.Length == 2, "restart 1");
        h.Gd.Crash();
        await SupHarness.Until(() => h.Clock.PendingTimers > 0, "restart 2 scheduled");
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await SupHarness.Until(() => h.Gd.StartedIds.Length == 3, "restart 2");
        h.Gd.Crash();

        await SupHarness.Until(() => sup.Status.Attention == AttentionReason.EngineFailed, "attention");
        Assert.False(h.Gd.IsRunning);
        Assert.Equal(3, h.Gd.StartedIds.Length);
    }

    // ------------------------------------------------------------------ tests: try another, offline, voice

    [Fact]
    public async Task TryAnother_Debounced_MarksOnce()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        h.Net.Fixes.UnionWith(["gd-a", "gd-b"]);
        var sup = await h.BootAsync();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Net.Hold = ct => hold.Task.WaitAsync(ct);

        await sup.TryAnotherAsync(default);            // window click
        Assert.Equal(MainState.Testing, sup.Status.State);
        await sup.TryAnotherAsync(default);            // tray click while the search runs: ignored
        h.Net.Hold = null;
        hold.SetResult();
        await h.TestDone();
        await sup.TryAnotherAsync(default);            // a late duplicate within the debounce window: ignored

        Assert.Equal(["gd-a"], new MarkStore(h.Paths.DataDir).Get(IspId.TurkTelekom));
        Assert.Equal("gd-b", sup.State.Committed?.CandidateId);
        Assert.Equal("gd-a", sup.State.Previous?.CandidateId);
        Assert.Equal(MainState.Working, sup.Status.State);
        Assert.Equal(LastTestOutcome.Winner, sup.Status.LastTest?.Outcome);
        Assert.True(sup.Status.HasMarkedMethods);
        Assert.Contains(h.Sink.Of<TestProgressEvent>(), p => p.Step == Core.Ipc.TestStep.CheckingDiscord);
    }

    [Fact]
    public async Task TrialEngines_AutoAddOff_CommittedOn()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        h.Net.Fixes.UnionWith(["gd-b"]);
        var sup = await h.BootAsync();

        await sup.TryAnotherAsync(default);
        await h.TestDone();

        var gdB = h.Gd.Starts.Where(s => s.Candidate.Id == "gd-b").Select(s => s.Options).ToList();
        Assert.All(gdB.Take(gdB.Count - 1), o => Assert.Equal(new EngineArgsOptions(AutoAdd: false), o));
        Assert.Equal(new EngineArgsOptions(AutoAdd: true), gdB[^1]); // committed: restarted with auto-add (A20)
        Assert.Equal("gd-b", h.Gd.Running?.Id);
    }

    [Fact]
    public async Task Offline_RetriesOnReconnect()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        h.Net.Fixes.UnionWith(["gd-a", "gd-b"]);
        var sup = await h.BootAsync();
        h.Net.Offline = true;

        await sup.TryAnotherAsync(default);
        await h.TestDone();

        Assert.Equal(AttentionReason.Offline, sup.Status.Attention);
        Assert.True(sup.Status.RetryOnReconnect);
        Assert.Empty(new MarkStore(h.Paths.DataDir).Get(IspId.TurkTelekom));
        Assert.Equal("gd-a", h.Gd.Running?.Id); // committed restored

        h.Net.Offline = false;
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await sup.OnNetworkChangedAsync();
        await h.TestDone();

        Assert.False(sup.Status.RetryOnReconnect);
        Assert.Equal(["gd-a"], new MarkStore(h.Paths.DataDir).Get(IspId.TurkTelekom));
        Assert.Equal("gd-b", sup.State.Committed?.CandidateId);
        Assert.Equal(MainState.Working, sup.Status.State);
    }

    [Fact]
    public async Task VoiceNo_TrialKeepsPreviousUntilYes()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        h.Net.Fixes.UnionWith(["gd-a", "z2-va"]);
        var sup = await h.BootAsync();

        await sup.VoiceAnswerAsync(new VoiceAnswerParams(VoiceAnswerKind.No), default);
        await h.TestDone();

        Assert.Equal("z2-va", h.Z2.Running?.Id);
        Assert.Equal("z2-va", sup.Status.Method?.CandidateId);
        Assert.Equal(VoiceState.Unchecked, sup.Status.Voice);
        Assert.True(sup.Status.VoiceTrial);                                   // the app asks again, offers "use previous"
        Assert.NotNull(sup.Status.LastTest?.Results);                         // per-group results for the summary
        Assert.Equal("gd-a", sup.State.Committed?.CandidateId);              // still the committed config
        Assert.Equal("gd-a", h.Store.LoadState().Committed?.CandidateId);    // and on disk: a reboot starts gd-a
        Assert.Empty(new MarkStore(h.Paths.DataDir).Get(IspId.TurkTelekom)); // VoiceNo never marks

        await sup.VoiceAnswerAsync(new VoiceAnswerParams(VoiceAnswerKind.Yes), default);

        Assert.Equal("z2-va", h.Store.LoadState().Committed?.CandidateId);
        Assert.Equal("gd-a", h.Store.LoadState().Previous?.CandidateId);
        Assert.Equal(VoiceState.Confirmed, sup.Status.Voice);
        Assert.False(sup.Status.VoiceTrial);
        Assert.Equal("z2-va", h.Z2.Running?.Id);
    }

    [Fact]
    public async Task VoiceNo_OnTrial_RestoresPrevious()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        h.Net.Fixes.UnionWith(["gd-a", "z2-va"]);
        var sup = await h.BootAsync();
        await sup.VoiceAnswerAsync(new VoiceAnswerParams(VoiceAnswerKind.No), default);
        await h.TestDone();

        await sup.VoiceAnswerAsync(new VoiceAnswerParams(VoiceAnswerKind.No), default); // "keep the old one"

        Assert.False(h.Z2.IsRunning);
        Assert.Equal("gd-a", h.Gd.Running?.Id);
        Assert.Equal("gd-a", sup.Status.Method?.CandidateId);
        Assert.Equal(VoiceState.NotWorking, sup.Status.Voice);
        Assert.False(sup.Status.VoiceTrial);
        Assert.Equal("gd-a", h.Store.LoadState().Committed?.CandidateId);
    }

    [Fact]
    public async Task VoiceLater_And_Yes_BoundToNetworkAndMethod()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        var sup = await h.BootAsync();

        await sup.VoiceAnswerAsync(new VoiceAnswerParams(VoiceAnswerKind.Later), default);
        Assert.Equal(VoiceState.Later, sup.Status.Voice);
        await sup.VoiceAnswerAsync(new VoiceAnswerParams(VoiceAnswerKind.Yes), default);
        Assert.Equal(VoiceState.Confirmed, sup.Status.Voice);

        await sup.SetIspAsync(new SetIspParams(IspId.Superonline), default); // another network
        Assert.Equal(VoiceState.Unchecked, sup.Status.Voice);
    }

    [Fact]
    public async Task FirstRun_NothingToFix_RunsObserveOnlyFork()
    {
        await using var h = new SupHarness();
        h.Net.AlreadyWorking = true;
        var sup = await h.BootAsync();

        await sup.StartTestAsync(new StartTestParams(TestMode.Standard), default);
        await h.TestDone();

        Assert.Equal(MainState.NothingToFix, sup.Status.State);
        Assert.Null(sup.Status.Method);
        Assert.Equal(Supervisor.ObserveCandidate.Id, h.Gd.Running?.Id);
        Assert.Equal(new EngineArgsOptions(AutoAdd: true, ObserveOnly: true), h.Gd.Starts[^1].Options);
        Assert.Equal(new SavedConfig(null), h.Store.LoadState().Committed);
    }

    [Fact]
    public async Task AutoAddOff_NoObserveEngine()
    {
        await using var h = new SupHarness();
        h.SeedCommitted(null);
        h.Seed(AppSettings.Default with { AutoAddEnabled = false });
        var sup = await h.BootAsync();

        Assert.Equal(MainState.NothingToFix, sup.Status.State);
        Assert.Empty(h.Gd.Starts);

        await sup.SetAutoAddAsync(new SetAutoAddParams(true), default); // live toggle (A20)
        Assert.Equal(Supervisor.ObserveCandidate.Id, h.Gd.Running?.Id);

        await sup.SetAutoAddAsync(new SetAutoAddParams(false), default);
        Assert.False(h.Gd.IsRunning);
    }

    [Fact]
    public async Task Failed_NeedsAttention_NoneWorked_CommittedKept()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        var sup = await h.BootAsync(); // nothing in Fixes: no candidate helps

        await sup.TryAnotherAsync(default);
        await h.TestDone();

        Assert.Equal(AttentionReason.NoneWorked, sup.Status.Attention);
        Assert.Equal("gd-a", h.Gd.Running?.Id); // restored
        Assert.Equal("gd-a", sup.State.Committed?.CandidateId);
        Assert.Equal(LastTestOutcome.Failed, sup.Status.LastTest?.Outcome);
        Assert.True(File.Exists(h.Paths.LastTestFile));
    }

    [Fact]
    public async Task AllMarked_NeedsAttention_ThenResetMarks()
    {
        await using var h = new SupHarness();
        var marks = new MarkStore(h.Paths.DataDir);
        foreach (var id in new[] { "gd-a", "gd-b", "z2-a" })
            marks.Mark(IspId.TurkTelekom, id);
        h.SeedCommitted(null);
        var sup = await h.BootAsync();

        await sup.TryAnotherAsync(default);
        await h.TestDone();

        Assert.Equal(AttentionReason.AllMarked, sup.Status.Attention);
        Assert.True(sup.Status.HasMarkedMethods);
        await sup.ResetMarksAsync(new ResetMarksParams(MarkScope.Network), default);
        Assert.False(sup.Status.HasMarkedMethods);
    }

    [Fact]
    public async Task Cancel_BypassesQueue_RestoresPrevious()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        var sup = await h.BootAsync();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Net.Hold = ct => hold.Task.WaitAsync(ct);
        await sup.StartTestAsync(new StartTestParams(TestMode.Standard), default);
        Assert.Equal(MainState.Testing, sup.Status.State);

        await sup.CancelTestAsync(default);
        await h.TestDone();
        h.Net.Hold = null;

        Assert.Equal(MainState.Working, sup.Status.State);
        Assert.Equal("gd-a", h.Gd.Running?.Id);
        Assert.Equal(LastTestOutcome.Cancelled, sup.Status.LastTest?.Outcome);
    }

    // ------------------------------------------------------------------ health (spec §10, A12)

    [Fact]
    public async Task Health_3Failures_RunsQuickTest()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        h.Net.Fixes.UnionWith(["gd-a", "gd-b"]);
        var sup = await h.BootAsync();
        Assert.Equal(HealthVerdict.Healthy, await sup.RunHealthCheckAsync(default));
        h.Net.BrokenId = "gd-a"; // the ISP started blocking the method

        Assert.Equal(HealthVerdict.Failing, await sup.RunHealthCheckAsync(default));
        Assert.Equal(HealthVerdict.Failing, await sup.RunHealthCheckAsync(default));
        Assert.Equal(HealthVerdict.RunQuickTest, await sup.RunHealthCheckAsync(default));
        await h.TestDone();

        Assert.Equal("gd-b", sup.State.Committed?.CandidateId);
        Assert.Equal(MainState.Working, sup.Status.State);
        Assert.Empty(new MarkStore(h.Paths.DataDir).Get(IspId.TurkTelekom)); // health never marks
        Assert.Contains("\"trigger\": \"health\"", File.ReadAllText(h.Paths.LastTestFile));
    }

    [Fact]
    public async Task Health_NetworkDown_NoTest()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        h.Net.Fixes.Add("gd-a");
        var sup = await h.BootAsync();
        h.Net.Offline = true;

        for (var i = 0; i < 5; i++)
            Assert.Equal(HealthVerdict.NetworkDown, await sup.RunHealthCheckAsync(default));

        Assert.Equal(MainState.Working, sup.Status.State);
        Assert.Equal(["gd-a"], h.Gd.StartedIds);
        Assert.Null(sup.Status.LastTest);
    }

    // ------------------------------------------------------------------ broken system DNS (dead 127.0.0.1)

    /// <summary>The field case: the adapter points at 127.0.0.1 and nothing listens there unless our resolver runs.</summary>
    private static void DeadLoopback(SupHarness h)
    {
        h.Adapters.Restore(FakeAdapters.Wifi("127.0.0.1"));
        h.Net.SystemDnsDead = () => !h.Resolver.IsRunning;
    }

    [Fact]
    public async Task Boot_DeadLoopback_Automatic_TakesOver()
    {
        await using var h = new SupHarness();
        DeadLoopback(h);

        var sup = await h.BootAsync();

        Assert.True(h.Resolver.IsRunning); // our resolver answers on loopback at once
        Assert.Equal(["127.0.0.1"], h.Adapters.Get("{wifi}").V4);
        Assert.Equal(DnsChoice.Cloudflare, sup.Status.Dns.Effective);
        Assert.Equal(DnsChoice.Cloudflare, h.Store.LoadState().DnsEffective);
        Assert.Equal(MainState.FirstRun, sup.Status.State); // not "offline", not attention
        Assert.Equal(["127.0.0.1"], Assert.Single(h.Dns.Ownership!.Originals).V4); // the dead original is journalled

        // Stopping the service restores the user's DNS — but never the dead loopback: DHCP instead.
        await sup.StopAsync(default);
        Assert.False(h.Resolver.IsRunning);
        Assert.True(h.Adapters.Get("{wifi}").V4Dhcp);
    }

    [Fact]
    public async Task Boot_DeadLoopback_Automatic_ThenFirstTestFindsWinner()
    {
        await using var h = new SupHarness();
        DeadLoopback(h);
        h.Net.Fixes.Add("gd-a");
        var sup = await h.BootAsync();

        await sup.StartTestAsync(new StartTestParams(TestMode.Standard), default);
        await h.TestDone();

        Assert.Equal("gd-a", sup.State.Committed?.CandidateId);
        Assert.Equal(DnsChoice.Cloudflare, sup.State.Committed?.Dns);
        Assert.Equal(MainState.Working, sup.Status.State);
    }

    [Fact]
    public async Task Boot_DeadLoopback_Keep_NeedsAttention()
    {
        await using var h = new SupHarness();
        h.Seed(AppSettings.Default with { Dns = DnsChoice.Keep });
        h.SeedCommitted("gd-a");
        DeadLoopback(h);

        var sup = await h.BootAsync();

        Assert.False(h.Resolver.IsRunning);
        Assert.Equal(["127.0.0.1"], h.Adapters.Get("{wifi}").V4); // untouched
        Assert.Equal(MainState.NeedsAttention, sup.Status.State);
        Assert.Equal(AttentionReason.SystemDnsBroken, sup.Status.Attention);
        Assert.Equal("gd-a", h.Gd.Running?.Id); // the method keeps running

        // "Şifreli DNS'i aç"
        await sup.SetDnsAsync(new SetDnsParams(DnsChoice.Cloudflare), default);
        Assert.True(h.Resolver.IsRunning);
        Assert.Null(sup.Status.Attention);
        Assert.Equal(MainState.Working, sup.Status.State);
    }

    [Fact]
    public async Task Boot_LiveLoopback_LeftAlone()
    {
        await using var h = new SupHarness();
        h.Adapters.Restore(FakeAdapters.Wifi("127.0.0.1"));
        h.Resolver.ForeignAnswers = true; // someone's resolver works there

        var sup = await h.BootAsync();

        Assert.False(h.Resolver.IsRunning);
        Assert.Equal(DnsChoice.Keep, sup.Status.Dns.Effective);
        Assert.Null(sup.Status.Attention);
    }

    [Fact]
    public async Task Boot_UncommittedDnsSwitch_RestoredToUserDns()
    {
        await using var h = new SupHarness();
        await h.Dns.ApplyAsync(DnsChoice.Cloudflare, null, default); // a test switched DNS, then the service died
        h.Resolver.Crash();

        var sup = await h.BootAsync();

        Assert.Equal(["192.168.1.1"], h.Adapters.Get("{wifi}").V4);
        Assert.Null(h.Dns.Ownership);
        Assert.Equal(DnsChoice.Keep, sup.Status.Dns.Effective);
    }

    [Fact]
    public async Task Test_SystemDnsBroken_Automatic_AppliesEncryptedDns()
    {
        await using var h = new SupHarness();
        h.Net.SystemDnsDead = () => !h.Resolver.IsRunning; // a dead non-loopback DNS: only the test can tell
        h.Net.Fixes.Add("gd-a");
        var sup = await h.BootAsync();
        Assert.False(h.Resolver.IsRunning);

        await sup.StartTestAsync(new StartTestParams(TestMode.Standard), default);
        await h.TestDone();

        Assert.Equal(MainState.Working, sup.Status.State);
        Assert.Equal(new SavedConfig("gd-a", DnsChoice.Cloudflare), sup.State.Committed);
        Assert.True(h.Resolver.IsRunning);
    }

    [Fact]
    public async Task Test_SystemDnsBroken_Keep_NeedsAttention_NotOffline()
    {
        await using var h = new SupHarness();
        h.Seed(AppSettings.Default with { Dns = DnsChoice.Keep });
        h.Net.SystemDnsDead = () => !h.Resolver.IsRunning;
        var sup = await h.BootAsync();

        await sup.StartTestAsync(new StartTestParams(TestMode.Standard), default);
        await h.TestDone();

        Assert.Equal(MainState.NeedsAttention, sup.Status.State);
        Assert.Equal(AttentionReason.SystemDnsBroken, sup.Status.Attention);
        Assert.False(sup.Status.RetryOnReconnect);
        Assert.Equal(LastTestOutcome.SystemDnsBroken, sup.Status.LastTest?.Outcome);
        Assert.False(h.Resolver.IsRunning);
        Assert.Equal(["192.168.1.1"], h.Adapters.Get("{wifi}").V4);
    }

    [Fact]
    public async Task Health_SystemDnsBroken_Automatic_TakesOver()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        h.Net.Fixes.Add("gd-a");
        var sup = await h.BootAsync();
        h.Net.SystemDnsDead = () => !h.Resolver.IsRunning; // the user's DNS died later

        Assert.Equal(HealthVerdict.SystemDnsBroken, await sup.RunHealthCheckAsync(default));

        Assert.True(h.Resolver.IsRunning);
        Assert.Equal(DnsChoice.Cloudflare, sup.Status.Dns.Effective);
        Assert.Equal(new SavedConfig("gd-a", DnsChoice.Cloudflare), sup.State.Committed);
        Assert.Equal(MainState.Working, sup.Status.State);
        Assert.Equal(HealthVerdict.Healthy, await sup.RunHealthCheckAsync(default));
    }

    [Fact]
    public async Task Health_SystemDnsBroken_Keep_Attention_ClearsWhenFixed()
    {
        await using var h = new SupHarness();
        h.Seed(AppSettings.Default with { Dns = DnsChoice.Keep });
        h.SeedCommitted("gd-a");
        h.Net.Fixes.Add("gd-a");
        var sup = await h.BootAsync();
        h.Net.SystemDnsDead = () => true;

        for (var i = 0; i < 4; i++)
            Assert.Equal(HealthVerdict.SystemDnsBroken, await sup.RunHealthCheckAsync(default)); // never "network down"

        Assert.Equal(AttentionReason.SystemDnsBroken, sup.Status.Attention);
        Assert.False(h.Resolver.IsRunning);
        Assert.Null(sup.Status.LastTest); // no test was started

        h.Net.SystemDnsDead = null; // the user fixed the adapter
        Assert.Equal(HealthVerdict.Healthy, await sup.RunHealthCheckAsync(default));
        Assert.Null(sup.Status.Attention);
        Assert.Equal(MainState.Working, sup.Status.State);
    }

    // ------------------------------------------------------------------ pause

    [Fact]
    public async Task Pause_ThenResume()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        var sup = await h.BootAsync();

        await sup.PauseAsync(new PauseParams(15), default);

        Assert.False(h.Gd.IsRunning);
        Assert.Equal(MainState.Paused, sup.Status.State);
        Assert.Equal(h.Clock.GetUtcNow().AddMinutes(15), sup.Status.PausedUntil);

        h.Clock.Advance(TimeSpan.FromMinutes(15));
        await SupHarness.Until(() => h.Gd.IsRunning, "resumed by timer");
        await SupHarness.Until(() => sup.Status.State == MainState.Working, "working");

        await sup.PauseAsync(new PauseParams(60), default);
        await sup.ResumeAsync(default);
        Assert.Equal("gd-a", h.Gd.Running?.Id);
        Assert.Null(sup.Status.PausedUntil);
    }

    // ------------------------------------------------------------------ DNS (spec §11)

    [Fact]
    public async Task SetDns_AppliesAndKeepRestores()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        var sup = await h.BootAsync();

        await sup.SetDnsAsync(new SetDnsParams(DnsChoice.Google), default);
        Assert.Equal(["127.0.0.1"], h.Adapters.Get("{wifi}").V4);
        Assert.Equal(DnsChoice.Google, sup.Status.Dns.Effective);
        Assert.Equal(DnsChoice.Google, h.Store.LoadState().Committed?.Dns);

        await sup.SetDnsAsync(new SetDnsParams(DnsChoice.Keep), default);
        Assert.Equal(["192.168.1.1"], h.Adapters.Get("{wifi}").V4);
        Assert.Equal(DnsChoice.Keep, sup.Status.Dns.Effective);

        var bad = await Assert.ThrowsAsync<IpcException>(() => sup.SetDnsAsync(new SetDnsParams(DnsChoice.Custom, "not a resolver"), default));
        Assert.Equal(IpcErrors.BadRequest, bad.Code);
    }

    [Fact]
    public async Task ResolverExit_CannotRestart_ResolverFailed()
    {
        await using var h = new SupHarness();
        h.Seed(PersistedState.Default with { Committed = new SavedConfig("gd-a", DnsChoice.Cloudflare), DnsEffective = DnsChoice.Cloudflare });
        var sup = await h.BootAsync();
        Assert.True(h.Resolver.IsRunning); // re-applied at boot
        Assert.Equal(["127.0.0.1"], h.Adapters.Get("{wifi}").V4);

        h.Resolver.Crash();
        h.Resolver.Healthy = false;
        sup.NotifyResolverExited();

        await SupHarness.Until(() => sup.Status.Attention == AttentionReason.ResolverFailed, "resolver failed");
        Assert.Equal(["192.168.1.1"], h.Adapters.Get("{wifi}").V4); // the user's DNS is back
        Assert.Equal(DnsChoice.Keep, sup.Status.Dns.Effective);
    }

    [Fact]
    public async Task Shutdown_StopsEngine_RestoresDns_KeepsChoiceForBoot()
    {
        await using var h = new SupHarness();
        h.Seed(PersistedState.Default with { Committed = new SavedConfig("gd-a", DnsChoice.Cloudflare), DnsEffective = DnsChoice.Cloudflare });
        var sup = await h.BootAsync();

        await sup.StopAsync(default);

        Assert.False(h.Gd.IsRunning);
        Assert.False(h.Resolver.IsRunning);
        Assert.Equal(["192.168.1.1"], h.Adapters.Get("{wifi}").V4);
        Assert.Equal(DnsChoice.Cloudflare, h.Store.LoadState().DnsEffective);
    }

    // ------------------------------------------------------------------ settings, diagnostics

    [Fact]
    public async Task Settings_PersistedAndInStatus()
    {
        await using var h = new SupHarness();
        var sup = await h.BootAsync();

        await sup.SetLanguageAsync(new SetLanguageParams(UiLanguage.En), default);
        await sup.SetTrayIconAsync(new SetTrayIconParams(false), default);
        await sup.SetIspAsync(new SetIspParams(IspId.Vodafone), default);

        Assert.Equal(UiLanguage.En, sup.Status.Language);
        Assert.False(sup.Status.TrayIconVisible);
        Assert.Equal(IspId.Vodafone, sup.Status.Isp);
        Assert.Equal(IspId.TurkTelekom, sup.Status.IspDetected);
        var saved = h.Store.LoadSettings();
        Assert.Equal((UiLanguage.En, false, (IspId?)IspId.Vodafone), (saved.Language, saved.TrayIconVisible, saved.IspOverride));
        Assert.Contains(h.Sink.Of<ServiceStatus>(), s => s.Language == UiLanguage.En);
    }

    [Fact]
    public async Task ExportDiagnostics_NoSidNoLists()
    {
        await using var h = new SupHarness();
        h.Seed(AppSettings.Default with { OwnerSid = "S-1-5-21-777" });
        var sup = await h.BootAsync();
        await sup.AddEntriesAsync(new AddEntriesParams(GroupId.Mine, "secret-site.example"), default);
        Directory.CreateDirectory(h.Paths.LogsDir);
        File.WriteAllText(Path.Combine(h.Paths.LogsDir, "service-20261206.log"), "hello log");

        var result = await sup.ExportDiagnosticsAsync(default);

        Assert.StartsWith(h.Paths.DiagnosticsDir, result.Path);
        using var zip = System.IO.Compression.ZipFile.OpenRead(result.Path);
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("settings.json", names);
        Assert.Contains("logs/service-20261206.log", names);
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            var text = reader.ReadToEnd();
            Assert.DoesNotContain("S-1-5-21-777", text);
            Assert.DoesNotContain("secret-site", text);
        }
    }

    // ------------------------------------------------------------------ method picked by hand

    [Fact]
    public async Task SetMethod_CommitsPinsAndSwitchesEngine()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        var sup = await h.BootAsync();
        Assert.False(sup.Status.MethodManual);

        await sup.SetMethodAsync(new SetMethodParams("z2-a"), default);

        Assert.False(h.Gd.IsRunning);
        Assert.Equal("z2-a", h.Z2.Running?.Id);
        Assert.Equal(MainState.Working, sup.Status.State);
        Assert.Equal("z2-a", sup.Status.Method?.CandidateId);
        Assert.True(sup.Status.MethodManual);
        var saved = h.Store.LoadState();
        Assert.Equal(new SavedConfig("z2-a", DnsChoice.Keep, Manual: true), saved.Committed);
        Assert.Equal("gd-a", saved.Previous?.CandidateId);
    }

    [Fact]
    public async Task SetMethod_UnknownId_NotFound_NothingChanges()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        var sup = await h.BootAsync();

        var ex = await Assert.ThrowsAsync<IpcException>(() => sup.SetMethodAsync(new SetMethodParams("gd-observe"), default));

        Assert.Equal(IpcErrors.NotFound, ex.Code);
        Assert.Equal("gd-a", h.Gd.Running?.Id);
        Assert.Equal("gd-a", sup.State.Committed?.CandidateId);
    }

    [Fact]
    public async Task SetMethod_Pinned_HealthDoesNotReplace_AutomaticDoesAgain()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-b");
        h.Net.Fixes.UnionWith(["gd-a", "gd-b"]);
        var sup = await h.BootAsync();
        await sup.SetMethodAsync(new SetMethodParams("gd-a"), default);
        h.Net.BrokenId = "gd-a";

        for (var i = 0; i < 3; i++) await sup.RunHealthCheckAsync(default); // the third would have started a search

        Assert.False(sup.IsTesting);
        Assert.Equal("gd-a", sup.State.Committed?.CandidateId);
        Assert.True(sup.Status.MethodManual);

        await sup.SetMethodAsync(new SetMethodParams(null), default); // Otomatik: what runs keeps running
        Assert.False(sup.Status.MethodManual);
        Assert.Equal("gd-a", h.Gd.Running?.Id);

        Assert.Equal(HealthVerdict.Failing, await sup.RunHealthCheckAsync(default));
        Assert.Equal(HealthVerdict.Failing, await sup.RunHealthCheckAsync(default));
        Assert.Equal(HealthVerdict.RunQuickTest, await sup.RunHealthCheckAsync(default));
        await h.TestDone();
        Assert.Equal("gd-b", sup.State.Committed?.CandidateId);
    }

    [Fact]
    public async Task SetMethod_Pinned_TryAnotherHandsBackToAutomatic()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-b");
        h.Net.Fixes.UnionWith(["gd-a", "gd-b"]);
        var sup = await h.BootAsync();
        await sup.SetMethodAsync(new SetMethodParams("gd-a"), default);

        await sup.TryAnotherAsync(default);
        await h.TestDone();

        Assert.Equal("gd-b", sup.State.Committed?.CandidateId);
        Assert.False(sup.Status.MethodManual);
    }

    [Fact]
    public async Task SetMethod_FromNothingToFix_StartsThatMethod_AndSurvivesRestart()
    {
        await using var h = new SupHarness();
        h.SeedCommitted(null);
        var sup = await h.BootAsync();
        Assert.Equal(MainState.NothingToFix, sup.Status.State);

        await sup.SetMethodAsync(new SetMethodParams("gd-b"), default);

        Assert.Equal("gd-b", h.Gd.Running?.Id);
        Assert.Equal(MainState.Working, sup.Status.State);
        await sup.DisposeAsync();

        await using var h2 = new SupHarness();
        h2.Seed(h.Store.LoadState());
        var again = await h2.BootAsync();
        Assert.Equal("gd-b", h2.Gd.Running?.Id);
        Assert.True(again.Status.MethodManual);
    }

    // ------------------------------------------------------------------ on/off

    [Fact]
    public async Task SetEnabled_Off_StopsEngineAndStaysOffAcrossRestart_OnStartsAgain()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        h.Net.Fixes.Add("gd-a");
        var sup = await h.BootAsync();

        await sup.SetEnabledAsync(new SetEnabledParams(false), default);

        Assert.False(h.Gd.IsRunning);
        Assert.Equal(MainState.Off, sup.Status.State);
        Assert.Equal("gd-a", sup.Status.Method?.CandidateId); // still the committed method, just not running
        Assert.False(h.Store.LoadSettings().Enabled);
        Assert.Null(await sup.RunHealthCheckAsync(default));
        var ex = await Assert.ThrowsAsync<IpcException>(() => sup.PauseAsync(new PauseParams(15), default));
        Assert.Equal(IpcErrors.InvalidState, ex.Code);
        await sup.DisposeAsync();

        await using var h2 = new SupHarness();
        h2.Seed(h.Store.LoadState());
        h2.Seed(h.Store.LoadSettings());
        var again = await h2.BootAsync();
        Assert.Equal(MainState.Off, again.Status.State);
        Assert.Empty(h2.Gd.Starts);

        await again.SetEnabledAsync(new SetEnabledParams(true), default);

        Assert.Equal("gd-a", h2.Gd.Running?.Id);
        Assert.Equal(MainState.Working, again.Status.State);
        Assert.True(h2.Store.LoadSettings().Enabled);
    }

    [Fact]
    public async Task SetEnabled_Off_DropsPause_AndASearchSwitchesOn()
    {
        await using var h = new SupHarness();
        h.SeedCommitted("gd-a");
        h.Net.Fixes.UnionWith(["gd-a", "gd-b"]);
        var sup = await h.BootAsync();
        await sup.PauseAsync(new PauseParams(15), default);

        await sup.SetEnabledAsync(new SetEnabledParams(false), default);
        h.Clock.Advance(TimeSpan.FromMinutes(20)); // the pause timer no longer resumes anything

        Assert.Equal(MainState.Off, sup.Status.State);
        Assert.Null(sup.Status.PausedUntil);
        Assert.False(h.Gd.IsRunning);

        await sup.StartTestAsync(new StartTestParams(TestMode.Standard), default);
        await h.TestDone();

        Assert.True(sup.Settings.Enabled);
        Assert.Equal(MainState.Working, sup.Status.State);
        Assert.True(h.Gd.IsRunning);
    }

    [Fact]
    public void Settings_WrittenBeforeTheSwitchExisted_LoadAsOn()
    {
        using var dir = new FinalDPI.Core.Tests.Presets.PresetTempDir();
        var store = new SettingsStore(dir.Path);
        store.Save(AppSettings.Default with { Language = UiLanguage.En });
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(store.SettingsPath))!.AsObject();
        var key = json.Select(p => p.Key).Single(k => string.Equals(k, "enabled", StringComparison.OrdinalIgnoreCase));
        json.Remove(key);
        File.WriteAllText(store.SettingsPath, json.ToJsonString());

        var loaded = store.LoadSettings();

        Assert.Null(store.LastError);
        Assert.Equal(UiLanguage.En, loaded.Language);
        Assert.True(loaded.Enabled);
    }
}
