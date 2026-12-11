using System.Globalization;
using FinalDPI.App.Localization;
using FinalDPI.App.Services;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Lists;
using FinalDPI.Core.State;
using FinalDPI.Core.Text;

namespace FinalDPI.App.ViewModels;

/// <summary>Which main-screen layout is shown.</summary>
public enum ScreenKind
{
    /// <summary>Before the first connection attempt settles (no flash of an error).</summary>
    Blank,
    FirstRun,
    Testing,
    Working,
    Partial,
    NothingToFix,
    Paused,

    /// <summary>Switched off by the owner.</summary>
    Off,
    Exhausted,
    Failed,
    Offline,
    ServiceUnknown,
    ServiceStopped,
    OtherToolRunning,
    RestartRequired,
    ResolverFailed,
    EngineFailed,

    /// <summary>The computer's own DNS setting does not work; offers encrypted DNS.</summary>
    SystemDnsBroken,
    VoicePrompt,
}

/// <summary>Status glyph above the headline (tokens §7). Always paired with the headline word.</summary>
public enum Lamp
{
    None,
    Mark,
    Ok,
    Warn,
    Error,
    Idle,
}

/// <summary>What the one yellow key does.</summary>
public enum MainAction
{
    None,
    Start,
    Resume,
    RetryMarks,
    Retry,
    StartService,
    StopOtherTool,

    /// <summary>"Şifreli DNS'i aç": <c>SetDns(Cloudflare)</c>.</summary>
    EnableEncryptedDns,

    /// <summary>"FinalDPI'yi çalıştır" on the Off screen: <c>SetEnabled(true)</c>.</summary>
    TurnOn,
}

/// <summary>Tray badge (tokens §10): plain mark, circle, triangle, square.</summary>
public enum TrayBadge
{
    Plain,
    Ok,
    Warn,
    Error,
}

/// <summary>An immutable description of the main screen. Copy is generated here from status, never sent by the service (A2).</summary>
public sealed record MainScreen(
    ScreenKind Kind,
    Lamp Lamp,
    string Headline,
    string Lede,
    MainAction Primary = MainAction.None,
    string PrimaryText = "",
    bool PrimaryShield = false,
    bool ShowNav = true,
    bool ShowVoiceRow = false,
    bool VoiceTrial = false,
    TrayBadge Badge = TrayBadge.Plain,
    string Method = "",
    bool ShowPower = false)
{
    public bool HasPrimary => Primary != MainAction.None;

    /// <summary>"Yöntem: GoodbyeDPI · Standart" under the lede while a method runs.</summary>
    public bool HasMethod => Method.Length > 0;

    public bool HasLede => Lede.Length > 0;

    public bool IsTesting => Kind == ScreenKind.Testing;

    public bool IsVoicePrompt => Kind == ScreenKind.VoicePrompt;

    /// <summary>The footer action is disabled while the service is unreachable (lead decision, review #3) and while switched off.</summary>
    public bool FooterEnabled => Kind is not (ScreenKind.ServiceUnknown or ScreenKind.ServiceStopped or ScreenKind.Blank or ScreenKind.Off);
}

/// <summary>Everything the main screen depends on, gathered by <see cref="ShellViewModel"/>.</summary>
public sealed record ScreenInputs(
    bool Connected,
    ServiceStatus? Status,
    ServiceRunState ServiceState,
    bool GracePassed,
    TestChecklist? ObservedResults = null,
    bool VoicePromptOpen = false,
    bool VoiceSearching = false,
    bool RetryQueued = false,
    bool StartDeclined = false,
    bool StartingService = false);

/// <summary>Pure mapping from <see cref="ScreenInputs"/> to <see cref="MainScreen"/>; unit-tested.</summary>
public static class ScreenBuilder
{
    private static Loc L => Loc.Instance;

    /// <summary>The screen for <paramref name="i"/>. The on/off switch shows wherever Siteler/Ayrıntılar do, once a first search was offered.</summary>
    public static MainScreen Build(ScreenInputs i)
    {
        var screen = Describe(i);
        var power = i.Connected && i.Status is not null && screen.ShowNav && screen.Kind is not (ScreenKind.FirstRun or ScreenKind.Blank);
        return power ? screen with { ShowPower = true } : screen;
    }

    private static MainScreen Describe(ScreenInputs i)
    {
        if (!i.Connected || i.Status is null)
        {
            if (!i.GracePassed && !i.StartingService) return new MainScreen(ScreenKind.Blank, Lamp.None, "", "", ShowNav: false);
            var headline = L["Attention.ServiceUnreachable"];
            if (i.ServiceState == ServiceRunState.Stopped || i.StartingService)
            {
                var lede = i.StartingService ? L["Attention.StartService.Starting"]
                    : i.StartDeclined ? L["Attention.StartService.Declined"]
                    : L["Attention.ServiceUnreachable.Lede"];
                return new MainScreen(ScreenKind.ServiceStopped, Lamp.Error, headline, lede,
                    i.StartingService ? MainAction.None : MainAction.StartService, L["Attention.StartService"], PrimaryShield: true, ShowNav: false, Badge: TrayBadge.Error);
            }

            return new MainScreen(ScreenKind.ServiceUnknown, Lamp.Error, headline, L["Attention.ServiceUnreachable.Reconnecting"], ShowNav: false, Badge: TrayBadge.Error);
        }

        var s = i.Status;
        var groups = EnabledTargets(s);
        var voiceRow = groups.Discord && s.Voice is VoiceState.Unchecked or VoiceState.Later;

        if (s.State is not (MainState.Testing or MainState.Off) && groups.Discord && (s.VoiceTrial || i.VoicePromptOpen))
        {
            return new MainScreen(ScreenKind.VoicePrompt, Lamp.None, L["Voice.Headline"], L["Voice.Lede"], ShowNav: false, VoiceTrial: s.VoiceTrial,
                Badge: s.VoiceTrial ? TrayBadge.Warn : TrayBadge.Ok);
        }

        switch (s.State)
        {
            case MainState.FirstRun:
                return new MainScreen(ScreenKind.FirstRun, Lamp.Mark, L["FirstRun.Headline"], L["FirstRun.Lede"], MainAction.Start, L["FirstRun.Start"]);
            case MainState.Testing:
                return new MainScreen(ScreenKind.Testing, Lamp.None, i.VoiceSearching ? L["Voice.Searching"] : L["Testing.Headline"], "", ShowNav: false, Badge: TrayBadge.Warn);
            case MainState.Working:
            {
                var results = s.LastTest?.Results ?? i.ObservedResults;
                var method = s.Method is null ? "" : L.Format("Main.Method", s.Method.DisplayName);
                if (s.LastTest?.Outcome == LastTestOutcome.PartialOnly)
                {
                    var summary = results is null ? L["Partial.Fallback"] : Summary(groups, results);
                    return new MainScreen(ScreenKind.Partial, Lamp.Warn, L["Partial.Headline"], summary, ShowVoiceRow: voiceRow, Badge: TrayBadge.Warn, Method: method);
                }

                return new MainScreen(ScreenKind.Working, Lamp.Ok, L["Working.Headline"], ReachableLede(groups), ShowVoiceRow: voiceRow, Badge: TrayBadge.Ok, Method: method);
            }

            case MainState.NothingToFix:
                return new MainScreen(ScreenKind.NothingToFix, Lamp.Ok, L["NothingToFix.Headline"], NothingToFixLede(groups), ShowVoiceRow: voiceRow, Badge: TrayBadge.Ok);
            case MainState.Paused:
                return new MainScreen(ScreenKind.Paused, Lamp.Idle, PausedHeadline(s.PausedUntil), L["Paused.Lede"], MainAction.Resume, L["Paused.Resume"], Badge: TrayBadge.Warn);
            case MainState.Off:
                return new MainScreen(ScreenKind.Off, Lamp.Idle, L["Off.Headline"], L["Off.Lede"], MainAction.TurnOn, L["Off.TurnOn"]);
            case MainState.NeedsAttention:
                return Attention(s, groups, i);
            default:
                return new MainScreen(ScreenKind.Blank, Lamp.None, "", "", ShowNav: false);
        }
    }

    /// <summary>"Saat 14.35'e kadar duraklatıldı" (tr, dative by pronunciation, review #16) / "Paused until 14:35" (en).</summary>
    public static string PausedHeadline(DateTimeOffset? until)
    {
        var local = (until ?? DateTimeOffset.Now).ToLocalTime();
        var tr = L.Culture.TwoLetterISOLanguageName == "tr";
        var time = local.ToString(tr ? "HH.mm" : "HH:mm", CultureInfo.InvariantCulture);
        return L.Format("Paused.Headline", time, tr ? TurkishSuffix.Dative(time) : "");
    }

    private static MainScreen Attention(ServiceStatus s, (bool Discord, bool Roblox) groups, ScreenInputs i)
    {
        var results = s.LastTest?.Results ?? i.ObservedResults;
        switch (s.Attention)
        {
            case AttentionReason.AllMarked:
                return new MainScreen(ScreenKind.Exhausted, Lamp.Warn, L["Exhausted.Headline"], L["Exhausted.Lede"], MainAction.RetryMarks, L["Exhausted.Retry"], Badge: TrayBadge.Warn);
            case AttentionReason.NoneWorked:
            {
                var lede = results is null ? L["Failed.Lede.Generic"] : Summary(groups, results);
                return s.HasMarkedMethods
                    ? new MainScreen(ScreenKind.Failed, Lamp.Error, L["Failed.Headline"], lede, MainAction.RetryMarks, L["Exhausted.Retry"], Badge: TrayBadge.Error)
                    : new MainScreen(ScreenKind.Failed, Lamp.Error, L["Failed.Headline"], lede, MainAction.Retry, L["Failed.Retry"], Badge: TrayBadge.Error);
            }

            case AttentionReason.Offline:
            {
                var queued = s.RetryOnReconnect || i.RetryQueued;
                return new MainScreen(ScreenKind.Offline, Lamp.Warn, L["Offline.Headline"], queued ? L["Offline.Queued"] : "",
                    queued ? MainAction.None : MainAction.Retry, L["Failed.Retry"], Badge: TrayBadge.Warn);
            }

            case AttentionReason.OtherToolRunning:
                return new MainScreen(ScreenKind.OtherToolRunning, Lamp.Error, L["Attention.OtherToolRunning"], L["Attention.OtherToolRunning.Lede"],
                    MainAction.StopOtherTool, L["Attention.StopOtherTool"], Badge: TrayBadge.Error);
            case AttentionReason.RestartRequired:
                return new MainScreen(ScreenKind.RestartRequired, Lamp.Error, L["Attention.RestartRequired"], L["Attention.RestartRequired.Lede"], Badge: TrayBadge.Error);
            case AttentionReason.ResolverFailed:
                return new MainScreen(ScreenKind.ResolverFailed, Lamp.Warn, L["Attention.ResolverFailed"], L["Attention.ResolverFailed.Lede"], MainAction.Retry, L["Failed.Retry"], Badge: TrayBadge.Warn);
            case AttentionReason.EngineFailed:
                return new MainScreen(ScreenKind.EngineFailed, Lamp.Error, L["Attention.EngineFailed"], L["Attention.EngineFailed.Lede"], MainAction.Retry, L["Failed.Retry"], Badge: TrayBadge.Error);
            case AttentionReason.SystemDnsBroken:
                return new MainScreen(ScreenKind.SystemDnsBroken, Lamp.Warn, L["Attention.SystemDnsBroken"], L["Attention.SystemDnsBroken.Lede"],
                    MainAction.EnableEncryptedDns, L["Attention.SystemDnsBroken.Action"], Badge: TrayBadge.Warn);
            default:
                return new MainScreen(ScreenKind.ServiceUnknown, Lamp.Error, L["Attention.ServiceUnreachable"], L["Attention.ServiceUnreachable.Reconnecting"], ShowNav: false, Badge: TrayBadge.Error);
        }
    }

    /// <summary>Which named targets are enabled (Discord row and voice only when the Discord group is on, review #1).</summary>
    public static (bool Discord, bool Roblox) EnabledTargets(ServiceStatus s)
    {
        bool On(GroupId id) => s.Groups.FirstOrDefault(g => g.Id == id)?.Enabled ?? false;
        return (On(GroupId.Discord), On(GroupId.Roblox));
    }

    /// <summary>"Discord'a erişilebiliyor. Roblox sitesine erişilemiyor." from enabled groups and results (review #1).</summary>
    public static string Summary((bool Discord, bool Roblox) groups, TestChecklist results)
    {
        var ok = new List<string>();
        var bad = new List<string>();
        void Add(bool enabled, bool? result, string key)
        {
            if (!enabled || result is null) return;
            (result.Value ? ok : bad).Add(key);
        }

        Add(groups.Discord, results.Discord, "Discord");
        Add(groups.Roblox, results.Roblox, "Roblox");
        if (!groups.Discord && !groups.Roblox && results.OthersFast is { } others) (others ? ok : bad).Add("Sites");
        var parts = new List<string>();
        if (ok.Count > 0) parts.Add(Phrase(ok, reachable: true));
        if (bad.Count > 0) parts.Add(Phrase(bad, reachable: false));
        return parts.Count == 0 ? L["Partial.Fallback"] : string.Join(" ", parts);
    }

    private static string Phrase(List<string> targets, bool reachable)
    {
        if (targets.Count == 2) return reachable ? L["Working.Lede.DiscordRoblox"] : L["Summary.Unreachable.DiscordRoblox"];
        return L.Format(reachable ? "Summary.Reachable" : "Summary.Unreachable", L["Summary." + targets[0]]);
    }

    private static string ReachableLede((bool Discord, bool Roblox) g) => g switch
    {
        (true, true) => L["Working.Lede.DiscordRoblox"],
        (true, false) => L["Working.Lede.Discord"],
        (false, true) => L["Working.Lede.Roblox"],
        _ => L["Working.Lede.Sites"],
    };

    private static string NothingToFixLede((bool Discord, bool Roblox) g) => g switch
    {
        (true, true) => L["NothingToFix.Lede"],
        (true, false) => L["NothingToFix.Lede.Discord"],
        (false, true) => L["NothingToFix.Lede.Roblox"],
        _ => L["NothingToFix.Lede.Sites"],
    };
}
