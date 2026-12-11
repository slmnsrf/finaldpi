using FinalDPI.App.Localization;
using FinalDPI.App.Services;
using FinalDPI.App.ViewModels;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.State;

namespace FinalDPI.App.Tests;

public class ScreenBuilderTests
{
    public ScreenBuilderTests() => Loc.Instance.SetLanguage("tr");

    private static MainScreen Build(ServiceStatus s, ScreenInputs? extra = null) =>
        ScreenBuilder.Build((extra ?? new ScreenInputs(true, s, ServiceRunState.Running, true)) with { Connected = true, Status = s });

    [Fact]
    public void Partial_IsNotFailure_AndSummaryNamesWhatFails()
    {
        var s = Statuses.Make(MainState.Working) with
        {
            Voice = VoiceState.Confirmed,
            LastTest = new LastTestSummary(DateTimeOffset.Now, LastTestOutcome.PartialOnly, new TestChecklist(true, false, true)),
        };
        var screen = Build(s);
        Assert.Equal(ScreenKind.Partial, screen.Kind);
        Assert.Equal(Lamp.Warn, screen.Lamp);
        Assert.Equal("Bağlantı kısmen hazır", screen.Headline);
        Assert.Equal("Discord'a erişilebiliyor. Roblox sitesine erişilemiyor.", screen.Lede);
    }

    [Fact]
    public void DiscordGroupOff_NoVoiceRow_AndSummarySkipsDiscord()
    {
        var s = Statuses.Make(MainState.Working, discord: false) with
        {
            LastTest = new LastTestSummary(DateTimeOffset.Now, LastTestOutcome.PartialOnly, new TestChecklist(false, false, true)),
        };
        var screen = Build(s);
        Assert.False(screen.ShowVoiceRow);
        Assert.Equal("Roblox sitesine erişilemiyor.", screen.Lede);
    }

    [Fact]
    public void Working_VoiceUnchecked_ShowsRow_WithGeneratedLede()
    {
        var screen = Build(Statuses.Make(MainState.Working));
        Assert.Equal(ScreenKind.Working, screen.Kind);
        Assert.True(screen.ShowVoiceRow);
        Assert.False(screen.HasPrimary);
        Assert.Equal("Discord'a ve Roblox sitesine erişilebiliyor.", screen.Lede);
    }

    [Fact]
    public void Failed_WithoutMarks_OffersPlainRetry_WithMarks_OffersNetworkRetry()
    {
        var s = Statuses.Make(MainState.NeedsAttention) with
        {
            Attention = AttentionReason.NoneWorked,
            LastTest = new LastTestSummary(DateTimeOffset.Now, LastTestOutcome.Failed, new TestChecklist(false, false, true)),
        };
        var plain = Build(s);
        Assert.Equal(ScreenKind.Failed, plain.Kind);
        Assert.Equal(Lamp.Error, plain.Lamp);
        Assert.Equal(MainAction.Retry, plain.Primary);
        Assert.Equal("Tekrar dene", plain.PrimaryText);
        Assert.Equal("Discord'a ve Roblox sitesine erişilemiyor.", plain.Lede);

        var marked = Build(s with { HasMarkedMethods = true });
        Assert.Equal(MainAction.RetryMarks, marked.Primary);
        Assert.Equal("Bu ağdaki yöntemleri yeniden dene", marked.PrimaryText);
    }

    [Fact]
    public void Paused_HeadlineUsesDativeByPronunciation()
    {
        var local = DateTimeOffset.Now;
        var until = new DateTimeOffset(local.Year, local.Month, local.Day, 14, 30, 0, local.Offset);
        var screen = Build(Statuses.Make(MainState.Paused) with { PausedUntil = until });
        Assert.Equal("Saat 14.30'a kadar duraklatıldı", screen.Headline);
        Assert.Equal(MainAction.Resume, screen.Primary);
        Assert.Equal(Lamp.Idle, screen.Lamp);
    }

    [Fact]
    public void Offline_QueuedRetry_IsAcknowledged_AndKeyGoesAway()
    {
        var s = Statuses.Make(MainState.NeedsAttention) with { Attention = AttentionReason.Offline };
        var notQueued = Build(s);
        Assert.Equal(MainAction.Retry, notQueued.Primary);
        var queued = Build(s, new ScreenInputs(true, s, ServiceRunState.Running, true, RetryQueued: true));
        Assert.Equal("İnternet bağlantısı gelince yeniden deneyeceğiz.", queued.Lede);
        Assert.False(queued.HasPrimary);
    }

    [Fact]
    public void ServiceUnknown_Reconnects_ServiceStopped_OffersStart_FooterDisabledInBoth()
    {
        var unknown = ScreenBuilder.Build(new ScreenInputs(false, null, ServiceRunState.Unknown, true));
        Assert.Equal(ScreenKind.ServiceUnknown, unknown.Kind);
        Assert.Equal("Hizmete yeniden bağlanılıyor…", unknown.Lede);
        Assert.False(unknown.HasPrimary);
        Assert.False(unknown.FooterEnabled);

        var stopped = ScreenBuilder.Build(new ScreenInputs(false, null, ServiceRunState.Stopped, true));
        Assert.Equal(ScreenKind.ServiceStopped, stopped.Kind);
        Assert.Equal("Hizmet durmuş. Başlatmak için yönetici izni gerekiyor.", stopped.Lede);
        Assert.Equal(MainAction.StartService, stopped.Primary);
        Assert.True(stopped.PrimaryShield);
        Assert.False(stopped.FooterEnabled);
    }

    [Fact]
    public void BeforeGrace_NoErrorFlash()
    {
        var screen = ScreenBuilder.Build(new ScreenInputs(false, null, ServiceRunState.Unknown, GracePassed: false));
        Assert.Equal(ScreenKind.Blank, screen.Kind);
    }

    [Fact]
    public void OtherToolRunning_OffersTemporaryStop()
    {
        var screen = Build(Statuses.Make(MainState.NeedsAttention) with { Attention = AttentionReason.OtherToolRunning });
        Assert.Equal(MainAction.StopOtherTool, screen.Primary);
        Assert.Equal("Mevcut bağlantı aracını geçici olarak durdur", screen.PrimaryText);
    }

    [Fact]
    public void Exhausted_UsesAdoptedLede()
    {
        var screen = Build(Statuses.Make(MainState.NeedsAttention) with { Attention = AttentionReason.AllMarked });
        Assert.Equal("Bu ağda denenecek başka yöntem kalmadı", screen.Headline);
        Assert.Equal("Yeniden denersen bu ağdaki yöntemler baştan kontrol edilir.", screen.Lede);
    }

    [Fact]
    public void NothingToFix_LedeFollowsGroups()
    {
        Assert.Equal("Discord'a FinalDPI olmadan erişilebiliyor.", Build(Statuses.Make(MainState.NothingToFix, roblox: false)).Lede);
    }

    [Fact]
    public void SystemDnsBroken_OffersEncryptedDns()
    {
        var s = Statuses.Make(MainState.NeedsAttention) with { Attention = AttentionReason.SystemDnsBroken };

        var screen = Build(s);
        Assert.Equal(ScreenKind.SystemDnsBroken, screen.Kind);
        Assert.Equal("Bu bilgisayarın DNS ayarı çalışmıyor.", screen.Headline);
        Assert.Equal(MainAction.EnableEncryptedDns, screen.Primary);
        Assert.Equal("Şifreli DNS'i aç", screen.PrimaryText);
        Assert.Equal(TrayBadge.Warn, screen.Badge);

        try
        {
            Loc.Instance.SetLanguage("en");
            var en = Build(s);
            Assert.Equal("This computer's DNS setting isn't working.", en.Headline);
            Assert.Equal("Turn on encrypted DNS", en.PrimaryText);
        }
        finally
        {
            Loc.Instance.SetLanguage("tr");
        }
    }

    [Fact]
    public void Working_NamesTheMethod_AndOffersTheSwitch()
    {
        var screen = Build(Statuses.Make(MainState.Working));
        Assert.Equal("Yöntem: GoodbyeDPI · Standart", screen.Method);
        Assert.True(screen.HasMethod);
        Assert.True(screen.ShowPower);

        var none = Build(Statuses.Make(MainState.NothingToFix) with { Method = null });
        Assert.False(none.HasMethod);
        Assert.True(none.ShowPower);
    }

    [Fact]
    public void Off_SaysSo_OffersTurnOn_AndNeverTheVoiceQuestion()
    {
        var s = Statuses.Make(MainState.Off);
        var screen = Build(s, new ScreenInputs(true, s, ServiceRunState.Running, true, VoicePromptOpen: true));
        Assert.Equal(ScreenKind.Off, screen.Kind);
        Assert.Equal(Lamp.Idle, screen.Lamp);
        Assert.Equal("FinalDPI kapalı", screen.Headline);
        Assert.Equal(MainAction.TurnOn, screen.Primary);
        Assert.Equal("FinalDPI'yi çalıştır", screen.PrimaryText);
        Assert.False(screen.HasMethod); // the method is not running
        Assert.True(screen.ShowPower);
        Assert.False(screen.FooterEnabled); // "Başka yöntem dene" would mark a method that is not even running
        Assert.Equal(TrayBadge.Plain, screen.Badge);
    }

    [Fact]
    public void Switch_NotOfferedBeforeFirstSearch_DuringSearch_OrWithoutService()
    {
        Assert.False(Build(Statuses.Make(MainState.FirstRun) with { Method = null }).ShowPower);
        Assert.False(Build(Statuses.Make(MainState.Testing)).ShowPower);
        Assert.False(ScreenBuilder.Build(new ScreenInputs(false, null, ServiceRunState.Stopped, true)).ShowPower);
    }
}
