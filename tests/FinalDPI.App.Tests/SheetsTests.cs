using FinalDPI.App.Localization;
using FinalDPI.App.Services;
using FinalDPI.App.ViewModels;
using FinalDPI.Core.Dns;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Lists;
using FinalDPI.Core.State;

namespace FinalDPI.App.Tests;

public class SheetsTests
{
    public SheetsTests() => Loc.Instance.SetLanguage("tr");

    [Fact]
    public void Describe_MixedPaste_CountsAndSpecificReason()
    {
        var r = new AddEntriesResult(["a.com", "b.com", "c.com", "d.com"], [], [new RejectedLine("ornek..com", ParseError.NotADomainOrIp)], [], 12);
        var (message, warn) = SitesViewModel.Describe(r);
        Assert.True(warn);
        Assert.Equal("4 site eklendi · 1 satır düzeltilmeli" + Environment.NewLine + "Alan adında art arda iki nokta olamaz.", message);
    }

    [Fact]
    public void Describe_ParentWhitelisted()
    {
        var r = new AddEntriesResult([], [], [], [new WhitelistedLine("cdn.status.discord.com", "status.discord.com")], 12);
        Assert.Equal("Eklenmedi · üst alan adı Asla dokunma listesinde.", SitesViewModel.Describe(r).Message);
    }

    [Fact]
    public void Describe_SingleBadLine_ReasonOnly()
    {
        var r = new AddEntriesResult([], [], [new RejectedLine("localhost", ParseError.Localhost)], [], 12);
        Assert.Equal("Yerel adresler eklenemez.", SitesViewModel.Describe(r).Message);
    }

    [Fact]
    public async Task Paste_KeepsOnlyRejectedLines_AndMarksFieldInvalid()
    {
        var client = new FakeClient
        {
            NextAdd = () => new AddEntriesResult(["a.com"], [], [new RejectedLine("ornek..com", ParseError.NotADomainOrIp)], [], 11),
        };
        var vm = new SitesViewModel(client, _ => Task.CompletedTask);
        await vm.MineField.PasteAsync("a.com\nornek..com");
        Assert.Equal("ornek..com", vm.MineField.Text);
        Assert.True(vm.MineField.IsInvalid);
        Assert.Equal(ApplyPhase.Applying, vm.Phase);
    }

    [Fact]
    public async Task Applied_OnlyForMatchingRevision()
    {
        var client = new FakeClient { Revision = 20 };
        var vm = new SitesViewModel(client, _ => new TaskCompletionSource().Task);
        vm.Groups[2].IsOn = true; // SetGroup → revision 21
        await Task.Yield();
        Assert.Equal(ApplyPhase.Applying, vm.Phase);
        vm.OnListsApplied(new ListsAppliedEvent(20, ListsApplyState.Applied));
        Assert.Equal(ApplyPhase.Applying, vm.Phase);
        vm.OnListsApplied(new ListsAppliedEvent(21, ListsApplyState.Applied));
        Assert.Equal(ApplyPhase.Applied, vm.Phase);
        Assert.Equal("Uygulandı", vm.PhaseText);
    }

    [Fact]
    public async Task EngineOff_SaysSaved_Failure_SaysPreviousListInUse()
    {
        var client = new FakeClient { Revision = 1 };
        var vm = new SitesViewModel(client, _ => new TaskCompletionSource().Task);
        vm.Groups[0].IsOn = true;
        await Task.Yield();
        vm.OnListsApplied(new ListsAppliedEvent(2, ListsApplyState.Saved));
        Assert.Equal("Kaydedildi", vm.PhaseText);
        vm.Groups[0].IsOn = false;
        await Task.Yield();
        vm.OnListsApplied(new ListsAppliedEvent(3, ListsApplyState.Failed));
        Assert.Equal("Değişiklik uygulanamadı. Önceki liste kullanılıyor.", vm.PhaseText);
    }

    [Fact]
    public async Task Open_EmptyFieldNoStatus_SearchAboveTwelve()
    {
        var demo = new DemoClient(interactive: false) { Speed = 0 };
        demo.Start();
        demo.Apply(DemoScenario.Working, longLists: true);
        var vm = new SitesViewModel(demo, _ => Task.CompletedTask);
        vm.MineField.Text = "leftover";
        await vm.OpenAsync();
        Assert.Equal("", vm.MineField.Text);
        Assert.Equal(ApplyPhase.None, vm.Phase);
        Assert.True(vm.Mine.ShowSearch);
        Assert.False(vm.Whitelist.ShowSearch);
        vm.Mine.Search = "wiki";
        Assert.Equal(["wikipedia.org"], vm.Mine.Visible.Select(e => e.Host));
    }

    [Fact]
    public async Task AutoAdded_RowsHaveTargetNamedActions_AndTurkishDates()
    {
        var demo = new DemoClient(interactive: false) { Speed = 0, Now = () => new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero) };
        demo.Start();
        demo.Apply(DemoScenario.Working);
        var vm = new SitesViewModel(demo, _ => Task.CompletedTask);
        await vm.OpenAsync();
        var pixiv = vm.Auto.Visible.First(e => e.Host == "pixiv.net");
        Assert.Equal("pixiv.net sitesini listeden kaldır", pixiv.RemoveName);
        Assert.Equal("pixiv.net sitesini Asla dokunma listesine taşı", pixiv.MoveName);
        Assert.Equal("6 Aralık'ta eklendi", pixiv.DateText);

        await vm.MoveCommand.ExecuteAsync(pixiv);
        Assert.DoesNotContain(vm.Auto.Visible, e => e.Host == "pixiv.net");
        Assert.Contains(vm.Whitelist.Visible, e => e.Host == "pixiv.net");
    }

    [Fact]
    public void AutoAddOff_CaptionExplainsExistingStay()
    {
        var client = new FakeClient();
        var vm = new SitesViewModel(client, _ => Task.CompletedTask);
        vm.AutoAddEnabled = false;
        Assert.Equal("Yeni siteler otomatik eklenmez. Daha önce eklenen siteler listede kalır.", vm.AutoAddCaption);
        Assert.Contains("SetAutoAdd False", client.Calls);
    }

    [Fact]
    public async Task Details_CustomDns_StaysSelected_AndShowsServiceRejection()
    {
        var client = new FakeClient { DnsError = new IpcException(IpcErrors.BadRequest) };
        var vm = new DetailsViewModel(client, new FakeDesktop(), _ => null);
        vm.ApplyStatus(Statuses.Make(MainState.Working), CallerRole.Owner);
        vm.SelectedDns = vm.DnsOptions.First(o => o.Value == DnsChoice.Custom);
        Assert.True(vm.IsCustomDns);
        Assert.DoesNotContain(client.Calls, c => c.StartsWith("SetDns", StringComparison.Ordinal));
        vm.ApplyStatus(Statuses.Make(MainState.Working), CallerRole.Owner); // a status update while typing
        Assert.True(vm.IsCustomDns);
        vm.CustomDns = "1.1.1.";
        await vm.ApplyCustomDnsCommand.ExecuteAsync(null);
        Assert.Equal("Bu DNS adresi kullanılamıyor.", vm.CustomDnsError);
        Assert.True(vm.IsCustomDns);
    }

    [Fact]
    public void Details_TopRows_FromStatus()
    {
        var vm = new DetailsViewModel(new FakeClient(), new FakeDesktop(), id => id == "gd-standard" ? "goodbyedpi.exe -5 --set-ttl 5" : null);
        vm.ApplyStatus(Statuses.Make(MainState.Working), CallerRole.Owner);
        Assert.Equal("Türk Telekom", vm.Network);
        Assert.Equal("Otomatik", vm.SelectedMethod?.Label);
        Assert.Equal("Şu an: GoodbyeDPI · Standart", vm.MethodNow);
        Assert.Equal("Şu an: Cloudflare, şifreli", vm.DnsNow);
        Assert.Equal("goodbyedpi.exe -5 --set-ttl 5", vm.Parameters);
        Assert.Equal("Otomatik: Türk Telekom", vm.SelectedIsp?.Label);
    }

    [Fact]
    public void About_ParsesNoticeTables()
    {
        const string md = "# Third-party notices\n\nIntro [text](http://x).\n\n| Component | Licence |\n|---|---|\n| [GoodbyeDPI](https://g) | Apache-2.0 |\n";
        var blocks = AboutViewModel.Parse(md);
        Assert.Equal(AboutBlockKind.Heading, blocks[0].Kind);
        Assert.Equal("Intro text.", blocks[1].Text);
        Assert.Equal("GoodbyeDPI", blocks[2].Text);
        Assert.Equal(["Licence: Apache-2.0"], blocks[2].Lines);
    }

    [Fact]
    public void Details_Method_ListsCatalog_PickSendsId_AutomaticSendsNull()
    {
        var client = new FakeClient();
        var vm = new DetailsViewModel(client, new FakeDesktop(), _ => null, () => Statuses.Methods);
        vm.ApplyStatus(Statuses.Make(MainState.Working), CallerRole.Owner);
        Assert.Equal(["Otomatik", "GoodbyeDPI · Standart", "GoodbyeDPI · 1", "Zapret2 · multidisorder"], vm.MethodOptions.Select(o => o.Label));
        Assert.True(vm.CanPickMethod);
        Assert.DoesNotContain(client.Calls, c => c.StartsWith("SetMethod", StringComparison.Ordinal)); // a status update is not a pick

        vm.SelectedMethod = vm.MethodOptions.First(o => o.Value == "z2-multidisorder");
        Assert.Contains("SetMethod z2-multidisorder", client.Calls);

        // The service answers with the pinned method: it is selected and the "Şu an" caption goes away.
        var pinned = Statuses.Make(MainState.Working) with
        {
            Method = new ActiveMethod("z2-multidisorder", Core.Presets.EngineKind.Zapret2, "Zapret2 · multidisorder"),
            MethodManual = true,
        };
        vm.ApplyStatus(pinned, CallerRole.Owner);
        Assert.Equal("z2-multidisorder", vm.SelectedMethod?.Value);
        Assert.Equal("", vm.MethodNow);

        vm.SelectedMethod = vm.MethodOptions[0];
        Assert.Contains("SetMethod auto", client.Calls);
    }

    [Fact]
    public void Details_Method_NotPickableByViewerOrDuringSearch_AndRefusalRestoresRow()
    {
        var client = new FakeClient { RefuseWith = new IpcException(IpcErrors.Busy) };
        var vm = new DetailsViewModel(client, new FakeDesktop(), _ => null, () => Statuses.Methods);
        vm.ApplyStatus(Statuses.Make(MainState.Working), CallerRole.Viewer);
        Assert.False(vm.CanPickMethod);
        vm.ApplyStatus(Statuses.Make(MainState.Testing), CallerRole.Owner);
        Assert.False(vm.CanPickMethod);

        vm.ApplyStatus(Statuses.Make(MainState.Working), CallerRole.Owner);
        vm.SelectedMethod = vm.MethodOptions.First(o => o.Value == "gd-01");

        Assert.Equal("Otomatik", vm.SelectedMethod?.Label); // back on what is in effect
    }

    [Fact]
    public void Details_Method_NoMethodNeeded_CaptionSaysSo()
    {
        var vm = new DetailsViewModel(new FakeClient(), new FakeDesktop(), _ => null, () => Statuses.Methods);
        vm.ApplyStatus(Statuses.Make(MainState.NothingToFix) with { Method = null }, CallerRole.Owner);
        Assert.Equal("Otomatik", vm.SelectedMethod?.Label);
        Assert.Equal("Şu an: Gerek yok", vm.MethodNow);
    }
}
