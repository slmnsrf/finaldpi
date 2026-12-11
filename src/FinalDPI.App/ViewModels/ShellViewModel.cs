using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FinalDPI.App.Localization;
using FinalDPI.App.Services;
using FinalDPI.Core.Dns;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.State;

namespace FinalDPI.App.ViewModels;

public enum Sheet
{
    None,
    Sites,
    Details,
    About,
}

/// <summary>Construction options for <see cref="ShellViewModel"/>.</summary>
public sealed record ShellOptions
{
    /// <summary>How long a missing connection is tolerated before the unreachable screen shows (no flash at start).</summary>
    public TimeSpan Grace { get; init; } = TimeSpan.FromSeconds(1.5);

    /// <summary>How often the service manager is asked while the pipe is down.</summary>
    public TimeSpan ServicePoll { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Footer and tray "Başka yöntem dene" in quick succession → one request (A1, review #8).</summary>
    public TimeSpan TryAnotherDebounce { get; init; } = TimeSpan.FromSeconds(2);

    public Func<TimeSpan, Task> Delay { get; init; } = t => Task.Delay(t);

    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>Candidate id → read-only parameters for Gelişmiş.</summary>
    public Func<string, string?> DescribeArgs { get; init; } = _ => null;

    /// <summary>The bundled methods offered in Ayrıntılar → Yöntem (catalog order).</summary>
    public Func<IReadOnlyList<ActiveMethod>> Methods { get; init; } = () => [];

    public string? NoticesPath { get; init; }
}

/// <summary>
/// The window's state: main screen, sheets, footer and tray. Thin views bind to this. Service events may arrive on any
/// thread; they are marshalled to the thread that created the view model.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject
{
    private static readonly string[] KnownOtherTools = ["GoodbyeDPI", "zapret", "winws1", "winws2", "dnscrypt-proxy"];

    private readonly IFinalDpiClient _client;
    private readonly IServiceHost _host;
    private readonly IDesktop _desktop;
    private readonly ShellOptions _options;
    private readonly SynchronizationContext? _context;
    private readonly Thread _thread = Thread.CurrentThread;
    private ServiceStatus? _status;
    private ServiceRunState _serviceState = ServiceRunState.Unknown;
    private TestChecklist? _observed;
    private bool _gracePassed;
    private bool _voicePrompt;
    private bool _voiceSearching;
    private bool _retryQueued;
    private bool _startDeclined;
    private bool _startingService;
    private bool _tryBusy;
    private DateTimeOffset _lastTry = DateTimeOffset.MinValue;
    private int _pollGeneration;
    private IReadOnlyList<string> _otherTools = [];
    private AboutViewModel? _about;
    private bool _syncingPower;

    public ShellViewModel(IFinalDpiClient client, IServiceHost host, IDesktop desktop, ShellOptions? options = null)
    {
        _client = client;
        _host = host;
        _desktop = desktop;
        _options = options ?? new ShellOptions();
        _context = SynchronizationContext.Current;
        Sites = new SitesViewModel(client, _options.Delay);
        Details = new DetailsViewModel(client, desktop, _options.DescribeArgs, _options.Methods);
        Details.AboutRequested += (_, _) => ActiveSheet = Sheet.About;
        _screen = ScreenBuilder.Build(Inputs());

        client.ConnectionChanged += (_, c) => Post(() => OnConnection(c));
        client.StatusChanged += (_, s) => Post(() => OnStatus(s));
        client.TestProgress += (_, e) => Post(() => OnProgress(e));
        client.ListsApplied += (_, e) => Post(() => Sites.OnListsApplied(e));
        client.AutoAdded += (_, _) => Post(OnAutoAdded);
        client.OtherToolsFound += (_, e) => Post(() =>
        {
            _otherTools = e.Names;
            Details.ApplyOtherTools(e.Names);
        });
        Loc.Instance.PropertyChanged += OnLanguageChanged;
    }

    /// <summary>The window should come to the front (tray "aç", second launch, a search started from the tray).</summary>
    public event EventHandler? ShowWindowRequested;

    /// <summary>The voice question appeared: its heading takes focus (review #5).</summary>
    public event EventHandler? VoicePromptShown;

    public TestingViewModel Testing { get; } = new();

    public SitesViewModel Sites { get; }

    public DetailsViewModel Details { get; }

    public AboutViewModel About => _about ??= new AboutViewModel(_options.NoticesPath);

    public IFinalDpiClient Client => _client;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FooterEnabled), nameof(FooterSearching), nameof(TrayTooltip), nameof(TrayStatus), nameof(TrayBadge), nameof(CanPause))]
    private MainScreen _screen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FooterSearching), nameof(HasSheet), nameof(SheetTitle))]
    private Sheet _activeSheet;

    [ObservableProperty]
    private bool _trayIconVisible = true;

    [ObservableProperty]
    private bool _isPaused;

    /// <summary>The on/off switch on the main screen and in the tray; follows the service and asks it on change.</summary>
    [ObservableProperty]
    private bool _isOn = true;

    public bool HasSheet => ActiveSheet != Sheet.None;

    public string SheetTitle => ActiveSheet switch
    {
        Sheet.Sites => Loc.Instance["Sites.Title"],
        Sheet.Details => Loc.Instance["Details.Title"],
        Sheet.About => Loc.Instance["Details.About"],
        _ => "",
    };

    public bool FooterEnabled => Screen.FooterEnabled;

    /// <summary>A search runs while a sheet is open: the footer shows it with "İptal" (review #8).</summary>
    public bool FooterSearching => Screen.IsTesting && HasSheet;

    public TrayBadge TrayBadge => Screen.Badge;

    /// <summary>Tray status line and tooltip word: the headline of the state (review #14).</summary>
    public string TrayStatus => Screen.Kind switch
    {
        ScreenKind.Blank => Loc.Instance["Tray.Status.Plain"],
        ScreenKind.VoicePrompt => Loc.Instance["Working.Headline"],
        ScreenKind.Testing => Loc.Instance["Testing.Headline"],
        ScreenKind.Off => Loc.Instance["Tray.Status.Off"],
        _ => Screen.Headline,
    };

    /// <summary>"FinalDPI — Uygun yöntem aranıyor" (review #14).</summary>
    public string TrayTooltip => Loc.Instance.Format("Tray.Tooltip", TrayStatus);

    public bool CanPause => _client.IsConnected && _status is { State: MainState.Working or MainState.NothingToFix or MainState.Paused };

    public ServiceStatus? Status => _status;

    // ------------------------------------------------------------------ commands

    /// <summary>The one yellow key of the current screen.</summary>
    [RelayCommand]
    private async Task PrimaryAsync()
    {
        switch (Screen.Primary)
        {
            case MainAction.Start:
                await Call(() => _client.StartTestAsync(_desktop.TestMode)).ConfigureAwait(true);
                break;
            case MainAction.Resume:
                await Call(() => _client.ResumeAsync()).ConfigureAwait(true);
                break;
            case MainAction.RetryMarks:
                await Call(async () =>
                {
                    await _client.ResetMarksAsync(MarkScope.Network).ConfigureAwait(true);
                    await _client.StartTestAsync(_desktop.TestMode).ConfigureAwait(true);
                }).ConfigureAwait(true);
                break;
            case MainAction.Retry when Screen.Kind == ScreenKind.Offline:
                await TryAnotherAsync().ConfigureAwait(true);
                break;
            case MainAction.Retry:
                await Call(() => _client.StartTestAsync(_desktop.TestMode)).ConfigureAwait(true);
                break;
            case MainAction.StartService:
                _startingService = true;
                _startDeclined = false;
                Rebuild();
                var ok = await _host.StartElevatedAsync().ConfigureAwait(true);
                _startingService = false;
                _startDeclined = !ok;
                _serviceState = _host.Query();
                Rebuild();
                break;
            case MainAction.StopOtherTool:
                var names = _otherTools.Count > 0 ? _otherTools : KnownOtherTools;
                await Call(() => _client.StopOtherToolsAsync(names)).ConfigureAwait(true);
                break;
            case MainAction.EnableEncryptedDns:
                await Call(() => _client.SetDnsAsync(DnsChoice.Cloudflare)).ConfigureAwait(true);
                break;
            case MainAction.TurnOn:
                IsOn = true;
                break;
        }
    }

    /// <summary>Tray: "FinalDPI'yi durdur" / "FinalDPI'yi çalıştır" — the same switch as on the main screen.</summary>
    [RelayCommand]
    private void TogglePower() => IsOn = !IsOn;

    partial void OnIsOnChanged(bool value)
    {
        if (!_syncingPower) _ = SetPowerAsync(value);
    }

    private async Task SetPowerAsync(bool on)
    {
        try
        {
            await _client.SetEnabledAsync(on).ConfigureAwait(true);
        }
        catch (IpcException)
        {
            SyncPower(); // refused (e.g. a search would not stop): show what the service says
        }
    }

    private void SyncPower()
    {
        _syncingPower = true;
        IsOn = _status?.State != MainState.Off;
        _syncingPower = false;
    }

    /// <summary>İptal on the Testing screen and in the footer. During a voice re-check it keeps the previous method.</summary>
    [RelayCommand]
    private Task CancelAsync() => Call(() => _client.CancelTestAsync());

    /// <summary>
    /// "Sorun mu var? Başka yöntem dene" from the footer and the tray (A1). During a search it shows the progress;
    /// offline it queues one retry and says so at once (review #3); rapid repeats → one request (review #8).
    /// </summary>
    [RelayCommand]
    private async Task TryAnotherAsync()
    {
        if (!Screen.FooterEnabled) return;
        if (_status?.State == MainState.Testing)
        {
            ActiveSheet = Sheet.None;
            ShowWindowRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        var now = _options.Clock();
        if (_tryBusy || now - _lastTry < _options.TryAnotherDebounce) return;
        _lastTry = now;
        _tryBusy = true;
        try
        {
            if (_status is { State: MainState.NeedsAttention, Attention: AttentionReason.Offline })
            {
                _retryQueued = true;
                Rebuild();
            }

            await Call(() => _client.TryAnotherAsync()).ConfigureAwait(true);
        }
        finally
        {
            _tryBusy = false;
        }
    }

    /// <summary>Tray: try another and bring the window up so the search is visible.</summary>
    [RelayCommand]
    private async Task TryAnotherFromTrayAsync()
    {
        await TryAnotherAsync().ConfigureAwait(true);
        ShowWindowRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Footer while searching from a sheet: close the sheet so the progress shows.</summary>
    [RelayCommand]
    private void ShowProgress() => ActiveSheet = Sheet.None;

    [RelayCommand]
    private async Task OpenSitesAsync()
    {
        ActiveSheet = Sheet.Sites;
        await Sites.OpenAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void OpenDetails()
    {
        Details.Open(_status, _client.Role);
        ActiveSheet = Sheet.Details;
    }

    /// <summary>"Bitti" / Esc. About returns to Details; the others to the main screen.</summary>
    [RelayCommand]
    private void CloseSheet() => ActiveSheet = ActiveSheet == Sheet.About ? Sheet.Details : Sheet.None;

    [RelayCommand]
    private void CheckVoice()
    {
        _voicePrompt = true;
        Rebuild();
    }

    [RelayCommand]
    private Task VoiceYesAsync() => AnswerVoice(VoiceAnswerKind.Yes);

    [RelayCommand]
    private Task VoiceNoAsync() => AnswerVoice(VoiceAnswerKind.No);

    [RelayCommand]
    private Task VoiceLaterAsync() => AnswerVoice(VoiceAnswerKind.Later);

    /// <summary>"Önceki yöntemi kullan": end the voice trial and restore the committed method (A3, A13, review #5).</summary>
    [RelayCommand]
    private async Task VoiceUsePreviousAsync()
    {
        _voicePrompt = false;
        // During a voice trial the service treats VoiceAnswer(No) as "keep the previous setup"; while the voice search
        // itself is still running, cancelling it restores the previous method.
        await Call(() => _status?.VoiceTrial == true && _status.State != MainState.Testing
            ? _client.VoiceAnswerAsync(VoiceAnswerKind.No)
            : _client.CancelTestAsync()).ConfigureAwait(true);
        Rebuild();
    }

    /// <summary>Tray: "15 dakika duraklat" / "Şimdi devam et".</summary>
    [RelayCommand]
    private Task TogglePauseAsync() =>
        _status?.State == MainState.Paused ? Call(() => _client.ResumeAsync()) : Call(() => _client.PauseAsync(15));

    /// <summary>Tray: "Tepsi simgesini kapat" — same setting as the Details switch (review #13).</summary>
    [RelayCommand]
    private Task HideTrayAsync()
    {
        TrayIconVisible = false;
        return Call(() => _client.SetTrayIconAsync(false));
    }

    [RelayCommand]
    private void OpenWindow() => ShowWindowRequested?.Invoke(this, EventArgs.Empty);

    // ------------------------------------------------------------------ service events

    private void OnConnection(bool connected)
    {
        if (connected)
        {
            _gracePassed = true;
            _startDeclined = false;
            _serviceState = ServiceRunState.Running;
        }
        else
        {
            _status = null;
            _ = PollServiceAsync(++_pollGeneration);
        }

        Rebuild();
    }

    private async Task PollServiceAsync(int generation)
    {
        if (!_gracePassed && _options.Grace > TimeSpan.Zero) await _options.Delay(_options.Grace).ConfigureAwait(true);
        while (generation == _pollGeneration && !_client.IsConnected)
        {
            _gracePassed = true;
            var state = _host.Query();
            if (state != _serviceState || Screen.Kind == ScreenKind.Blank)
            {
                _serviceState = state;
                Rebuild();
            }

            if (_options.ServicePoll <= TimeSpan.Zero) return;
            await _options.Delay(_options.ServicePoll).ConfigureAwait(true);
        }
    }

    private void OnStatus(ServiceStatus s)
    {
        var previous = _status;
        _status = s;
        var (discord, roblox) = ScreenBuilder.EnabledTargets(s);
        if (s.State == MainState.Testing && previous?.State != MainState.Testing)
        {
            Testing.Reset(discord, roblox);
        }
        else
        {
            Testing.SetRows(discord, roblox);
        }

        if (s.State != MainState.Testing) _voiceSearching = false;
        if (s.State == MainState.Testing) _voicePrompt = false;
        if (s.Attention != AttentionReason.Offline) _retryQueued = false;
        if (!s.VoiceTrial && previous?.VoiceTrial == true) _voicePrompt = false;
        IsPaused = s.State == MainState.Paused;
        SyncPower();
        TrayIconVisible = s.TrayIconVisible;
        Sites.ApplyStatus(s, _client.Role);
        Details.ApplyStatus(s, _client.Role);
        Rebuild();
    }

    private void OnProgress(TestProgressEvent e)
    {
        Testing.Apply(e);
        _observed = e.Checklist;
    }

    private void OnAutoAdded()
    {
        // Owner decision: no notification for auto-added sites; the list just updates if Siteler is open.
        if (ActiveSheet == Sheet.Sites) _ = Sites.LoadAsync();
    }

    private async Task AnswerVoice(VoiceAnswerKind answer)
    {
        _voicePrompt = false;
        if (answer == VoiceAnswerKind.No) _voiceSearching = true;
        await Call(() => _client.VoiceAnswerAsync(answer)).ConfigureAwait(true);
        Rebuild();
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e) => Post(() =>
    {
        Sites.Localize();
        Details.Localize();
        if (_status is not null)
        {
            Sites.ApplyStatus(_status, _client.Role);
            Details.ApplyStatus(_status, _client.Role);
            var (d, r) = ScreenBuilder.EnabledTargets(_status);
            Testing.SetRows(d, r);
        }

        _about = null;
        OnPropertyChanged(nameof(About));
        OnPropertyChanged(nameof(SheetTitle));
        Rebuild();
    });

    private ScreenInputs Inputs() => new(
        _client.IsConnected,
        _status,
        _serviceState,
        _gracePassed,
        _observed,
        _voicePrompt,
        _voiceSearching,
        _retryQueued,
        _startDeclined,
        _startingService);

    private void Rebuild()
    {
        var before = Screen.Kind;
        var next = ScreenBuilder.Build(Inputs());
        if (next.Kind == ScreenKind.Testing && _status?.State == MainState.Testing) Testing.StepText = Testing.StepText.Length == 0 ? TestingViewModel.StepSentence(TestStep.Preparing) : Testing.StepText;
        if (!Equals(next, Screen)) Screen = next;
        else
        {
            OnPropertyChanged(nameof(TrayTooltip));
            OnPropertyChanged(nameof(TrayStatus));
        }

        OnPropertyChanged(nameof(CanPause));
        if (next.Kind == ScreenKind.VoicePrompt && before != ScreenKind.VoicePrompt) VoicePromptShown?.Invoke(this, EventArgs.Empty);
    }

    private async Task Call(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (IpcException)
        {
            // The status stream reports the outcome; a dropped connection shows the unreachable screen.
        }
    }

    private void Post(Action action)
    {
        if (_context is null || Thread.CurrentThread == _thread)
        {
            action();
        }
        else
        {
            _context.Post(_ => action(), null);
        }
    }
}
