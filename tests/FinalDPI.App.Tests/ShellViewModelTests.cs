using FinalDPI.App.Localization;
using FinalDPI.App.Services;
using FinalDPI.App.ViewModels;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.State;

namespace FinalDPI.App.Tests;

public class ShellViewModelTests
{
    public ShellViewModelTests() => Loc.Instance.SetLanguage("tr");

    [Fact]
    public async Task TryAnother_FooterAndTrayInQuickSuccession_OneRequest()
    {
        var now = DateTimeOffset.UtcNow;
        var client = new FakeClient();
        var vm = Statuses.Shell(client, () => now);
        client.Connect(Statuses.Make(MainState.Working));

        await vm.TryAnotherCommand.ExecuteAsync(null);
        now = now.AddMilliseconds(300);
        await vm.TryAnotherFromTrayCommand.ExecuteAsync(null);

        Assert.Single(client.Calls, c => c == "TryAnother");
        now = now.AddSeconds(5);
        await vm.TryAnotherCommand.ExecuteAsync(null);
        Assert.Equal(2, client.Calls.Count(c => c == "TryAnother"));
    }

    [Fact]
    public async Task TryAnother_DuringSearch_ShowsProgressInsteadOfAnotherSearch()
    {
        var client = new FakeClient();
        var vm = Statuses.Shell(client);
        client.Connect(Statuses.Make(MainState.Testing));
        await vm.OpenSitesCommand.ExecuteAsync(null);
        Assert.True(vm.FooterSearching);

        await vm.TryAnotherCommand.ExecuteAsync(null);

        Assert.DoesNotContain("TryAnother", client.Calls);
        Assert.Equal(Sheet.None, vm.ActiveSheet);
    }

    [Fact]
    public async Task TryAnother_Offline_AcknowledgedAtOnce()
    {
        var client = new FakeClient();
        var vm = Statuses.Shell(client);
        client.Connect(Statuses.Make(MainState.NeedsAttention) with { Attention = AttentionReason.Offline });
        await vm.TryAnotherCommand.ExecuteAsync(null);
        Assert.Equal("İnternet bağlantısı gelince yeniden deneyeceğiz.", vm.Screen.Lede);
    }

    [Fact]
    public void FooterDisabled_WhileServiceUnreachable()
    {
        var client = new FakeClient { ServiceState = ServiceRunState.Stopped };
        var vm = Statuses.Shell(client);
        client.Connect(Statuses.Make(MainState.Working));
        client.Disconnect();
        Assert.Equal(ScreenKind.ServiceStopped, vm.Screen.Kind);
        Assert.False(vm.FooterEnabled);
    }

    [Fact]
    public async Task VoiceFlow_No_Searches_Then_TrialAsksAgain_UsePreviousAnswersNo()
    {
        var client = new FakeClient();
        var vm = Statuses.Shell(client);
        var prompted = 0;
        vm.VoicePromptShown += (_, _) => prompted++;
        client.Connect(Statuses.Make(MainState.Working));

        vm.CheckVoiceCommand.Execute(null);
        Assert.Equal(ScreenKind.VoicePrompt, vm.Screen.Kind);
        Assert.Equal(1, prompted);

        await vm.VoiceNoCommand.ExecuteAsync(null);
        Assert.Contains("Voice No", client.Calls);
        client.Status(Statuses.Make(MainState.Testing));
        Assert.Equal("Ses için başka bir yöntem aranıyor…", vm.Screen.Headline);

        client.Status(Statuses.Make(MainState.Working) with { VoiceTrial = true });
        Assert.Equal(ScreenKind.VoicePrompt, vm.Screen.Kind);
        Assert.True(vm.Screen.VoiceTrial);
        Assert.Equal(2, prompted);

        client.Calls.Clear();
        await vm.VoiceUsePreviousCommand.ExecuteAsync(null);
        Assert.Equal(["Voice No"], client.Calls); // the service restores the previous method on No during a trial
    }

    [Fact]
    public void Tray_TooltipAndBadgeFollowState()
    {
        var client = new FakeClient();
        var vm = Statuses.Shell(client);
        client.Connect(Statuses.Make(MainState.Testing));
        Assert.Equal("FinalDPI — Uygun yöntem aranıyor", vm.TrayTooltip);
        Assert.Equal(TrayBadge.Warn, vm.TrayBadge);

        client.Status(Statuses.Make(MainState.Working) with
        {
            LastTest = new LastTestSummary(DateTimeOffset.Now, LastTestOutcome.PartialOnly, new TestChecklist(true, false, true)),
        });
        Assert.Equal("FinalDPI — Bağlantı kısmen hazır", vm.TrayTooltip);
    }

    [Fact]
    public void CloseSheet_FromAbout_ReturnsToDetails()
    {
        var client = new FakeClient();
        var vm = Statuses.Shell(client);
        client.Connect(Statuses.Make(MainState.Working));
        vm.OpenDetailsCommand.Execute(null);
        vm.Details.OpenAboutCommand.Execute(null);
        Assert.Equal(Sheet.About, vm.ActiveSheet);
        vm.CloseSheetCommand.Execute(null);
        Assert.Equal(Sheet.Details, vm.ActiveSheet);
        vm.CloseSheetCommand.Execute(null);
        Assert.Equal(Sheet.None, vm.ActiveSheet);
    }

    [Fact]
    public async Task RetryMarks_ClearsThisNetworkThenSearches()
    {
        var client = new FakeClient();
        var vm = Statuses.Shell(client);
        client.Connect(Statuses.Make(MainState.NeedsAttention) with { Attention = AttentionReason.AllMarked, HasMarkedMethods = true });
        await vm.PrimaryCommand.ExecuteAsync(null);
        Assert.Equal(["ResetMarks Network", "StartTest Standard"], client.Calls);
    }

    [Fact]
    public void Testing_RowsFollowGroups_AndAnnounceState()
    {
        var client = new FakeClient();
        var vm = Statuses.Shell(client);
        client.Connect(Statuses.Make(MainState.Testing, discord: false));
        client.Progress(new TestProgressEvent(TestStep.CheckingRoblox, new TestChecklist(null, null, null), 2, 10));
        Assert.Equal(["roblox", "others_fast"], vm.Testing.Rows.Select(r => r.Key));
        Assert.Equal("Roblox sitesi, kontrol ediliyor", vm.Testing.Rows[0].AutomationName);
        Assert.Equal("Diğer sitelerin hızı, bekliyor", vm.Testing.Rows[1].AutomationName);
        Assert.Equal("Roblox sitesine bağlanılıyor…", vm.Testing.StepText);

        var before = vm.Testing.Progress;
        client.Progress(new TestProgressEvent(TestStep.Preparing, new TestChecklist(null, null, null), 0, 10));
        Assert.True(vm.Testing.Progress >= before);

        client.Progress(new TestProgressEvent(TestStep.CheckingSpeed, new TestChecklist(null, true, null), 2, 10));
        Assert.Equal("Roblox sitesi, tamamlandı", vm.Testing.Rows[0].AutomationName);
    }

    [Fact]
    public async Task SystemDnsBroken_Primary_TurnsOnEncryptedDns()
    {
        var client = new FakeClient();
        var vm = Statuses.Shell(client);
        client.Connect(Statuses.Make(MainState.NeedsAttention) with { Attention = AttentionReason.SystemDnsBroken });
        Assert.Equal(ScreenKind.SystemDnsBroken, vm.Screen.Kind);

        await vm.PrimaryCommand.ExecuteAsync(null);

        Assert.Equal(["SetDns Cloudflare "], client.Calls);
    }

    [Fact]
    public async Task Demo_SystemDnsBroken_EncryptedDnsClearsAttention()
    {
        var demo = new DemoClient(interactive: false);
        demo.Start();
        demo.Apply(DemoScenario.SystemDnsBroken);
        Assert.Equal(AttentionReason.SystemDnsBroken, demo.LastStatus!.Attention);

        await demo.SetDnsAsync(Core.Dns.DnsChoice.Cloudflare);

        Assert.Null(demo.LastStatus!.Attention);
        Assert.Equal(MainState.FirstRun, demo.LastStatus!.State);
        Assert.Equal(Core.Dns.DnsChoice.Cloudflare, demo.LastStatus!.Dns.Effective);
    }

    [Fact]
    public void Power_FollowsService_TogglesFromWindowAndTray_AndRevertsWhenRefused()
    {
        var client = new FakeClient();
        var vm = Statuses.Shell(client);
        client.Connect(Statuses.Make(MainState.Working));
        Assert.True(vm.IsOn);
        Assert.DoesNotContain(client.Calls, c => c.StartsWith("SetEnabled", StringComparison.Ordinal));

        vm.IsOn = false; // the switch row
        Assert.Contains("SetEnabled False", client.Calls);

        client.Status(Statuses.Make(MainState.Off));
        Assert.False(vm.IsOn);
        Assert.Equal(ScreenKind.Off, vm.Screen.Kind);
        Assert.Equal("Kapalı", vm.TrayStatus);
        Assert.False(vm.CanPause);
        Assert.Single(client.Calls, c => c.StartsWith("SetEnabled", StringComparison.Ordinal)); // the status echo asked nothing

        vm.TogglePowerCommand.Execute(null); // the tray item
        Assert.Contains("SetEnabled True", client.Calls);
        client.Status(Statuses.Make(MainState.Working));
        Assert.True(vm.IsOn);

        client.RefuseWith = new IpcException(IpcErrors.Busy);
        vm.IsOn = false;
        Assert.True(vm.IsOn); // refused: back to what the service says
    }

    [Fact]
    public async Task Off_PrimaryKeyTurnsOn()
    {
        var client = new FakeClient();
        var vm = Statuses.Shell(client);
        client.Connect(Statuses.Make(MainState.Off));

        await vm.PrimaryCommand.ExecuteAsync(null);

        Assert.Contains("SetEnabled True", client.Calls);
    }
}
