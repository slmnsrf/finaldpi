using FinalDPI.Core.Dns;
using FinalDPI.Core.Engines;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Presets;
using FinalDPI.Core.Probing;
using FinalDPI.Core.Testing;

namespace FinalDPI.Core.Tests.Testing;

public sealed class TestRunnerTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    // ---- Baseline / NothingToFix / observe-only (spec §10.3, A11, A20) ----

    [Fact]
    public async Task AlreadyWorking_NothingToFix_EngineOff()
    {
        var committed = _h.Commit("gd-a");
        _h.Net.AlreadyWorking = true;

        var o = await _h.Run(TestTrigger.Manual, committed);

        Assert.Equal(TestOutcomeKind.NothingToFix, o.Kind);
        Assert.Null(o.Committed.Method);
        Assert.True(o.CommittedChanged);
        Assert.False(_h.Gd.IsRunning);
        Assert.False(_h.Z2.IsRunning);
        Assert.Empty(_h.Net.Starts());
        Assert.True(o.RecommendObserveOnly);
        Assert.Equal(RestoreStatus.NotNeeded, o.Restore);
    }

    [Fact]
    public async Task AutoAddOff_NoObserveRecommendation()
    {
        var committed = _h.Commit(null);
        _h.Net.AlreadyWorking = true;

        var o = await _h.Run(TestTrigger.FirstRun, committed, autoAdd: false);

        Assert.Equal(TestOutcomeKind.NothingToFix, o.Kind);
        Assert.False(o.RecommendObserveOnly);
        Assert.False(o.CommittedChanged);
    }

    [Fact]
    public async Task NoWinner_DirectCommitted_RecommendsObserveOnly()
    {
        var committed = _h.Commit(null);

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal(TestOutcomeKind.Failed, o.Kind);
        Assert.Null(o.Committed.Method);
        Assert.True(o.RecommendObserveOnly);
    }

    // ---- Connectivity gate and failure classes (A12) ----

    [Fact]
    public async Task ConnectivityGateFails_DoesNotMarkOrSwitch()
    {
        var committed = _h.Commit("gd-a");
        _h.Net.Offline = true;

        var o = await _h.Run(TestTrigger.TryAnother, committed);

        Assert.Equal(TestOutcomeKind.Offline, o.Kind);
        Assert.Empty(_h.Marks.Get(IspId.TurkTelekom));
        Assert.Null(o.MarkedCandidateId);
        Assert.Equal(["gd-a"], _h.Net.Starts()); // only the restore
        Assert.Equal("gd-a", _h.Gd.Running?.Id);
        Assert.Equal(committed, o.Committed);
        Assert.False(o.CommittedChanged);
        Assert.Equal(RestoreStatus.Restored, o.Restore);
        Assert.False(o.RecommendObserveOnly);
    }

    [Fact]
    public async Task NetworkDropsDuringSearch_Offline_NoMarks()
    {
        var committed = _h.Commit("gd-a");
        _h.Net.OnProbe = (_, active) => { if (active == "gd-b") _h.Net.Offline = true; };

        var o = await _h.Run(TestTrigger.TryAnother, committed);

        Assert.Equal(TestOutcomeKind.Offline, o.Kind);
        Assert.Empty(_h.Marks.Get(IspId.TurkTelekom));
        Assert.Equal("gd-a", _h.Gd.Running?.Id);
        Assert.DoesNotContain("z2-a", _h.Net.Starts());
    }

    [Fact]
    public async Task DiscordOutage_KeepsCommitted()
    {
        var committed = _h.Commit("gd-a");
        _h.Net.DiscordDown = true;
        _h.Net.Fixes.Add("gd-b"); // fixes Roblox, but Discord is down for everyone

        var o = await _h.Run(TestTrigger.TryAnother, committed);

        Assert.Equal(TestOutcomeKind.TargetOutage, o.Kind);
        Assert.Contains("discord.com", o.OutageTargets);
        Assert.Contains(TargetGroup.Discord, o.StillFailing);
        Assert.Empty(_h.Marks.Get(IspId.TurkTelekom));
        Assert.Null(o.MarkedCandidateId);
        Assert.Equal(committed, o.Committed);
        Assert.Equal("gd-a", _h.Gd.Running?.Id);
        Assert.Equal(RestoreStatus.Restored, o.Restore);
    }

    [Fact]
    public async Task DpiBlockNobodyFixes_IsFailed_NotOutage()
    {
        var committed = _h.Commit("gd-a");

        var o = await _h.Run(TestTrigger.TryAnother, committed);

        Assert.Equal(TestOutcomeKind.Failed, o.Kind);
        Assert.Empty(o.OutageTargets);
        Assert.Equal("gd-a", o.MarkedCandidateId); // a real failure: the user's report stands
        Assert.Equal("gd-a", _h.Gd.Running?.Id);
    }

    [Fact]
    public async Task RobloxGroupDisabled_NotProbedOrScored()
    {
        _h.EnabledGroups.Remove(TargetGroup.Roblox);
        var committed = _h.Commit(null);
        _h.Net.FixesDiscordOnly.Add("gd-a");
        var probed = new List<string>();
        _h.Net.OnProbe = (t, _) => { lock (probed) probed.Add(t); };

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal(TestOutcomeKind.Winner, o.Kind);
        Assert.Equal("gd-a", o.Winner?.Id);
        Assert.DoesNotContain("www.roblox.com", probed);
        Assert.All(_h.Progress.Items, p => Assert.False(p.Checklist.ContainsKey(ChecklistKeys.Roblox)));
    }

    // ---- Try another (A1) ----

    [Fact]
    public async Task TryAnother_MarksCurrentAndPicksNext()
    {
        var committed = _h.Commit("gd-a");
        _h.Net.Fixes.UnionWith(["gd-a", "gd-b"]);

        var o = await _h.Run(TestTrigger.TryAnother, committed);

        Assert.Equal(TestOutcomeKind.Winner, o.Kind);
        Assert.Equal("gd-b", o.Winner?.Id);
        Assert.Equal("gd-a", o.MarkedCandidateId);
        Assert.Contains("gd-a", _h.Marks.Get(IspId.TurkTelekom));
        Assert.DoesNotContain("gd-a", _h.Net.Starts());
        Assert.Equal("gd-b", o.Committed.Method?.Id);
        Assert.True(o.CommittedChanged);
        Assert.Equal("gd-b", _h.Gd.Running?.Id);
        Assert.False(o.RecommendObserveOnly);
    }

    [Fact]
    public async Task TryAnother_NoActive_DoesNotMark()
    {
        var committed = _h.Commit(null);
        _h.Net.AlreadyWorking = true; // would be NothingToFix for any other trigger

        var o = await _h.Run(TestTrigger.TryAnother, committed);

        Assert.Equal(TestOutcomeKind.Winner, o.Kind);
        Assert.Equal("gd-a", o.Winner?.Id);
        Assert.Null(o.MarkedCandidateId);
        Assert.Empty(_h.Marks.Get(IspId.TurkTelekom));
    }

    [Fact]
    public async Task TryAnother_SkipsPreviouslyMarked()
    {
        _h.Marks.Mark(IspId.TurkTelekom, "gd-b");
        var committed = _h.Commit("gd-a");
        _h.Net.Fixes.UnionWith(["gd-b", "z2-a"]);

        var o = await _h.Run(TestTrigger.TryAnother, committed);

        Assert.Equal("z2-a", o.Winner?.Id);
        Assert.DoesNotContain("gd-b", _h.Net.Starts());
        Assert.Equal(new HashSet<string> { "gd-a", "gd-b" }, _h.Marks.Get(IspId.TurkTelekom));
    }

    [Fact]
    public async Task AllMarked_ReturnsAllMarked()
    {
        foreach (var id in new[] { "gd-b", "z2-a", "z2-b" })
            _h.Marks.Mark(IspId.TurkTelekom, id);
        var committed = _h.Commit("gd-a");

        var o = await _h.Run(TestTrigger.TryAnother, committed);

        Assert.Equal(TestOutcomeKind.AllMarked, o.Kind);
        Assert.Contains("gd-a", _h.Marks.Get(IspId.TurkTelekom));
        Assert.Equal(["gd-a"], _h.Net.Starts()); // only the restore: never left without the old bypass
        Assert.Equal(RestoreStatus.Restored, o.Restore);
        Assert.Equal(committed, o.Committed);
    }

    [Fact]
    public async Task AllMarked_OnOtherNetwork_DoesNotApply()
    {
        foreach (var id in new[] { "gd-a", "gd-b", "z2-a", "z2-b" })
            _h.Marks.Mark(IspId.Superonline, id);
        var committed = _h.Commit(null);
        _h.Net.Fixes.Add("gd-a");

        var o = await _h.Run(TestTrigger.Manual, committed, isp: IspId.TurkTelekom);

        Assert.Equal("gd-a", o.Winner?.Id);
    }

    [Fact]
    public async Task TryAnother_WhileRunning_ReturnsBusyAndMarksOnce()
    {
        var committed = _h.Commit("gd-a");
        _h.Net.Fixes.Add("gd-b");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Net.Hold = async ct => { entered.TrySetResult(); await release.Task.WaitAsync(ct); };
        var runner = _h.Runner();

        var first = _h.Run(TestTrigger.TryAnother, committed, runner: runner);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(runner.IsRunning);
        var startsBefore = _h.Net.Starts().Length;

        var second = await _h.Run(TestTrigger.TryAnother, committed, runner: runner);

        Assert.Equal(TestOutcomeKind.Busy, second.Kind);
        Assert.Null(second.MarkedCandidateId);
        Assert.Equal(committed, second.Committed);
        Assert.Equal(startsBefore, _h.Net.Starts().Length);
        Assert.Empty(_h.Marks.Get(IspId.TurkTelekom)); // the mark is applied when the search concludes

        _h.Net.Hold = null;
        release.SetResult();
        var o = await first.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("gd-b", o.Winner?.Id);
        Assert.Equal(["gd-a"], _h.Marks.Get(IspId.TurkTelekom));
        Assert.False(runner.IsRunning);
    }

    // ---- Candidate checks (spec §10.5, A5, A9) ----

    [Fact]
    public async Task SlowCandidate_Rejected()
    {
        var committed = _h.Commit(null);
        _h.Net.Fixes.UnionWith(["gd-a", "gd-b"]);
        _h.Net.Latency["gd-a"] = 60; // 3x baseline (20 ms + max 15 ms allowance)

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal("gd-b", o.Winner?.Id);
        var slow = o.Evaluations.Single(e => e.Candidate.Id == "gd-a");
        Assert.Equal(CandidateFailure.TooSlow, slow.Failure);
        Assert.Equal(LatencyVerdict.Fail, slow.Latency?.Overall);
        Assert.Equal(LatencyVerdict.Pass, o.Latency?.Overall);
    }

    [Fact]
    public async Task Latency_InterleavesBaselineAndCandidate()
    {
        var committed = _h.Commit(null);
        _h.Net.Fixes.Add("gd-a");

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal("gd-a", o.Winner?.Id);
        // first start for the suite, then 5 x (stop for baseline run, start for candidate run)
        var log = _h.Net.Log.Where(l => l.EndsWith("gd-a", StringComparison.Ordinal)).ToArray();
        var expected = new[] { "start:gd-a" }.Concat(Enumerable.Repeat(new[] { "stop:gd-a", "start:gd-a" }, 5).SelectMany(x => x)).ToArray();
        Assert.Equal(expected, log);
        Assert.True(_h.Gd.IsRunning);
        Assert.All(o.Latency!.Sites, s => Assert.Equal(TimeSpan.FromMilliseconds(20), s.BaselineMedian));
    }

    [Fact]
    public async Task LatencyUnverified_DoesNotFail_ButIsReported()
    {
        var committed = _h.Commit(null);
        _h.Net.Fixes.Add("gd-a");
        _h.Net.PopularFailDirect.Add("x.com");

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal(TestOutcomeKind.Winner, o.Kind);
        Assert.Equal(["x.com"], o.UnverifiedLatencySites);
        Assert.Equal(LatencyVerdict.Unverified, o.Latency?.Overall);
    }

    [Fact]
    public async Task EngineNeverAcks_CandidateFails()
    {
        var committed = _h.Commit(null);
        _h.Net.Fixes.UnionWith(["gd-a", "gd-b"]);
        _h.Gd.Behaviour["gd-a"] = StartBehaviour.NoAck;

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal("gd-b", o.Winner?.Id);
        Assert.Equal(CandidateFailure.NoAck, o.Evaluations.Single(e => e.Candidate.Id == "gd-a").Failure);
        Assert.Contains("stop:gd-a", _h.Net.Log);
        Assert.True(_h.Clock.Elapsed >= EngineReadiness.ForkAckTimeout);
    }

    [Fact]
    public async Task Zapret2ExitsAtOnce_CandidateFails()
    {
        var committed = _h.Commit(null);
        _h.Net.Fixes.UnionWith(["z2-a", "z2-b"]);
        _h.Z2.Behaviour["z2-a"] = StartBehaviour.ExitAtOnce;

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal("z2-b", o.Winner?.Id);
        Assert.Equal(CandidateFailure.Exited, o.Evaluations.Single(e => e.Candidate.Id == "z2-a").Failure);
    }

    [Fact]
    public async Task EngineStartThrows_CandidateFails_SearchContinues()
    {
        var committed = _h.Commit(null);
        _h.Net.Fixes.UnionWith(["gd-a", "gd-b"]);
        _h.Gd.Behaviour["gd-a"] = StartBehaviour.Throw;

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal("gd-b", o.Winner?.Id);
        Assert.Equal(CandidateFailure.StartFailed, o.Evaluations[0].Failure);
    }

    [Fact]
    public async Task GoodbyeFails_FallsBackToZapret2()
    {
        var committed = _h.Commit(null);
        _h.Net.Fixes.Add("z2-a");

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal("z2-a", o.Winner?.Id);
        Assert.Equal(EngineKind.Zapret2, o.Committed.Method?.Engine);
        Assert.Equal(["gd-a", "gd-b"], _h.Net.Starts().Take(2));
        Assert.True(_h.Z2.IsRunning);
        Assert.False(_h.Gd.IsRunning);
    }

    [Fact]
    public async Task PartialOnly_OffersBestPartial_RestoresCommitted()
    {
        var committed = _h.Commit("z2-b");
        _h.Net.FixesDiscordOnly.Add("gd-b");

        var o = await _h.Run(TestTrigger.Manual, committed);

        Assert.Equal(TestOutcomeKind.PartialOnly, o.Kind);
        Assert.Equal("gd-b", o.BestPartial?.Id);
        Assert.Equal([TargetGroup.Roblox], o.StillFailing);
        Assert.Equal(committed, o.Committed);
        Assert.Equal("z2-b", _h.Z2.Running?.Id);
        Assert.False(_h.Gd.IsRunning);
    }

    [Fact]
    public async Task QuickWithoutIspPresets_ContinuesStandard()
    {
        var committed = _h.Commit(null);
        _h.Net.Fixes.Add("z2-a");

        var o = await _h.Run(TestTrigger.Health, committed, TestMode.Quick, IspId.Unknown);

        Assert.Equal("z2-a", o.Winner?.Id);
        Assert.Equal(["gd-a", "gd-b", "z2-a"], _h.Net.Starts().Distinct());
    }

    [Fact]
    public async Task QuickWithIspPresets_TriesOnlyTagged()
    {
        var committed = _h.Commit(null);
        _h.Net.Fixes.Add("gd-b");

        var o = await _h.Run(TestTrigger.Health, committed, TestMode.Quick, IspId.TurkTelekom);

        Assert.Equal(TestOutcomeKind.Failed, o.Kind);
        Assert.Equal(["gd-a"], _h.Net.Starts().Distinct());
    }

    [Fact]
    public async Task FullMode_ReactivatesWinner()
    {
        var committed = _h.Commit(null);
        _h.Net.Fixes.UnionWith(["gd-a", "gd-b", "z2-a", "z2-b"]);
        _h.Net.Latency["gd-a"] = 30;
        _h.Net.Latency["gd-b"] = 21;
        _h.Net.Latency["z2-a"] = 25;
        _h.Net.Latency["z2-b"] = 28;

        var o = await _h.Run(TestTrigger.Manual, committed, TestMode.Full);

        Assert.Equal(TestOutcomeKind.Winner, o.Kind);
        Assert.Equal("gd-b", o.Winner?.Id);
        Assert.Equal(4, o.Evaluations.Count);
        Assert.All(o.Evaluations, e => Assert.True(e.Passes));
        Assert.Equal("start:gd-b", _h.Net.Starts().Select(s => "start:" + s).Last());
        Assert.Equal("gd-b", _h.Gd.Running?.Id);
        Assert.False(_h.Z2.IsRunning);
        Assert.Contains(_h.Progress.Items, p => p.Step == TestStep.VerifyingWinner);
    }

    [Fact]
    public async Task FullMode_WinnerFailsReverify_NextBestWins()
    {
        var committed = _h.Commit(null);
        _h.Net.Fixes.UnionWith(["gd-a", "gd-b"]);
        _h.Net.Latency["gd-a"] = 30;
        _h.Net.Latency["gd-b"] = 21;
        // Once the last candidate has been tested, gd-b stops working (so its re-verification fails).
        _h.Net.OnProbe = (_, active) => { if (active == "z2-b") _h.Net.BrokenId = "gd-b"; };

        var o = await _h.Run(TestTrigger.Manual, committed, TestMode.Full);

        Assert.Equal("gd-a", o.Winner?.Id);
        Assert.Equal("gd-a", _h.Gd.Running?.Id);
    }

    // ---- Voice (A3) ----

    [Fact]
    public async Task VoiceNo_OnlyVoiceCandidates_ThenRestoresIfNonePass()
    {
        var committed = _h.Commit("z2-a");

        var o = await _h.Run(TestTrigger.VoiceNo, committed);

        Assert.Equal(TestOutcomeKind.Failed, o.Kind);
        Assert.Equal(["z2-va", "z2-vb", "z2-a"], _h.Net.Starts()); // voice candidates, then the restore
        Assert.Equal(committed, o.Committed);
        Assert.False(o.CommittedChanged);
        Assert.Equal(RestoreStatus.Restored, o.Restore);
        Assert.Equal("z2-a", _h.Z2.Running?.Id);
        Assert.Contains("previous", o.PlainReason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_h.Marks.Get(IspId.TurkTelekom));
    }

    [Fact]
    public async Task VoiceNo_VoiceCandidatePasses_Winner()
    {
        var committed = _h.Commit("z2-a");
        _h.Net.AlreadyWorking = true; // would be NothingToFix for a normal trigger
        _h.Net.Fixes.Add("z2-vb");

        var o = await _h.Run(TestTrigger.VoiceNo, committed);

        Assert.Equal(TestOutcomeKind.Winner, o.Kind);
        Assert.True(o.Winner!.HasVoiceProfile);
        Assert.Equal("z2-va", o.Winner.Id);
    }

    // ---- Safe switch: cancel, interruption, errors (spec §10.8, A13) ----

    [Fact]
    public async Task Cancel_RestoresCommitted()
    {
        var committed = _h.Commit("z2-b");
        using var cts = new CancellationTokenSource();
        _h.Net.OnProbe = (_, active) => { if (active == "gd-b") cts.Cancel(); };

        var o = await _h.Run(TestTrigger.Manual, committed, ct: cts.Token);

        Assert.Equal(TestOutcomeKind.Cancelled, o.Kind);
        Assert.Equal(committed, o.Committed);
        Assert.Equal(RestoreStatus.Restored, o.Restore);
        Assert.Equal("z2-b", _h.Z2.Running?.Id);
        Assert.False(_h.Gd.IsRunning);
        Assert.Equal(["gd-a", "gd-b", "z2-b"], _h.Net.Starts().Distinct()); // nothing after gd-b except the restore
        Assert.Equal(TestStep.RestoringPrevious, _h.Progress.Items[^2].Step);
    }

    [Fact]
    public async Task Cancel_TryAnother_DoesNotMark()
    {
        var committed = _h.Commit("gd-a");
        using var cts = new CancellationTokenSource();
        _h.Net.OnProbe = (_, active) => { if (active == "gd-b") cts.Cancel(); };

        var o = await _h.Run(TestTrigger.TryAnother, committed, ct: cts.Token);

        Assert.Equal(TestOutcomeKind.Cancelled, o.Kind);
        Assert.Empty(_h.Marks.Get(IspId.TurkTelekom));
        Assert.Equal("gd-a", _h.Gd.Running?.Id);
    }

    [Fact]
    public async Task InterruptBetweenStopAndStart_RestoresCommitted()
    {
        var committed = _h.Commit("z2-a");
        using var cts = new CancellationTokenSource();
        // The first guard query happens after the old engine stopped and before the first candidate starts.
        _h.Sc.OnQuery = n => { if (n == 1) cts.Cancel(); };

        var o = await _h.Run(TestTrigger.Manual, committed, ct: cts.Token);

        Assert.Equal(TestOutcomeKind.Cancelled, o.Kind);
        Assert.Equal(["stop:z2-a", "start:z2-a"], _h.Net.Log);
        Assert.Equal("z2-a", _h.Z2.Running?.Id);
        Assert.False(_h.Gd.IsRunning);
        Assert.Equal(RestoreStatus.Restored, o.Restore);
    }

    [Fact]
    public async Task UnexpectedError_RestoresCommittedAndDns()
    {
        var committed = _h.Commit("gd-a");
        _h.Net.PoisonedOnUserDns = true;
        _h.Dns.ThrowOnApply = true;

        var o = await _h.Run(TestTrigger.Manual, committed);

        Assert.Equal(TestOutcomeKind.Error, o.Kind);
        Assert.Contains("adapter vanished", o.PlainReason);
        Assert.Equal(["apply:Keep", "restore:Keep"], _h.Dns.Calls);
        Assert.Equal(DnsChoice.Keep, _h.Net.Dns);
        Assert.Equal("gd-a", _h.Gd.Running?.Id);
        Assert.Equal(committed, o.Committed);
    }

    [Fact]
    public async Task GuardStuck_DriverBusy()
    {
        var committed = _h.Commit("gd-a");
        _h.Sc.State = ServiceState.StopPending;

        var o = await _h.Run(TestTrigger.Manual, committed);

        Assert.Equal(TestOutcomeKind.DriverBusy, o.Kind);
        Assert.Equal(GuardResult.StuckStopPending, o.Guard);
        Assert.Equal(RestoreStatus.GuardBlocked, o.Restore);
        Assert.Empty(_h.Net.Starts());
        Assert.Equal(committed, o.Committed);
    }

    // ---- DNS inside selection (A14) ----

    [Fact]
    public async Task PoisonedDns_AppliesDnsThenRebaselines()
    {
        var committed = _h.Commit(null);
        _h.Net.PoisonedOnUserDns = true;
        _h.Net.AlreadyWorking = true; // once DNS is clean, nothing else is blocked

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal(["apply:Keep"], _h.Dns.Calls);
        Assert.Equal(TestOutcomeKind.NothingToFix, o.Kind);
        Assert.True(o.DnsChanged);
        Assert.Equal(DnsChoice.Cloudflare, o.Committed.Dns);
        Assert.True(o.CommittedChanged);
        Assert.Empty(_h.Net.Starts());
        Assert.True(Scorer.TargetsPass(o.Baseline!));
        Assert.Contains(_h.Progress.Items, p => p.Step == TestStep.SwitchingDns);
    }

    [Fact]
    public async Task PoisonedDns_WinnerKeepsNewDns()
    {
        var committed = _h.Commit("gd-a");
        _h.Net.PoisonedOnUserDns = true;
        _h.Net.Fixes.Add("gd-b");

        var o = await _h.Run(TestTrigger.Manual, committed);

        Assert.Equal("gd-b", o.Winner?.Id);
        Assert.Equal(new CommittedConfig(_h.C("gd-b"), DnsChoice.Cloudflare), o.Committed);
        Assert.True(o.DnsChanged);
    }

    [Fact]
    public async Task PoisonedDns_NoWinner_RestoresDns()
    {
        var committed = _h.Commit("gd-a");
        _h.Net.PoisonedOnUserDns = true;

        var o = await _h.Run(TestTrigger.Manual, committed);

        Assert.Equal(TestOutcomeKind.Failed, o.Kind);
        Assert.Equal(["apply:Keep", "restore:Keep"], _h.Dns.Calls);
        Assert.Equal(DnsChoice.Keep, _h.Net.Dns);
        Assert.False(o.DnsChanged);
        Assert.Equal(committed, o.Committed);
    }

    [Fact]
    public async Task PoisonedDns_ExplicitSetting_DoesNotTouchDns()
    {
        var committed = _h.Commit(null);
        _h.Net.PoisonedOnUserDns = true;

        var o = await _h.Run(TestTrigger.FirstRun, committed, setting: DnsChoice.Keep);

        Assert.Empty(_h.Dns.Calls);
        Assert.False(o.DnsChanged);
    }

    [Fact]
    public async Task DnsTimeout_IsNotRedirection()
    {
        var committed = _h.Commit(null);
        _h.Net.DnsTimeout = true;
        _h.Net.AlreadyWorking = true;

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Empty(_h.Dns.Calls);
        Assert.Equal(TestOutcomeKind.NothingToFix, o.Kind);
        Assert.False(o.DnsChanged);
    }

    // ---- Progress (A2) ----

    [Fact]
    public async Task Progress_StableKeysStepsAndIndex()
    {
        var committed = _h.Commit(null);
        _h.Net.Fixes.Add("gd-b");

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal("gd-b", o.Winner?.Id);
        var items = _h.Progress.Items;
        Assert.Equal(TestStep.Preparing, items[0].Step);
        Assert.Equal(TestStep.Done, items[^1].Step);
        Assert.All(items, p => Assert.Equal(
            new[] { ChecklistKeys.Discord, ChecklistKeys.OthersFast, ChecklistKeys.Roblox },
            p.Checklist.Keys.Order(StringComparer.Ordinal).ToArray()));
        Assert.Contains(items, p => p.Step == TestStep.ConnectingToDiscord && p.CandidateId == "gd-a" && p.Index == 1 && p.Total == 4);
        Assert.Contains(items, p => p.CandidateId == "gd-a" && p.Checklist[ChecklistKeys.Discord] == false);
        Assert.Contains(items, p => p.Step == TestStep.MeasuringSpeed && p.CandidateId == "gd-b" && p.Index == 2);
        var last = items[^1];
        Assert.True(last.Checklist[ChecklistKeys.Discord]);
        Assert.True(last.Checklist[ChecklistKeys.Roblox]);
        Assert.True(last.Checklist[ChecklistKeys.OthersFast]);
    }

    [Fact]
    public async Task QuicBlockers_AreNeverTried()
    {
        _h.Candidates.Insert(0, new Candidate("gd-q", EngineKind.GoodbyeDpi, ["-9"], [IspId.TurkTelekom], true, false, 0, true));
        var committed = _h.Commit(null);
        _h.Net.Fixes.UnionWith(["gd-q", "gd-a"]);

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal("gd-a", o.Winner?.Id);
        Assert.DoesNotContain("gd-q", _h.Net.Starts());
    }

    // ---- Broken system DNS (adapters on a dead 127.0.0.1) ----

    [Fact]
    public async Task Automatic_SystemDnsBroken_AppliesEncryptedDnsThenFindsWinner()
    {
        var committed = _h.Commit(null);
        _h.Net.SystemDnsDead = () => _h.Net.Dns == DnsChoice.Keep;
        _h.Net.Fixes.Add("gd-b");
        bool engineBeforeDns = false;
        _h.Net.OnProbe = (_, active) => engineBeforeDns |= active is not null && _h.Net.Dns == DnsChoice.Keep;

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal(TestOutcomeKind.Winner, o.Kind);
        Assert.Equal(new CommittedConfig(_h.C("gd-b"), DnsChoice.Cloudflare), o.Committed);
        Assert.True(o.DnsChanged);
        Assert.Equal(["apply:Keep"], _h.Dns.Calls);
        Assert.False(engineBeforeDns);
        Assert.True(ConnectivityGate.IsOnline(o.Baseline!)); // the baseline under encrypted DNS
        Assert.Contains(_h.Progress.Items, p => p.Step == TestStep.SwitchingDns);
    }

    [Fact]
    public async Task Automatic_SystemDnsBroken_NothingToFix_KeepsEncryptedDns()
    {
        var committed = _h.Commit(null);
        _h.Net.SystemDnsDead = () => _h.Net.Dns == DnsChoice.Keep;
        _h.Net.AlreadyWorking = true;

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal(TestOutcomeKind.NothingToFix, o.Kind);
        Assert.Equal(DnsChoice.Cloudflare, o.Committed.Dns);
        Assert.True(o.CommittedChanged);
        Assert.Empty(_h.Net.Starts());
    }

    [Fact]
    public async Task Keep_SystemDnsBroken_NeedsAttention()
    {
        var committed = _h.Commit("gd-a");
        _h.Net.SystemDnsDead = () => _h.Net.Dns == DnsChoice.Keep;

        var o = await _h.Run(TestTrigger.Manual, committed, setting: DnsChoice.Keep);

        Assert.Equal(TestOutcomeKind.SystemDnsBroken, o.Kind);
        Assert.Empty(_h.Dns.Calls); // DNS is never touched with Keep
        Assert.Equal(DnsChoice.Keep, _h.Net.Dns);
        Assert.Equal(committed, o.Committed);
        Assert.Equal(["gd-a"], _h.Net.Starts()); // only the restore
        Assert.Equal(RestoreStatus.Restored, o.Restore);
        Assert.Empty(_h.Marks.Get(IspId.TurkTelekom));
    }

    [Fact]
    public async Task Automatic_SystemDnsBroken_ResolverFails_SystemDnsBroken()
    {
        var committed = _h.Commit(null);
        _h.Net.SystemDnsDead = () => _h.Net.Dns == DnsChoice.Keep;
        _h.Dns.ApplyResult = DnsChoice.Keep; // the encrypted resolver did not come up: adapters untouched

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal(TestOutcomeKind.SystemDnsBroken, o.Kind);
        Assert.Equal(["apply:Keep"], _h.Dns.Calls);
        Assert.False(o.DnsChanged);
        Assert.Empty(_h.Net.Starts());
    }

    [Fact]
    public async Task Automatic_SystemDnsBroken_EncryptedDnsDoesNotHelp_RestoresDns_Offline()
    {
        var committed = _h.Commit(null);
        _h.Net.SystemDnsDead = () => true;

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal(TestOutcomeKind.Offline, o.Kind);
        Assert.Equal(["apply:Keep", "restore:Keep"], _h.Dns.Calls);
        Assert.Equal(DnsChoice.Keep, _h.Net.Dns);
        Assert.False(o.DnsChanged);
    }

    [Fact]
    public async Task DnsFailures_IpUnreachable_StaysOffline_DnsUntouched()
    {
        var committed = _h.Commit(null);
        _h.Net.SystemDnsDead = () => true;
        _h.Net.IpBlocked = true;

        var o = await _h.Run(TestTrigger.FirstRun, committed);

        Assert.Equal(TestOutcomeKind.Offline, o.Kind);
        Assert.Empty(_h.Dns.Calls);
    }
}
