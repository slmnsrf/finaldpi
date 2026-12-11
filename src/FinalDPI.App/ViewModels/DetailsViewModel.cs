using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FinalDPI.App.Localization;
using FinalDPI.App.Services;
using FinalDPI.Core.Dns;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Isp;
using FinalDPI.Core.Presets;
using FinalDPI.Core.State;

namespace FinalDPI.App.ViewModels;

/// <summary>A choice in a labelled ComboBox.</summary>
public sealed record Choice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Platform actions Details needs (opening folders, files, elevation); faked in tests and screenshots.</summary>
public interface IDesktop
{
    void OpenFolder(string path);

    void RevealFile(string path);

    string DesktopFolder { get; }

    /// <summary>Re-runs FinalDPI elevated to remove other tools (admin-only pipe method, A16).</summary>
    Task<bool> RemoveOtherToolsElevatedAsync(IReadOnlyList<string> names);

    /// <summary>Test type preference (kept per user, used for searches started from the app).</summary>
    TestMode TestMode { get; set; }

    /// <summary>"tr"/"en" chosen in Ayrıntılar → Dil, or null to follow Windows.</summary>
    string? Language { get; set; }
}

/// <summary>
/// Ayrıntılar sheet (A8, Astra review #13, #15, #16). Top: Ağ, Yöntem (Otomatik or a bundled method picked by hand), DNS.
/// Then logs, diagnostics, Dil, Tepsi simgesini göster, Hakkında. Everything else under Gelişmiş.
/// </summary>
public sealed partial class DetailsViewModel : ObservableObject
{
    private readonly IFinalDpiClient _client;
    private readonly IDesktop _desktop;
    private readonly Func<string, string?> _describeArgs;
    private readonly Func<IReadOnlyList<ActiveMethod>> _methods;
    private ServiceStatus? _lastStatus;
    private CallerRole _lastRole;
    private bool _syncing;
    private bool _customPending;
    private IReadOnlyList<string> _otherTools = [];

    public DetailsViewModel(IFinalDpiClient client, IDesktop desktop, Func<string, string?> describeArgs, Func<IReadOnlyList<ActiveMethod>>? methods = null)
    {
        _client = client;
        _desktop = desktop;
        _describeArgs = describeArgs;
        _methods = methods ?? (() => []);
        Localize();
        _syncing = true;
        SelectedTestMode = TestModes.FirstOrDefault(t => t.Value == desktop.TestMode) ?? TestModes[1];
        _syncing = false;
    }

    /// <summary>Raised when "Hakkında ve lisanslar" is activated.</summary>
    public event EventHandler? AboutRequested;

    public ObservableCollection<Choice<DnsChoice>> DnsOptions { get; } = [];

    public ObservableCollection<Choice<UiLanguage>> Languages { get; } = [];

    public ObservableCollection<Choice<IspId?>> IspOptions { get; } = [];

    public ObservableCollection<Choice<TestMode>> TestModes { get; } = [];

    /// <summary>"Otomatik" followed by the bundled methods; the value is a preset id (null = automatic).</summary>
    public ObservableCollection<Choice<string?>> MethodOptions { get; } = [];

    [ObservableProperty]
    private string _network = "";

    [ObservableProperty]
    private Choice<string?>? _selectedMethod;

    /// <summary>"Şu an: GoodbyeDPI · Standart" under the label while the choice is automatic; empty once a method is picked by hand.</summary>
    [ObservableProperty]
    private string _methodNow = "";

    /// <summary>The owner may pick a method, except while a search is choosing one.</summary>
    [ObservableProperty]
    private bool _canPickMethod;

    [ObservableProperty]
    private string _dnsNow = "";

    [ObservableProperty]
    private Choice<DnsChoice>? _selectedDns;

    [ObservableProperty]
    private string _customDns = "";

    [ObservableProperty]
    private string _customDnsError = "";

    [ObservableProperty]
    private Choice<UiLanguage>? _selectedLanguage;

    [ObservableProperty]
    private bool _trayIconVisible = true;

    [ObservableProperty]
    private Choice<IspId?>? _selectedIsp;

    [ObservableProperty]
    private Choice<TestMode>? _selectedTestMode;

    [ObservableProperty]
    private string _parameters = "";

    [ObservableProperty]
    private string _marksCaption = "";

    [ObservableProperty]
    private bool _hasMarks;

    [ObservableProperty]
    private string _diagnosticsCaption = "";

    [ObservableProperty]
    private bool _showOtherTools;

    [ObservableProperty]
    private string _otherToolsCaption = "";

    [ObservableProperty]
    private bool _isOwner = true;

    [ObservableProperty]
    private bool _advancedExpanded;

    public bool IsCustomDns => SelectedDns?.Value == DnsChoice.Custom;

    public bool HasCustomDnsError => CustomDnsError.Length > 0;

    public bool HasDiagnosticsCaption => DiagnosticsCaption.Length > 0;

    partial void OnCustomDnsErrorChanged(string value) => OnPropertyChanged(nameof(HasCustomDnsError));

    partial void OnDiagnosticsCaptionChanged(string value) => OnPropertyChanged(nameof(HasDiagnosticsCaption));

    public void Localize()
    {
        var L = Loc.Instance;
        _syncing = true;
        var dns = SelectedDns?.Value;
        DnsOptions.Clear();
        foreach (var (c, key) in new[]
                 {
                     (DnsChoice.Automatic, "Details.Dns.Automatic"), (DnsChoice.Cloudflare, "Details.Dns.Cloudflare"),
                     (DnsChoice.Google, "Details.Dns.Google"), (DnsChoice.AdGuard, "Details.Dns.AdGuard"),
                     (DnsChoice.Custom, "Details.Dns.Custom"), (DnsChoice.Keep, "Details.Dns.Keep"),
                 })
        {
            DnsOptions.Add(new Choice<DnsChoice>(c, L[key]));
        }

        SelectedDns = DnsOptions.FirstOrDefault(o => o.Value == dns) ?? DnsOptions[0];
        var lang = SelectedLanguage?.Value;
        Languages.Clear();
        Languages.Add(new Choice<UiLanguage>(UiLanguage.Tr, L["Details.Language.Tr"]));
        Languages.Add(new Choice<UiLanguage>(UiLanguage.En, L["Details.Language.En"]));
        SelectedLanguage = Languages.FirstOrDefault(o => o.Value == lang) ?? (L.Culture.TwoLetterISOLanguageName == "tr" ? Languages[0] : Languages[1]);
        var mode = SelectedTestMode?.Value ?? _desktop.TestMode;
        TestModes.Clear();
        TestModes.Add(new Choice<TestMode>(TestMode.Quick, L["Details.TestMode.Quick"]));
        TestModes.Add(new Choice<TestMode>(TestMode.Standard, L["Details.TestMode.Standard"]));
        TestModes.Add(new Choice<TestMode>(TestMode.Full, L["Details.TestMode.Full"]));
        SelectedTestMode = TestModes.First(t => t.Value == mode);
        _syncing = false;
    }

    public void ApplyStatus(ServiceStatus s, CallerRole role)
    {
        var L = Loc.Instance;
        _syncing = true;
        _lastStatus = s;
        _lastRole = role;
        IsOwner = role != CallerRole.Viewer;
        Network = IspName(s.Isp);
        ApplyMethod(s);
        DnsNow = L.Format("Details.Dns.Now", DnsName(s.Dns));
        // A custom address being typed is not overwritten by status updates until it is applied or abandoned.
        if (!_customPending) SelectedDns = DnsOptions.FirstOrDefault(o => o.Value == s.Dns.Choice) ?? DnsOptions[0];
        if (s.Dns.Choice == DnsChoice.Custom && CustomDns.Length == 0) CustomDns = s.Dns.Custom ?? "";
        TrayIconVisible = s.TrayIconVisible;

        var isps = Enum.GetValues<IspId>().Where(i => i != IspId.Unknown).ToList();
        if (IspOptions.Count != isps.Count + 1 || IspOptions[0].Label != L.Format("Details.Isp.Auto", IspName(s.IspDetected)))
        {
            IspOptions.Clear();
            IspOptions.Add(new Choice<IspId?>(null, L.Format("Details.Isp.Auto", IspName(s.IspDetected))));
            foreach (var i in isps) IspOptions.Add(new Choice<IspId?>(i, IspName(i)));
        }

        SelectedIsp = s.Isp == s.IspDetected ? IspOptions[0] : IspOptions.FirstOrDefault(o => o.Value == s.Isp) ?? IspOptions[0];
        Parameters = s.Method is null ? L["Details.Params.None"] : _describeArgs(s.Method.CandidateId) ?? s.Method.CandidateId;
        HasMarks = s.HasMarkedMethods;
        if (MarksCaption != L["Details.ResetMarks.Done"] || s.HasMarkedMethods)
            MarksCaption = L[s.HasMarkedMethods ? "Details.ResetMarks.Some" : "Details.ResetMarks.None"];
        _syncing = false;
        OnPropertyChanged(nameof(IsCustomDns));
    }

    /// <summary>
    /// The Yöntem row, shaped like the DNS row. Automatic: "Otomatik" is selected and the caption names the method in use.
    /// Picked by hand: that method is selected and the caption goes away. Call while syncing.
    /// </summary>
    private void ApplyMethod(ServiceStatus s)
    {
        var L = Loc.Instance;
        CanPickMethod = IsOwner && s.State != MainState.Testing;
        var manual = s.MethodManual && s.Method is not null;
        var current = s.Method?.DisplayName ?? (s.State == MainState.NothingToFix ? L["Details.Method.None"] : L["Details.Method.NotFound"]);
        var catalog = _methods();
        MethodNow = manual ? "" : L.Format("Details.Method.Now", current);
        var wanted = new List<Choice<string?>> { new(null, L["Details.Method.Auto"]) };
        wanted.AddRange(catalog.Select(m => new Choice<string?>(m.CandidateId, m.DisplayName)));
        if (s.Method is { } active && catalog.All(m => m.CandidateId != active.CandidateId))
        {
            wanted.Add(new Choice<string?>(active.CandidateId, active.DisplayName)); // not in this app's catalog copy: still show it
        }

        if (!MethodOptions.SequenceEqual(wanted))
        {
            MethodOptions.Clear();
            foreach (var option in wanted) MethodOptions.Add(option);
        }

        SelectedMethod = manual ? MethodOptions.First(o => o.Value == s.Method!.CandidateId) : MethodOptions[0];
    }

    /// <summary>Opening the sheet drops an abandoned custom-DNS edit and old captions.</summary>
    public void Open(ServiceStatus? status, CallerRole role)
    {
        _customPending = false;
        CustomDnsError = "";
        DiagnosticsCaption = "";
        if (status is not null) ApplyStatus(status, role);
    }

    public void ApplyOtherTools(IReadOnlyList<string> names)
    {
        _otherTools = names;
        ShowOtherTools = names.Count > 0;
        OtherToolsCaption = names.Count == 0 ? "" : Loc.Instance.Format("Details.RemoveOtherTools.Found", string.Join(", ", names));
    }

    public static string IspName(IspId isp) => isp == IspId.Unknown ? Loc.Instance["Isp.Unknown"] : Loc.Instance["Isp." + isp];

    public static string DnsName(DnsSummary dns)
    {
        var L = Loc.Instance;
        return dns.Effective switch
        {
            DnsChoice.Keep or DnsChoice.Automatic => L["Details.Dns.System"],
            DnsChoice.Custom => L.Format("Details.Dns.Encrypted", dns.Custom ?? L["Details.Dns.Custom"]),
            var c => L.Format("Details.Dns.Encrypted", L["Details.Dns." + c]),
        };
    }

    partial void OnSelectedDnsChanged(Choice<DnsChoice>? value)
    {
        OnPropertyChanged(nameof(IsCustomDns));
        CustomDnsError = "";
        if (_syncing || value is null) return;
        _customPending = value.Value == DnsChoice.Custom;
        if (_customPending) return;
        _ = Safe(() => _client.SetDnsAsync(value.Value));
    }

    partial void OnSelectedMethodChanged(Choice<string?>? value)
    {
        if (_syncing || value is null) return;
        _ = PickMethodAsync(value.Value);
    }

    /// <summary>The service validates the id; when it refuses (a search just started), the row goes back to what is in effect.</summary>
    private async Task PickMethodAsync(string? candidateId)
    {
        try
        {
            await _client.SetMethodAsync(candidateId).ConfigureAwait(true);
        }
        catch (IpcException)
        {
            if (_lastStatus is not null) ApplyStatus(_lastStatus, _lastRole);
        }
    }

    partial void OnSelectedLanguageChanged(Choice<UiLanguage>? value)
    {
        if (_syncing || value is null) return;
        var lang = value.Value;
        _desktop.Language = lang == UiLanguage.Tr ? "tr" : "en";
        Loc.Instance.SetLanguage(_desktop.Language);
        _ = Safe(() => _client.SetLanguageAsync(lang));
    }

    partial void OnTrayIconVisibleChanged(bool value)
    {
        if (_syncing) return;
        _ = Safe(() => _client.SetTrayIconAsync(value));
    }

    partial void OnSelectedIspChanged(Choice<IspId?>? value)
    {
        if (_syncing || value is null) return;
        _ = Safe(() => _client.SetIspAsync(value.Value));
    }

    partial void OnSelectedTestModeChanged(Choice<TestMode>? value)
    {
        if (_syncing || value is null) return;
        _desktop.TestMode = value.Value;
    }

    /// <summary>The custom address is validated by the service; an error is shown under the field (A8).</summary>
    [RelayCommand]
    private async Task ApplyCustomDnsAsync()
    {
        CustomDnsError = "";
        try
        {
            await _client.SetDnsAsync(DnsChoice.Custom, CustomDns.Trim()).ConfigureAwait(true);
            _customPending = false;
        }
        catch (IpcException)
        {
            CustomDnsError = Loc.Instance["Details.Dns.CustomInvalid"];
        }
    }

    [RelayCommand]
    private void OpenLogs() =>
        _desktop.OpenFolder(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FinalDPI", "logs"));

    [RelayCommand]
    private async Task ExportDiagnosticsAsync()
    {
        DiagnosticsCaption = Loc.Instance["Details.Diagnostics.Working"];
        try
        {
            var result = await _client.ExportDiagnosticsAsync().ConfigureAwait(true);
            var target = Path.Combine(_desktop.DesktopFolder, Path.GetFileName(result.Path));
            File.Copy(result.Path, target, overwrite: true);
            DiagnosticsCaption = Loc.Instance.Format("Details.Diagnostics.Saved", Path.GetFileName(target));
            _desktop.RevealFile(target);
        }
        catch (Exception ex) when (ex is IpcException or IOException or UnauthorizedAccessException)
        {
            DiagnosticsCaption = Loc.Instance["Details.Diagnostics.Failed"];
        }
    }

    [RelayCommand]
    private void OpenAbout() => AboutRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task ResetMarksAsync()
    {
        try
        {
            await _client.ResetMarksAsync(MarkScope.Network).ConfigureAwait(true);
            MarksCaption = Loc.Instance["Details.ResetMarks.Done"];
            HasMarks = false;
        }
        catch (IpcException)
        {
        }
    }

    [RelayCommand]
    private async Task RemoveOtherToolsAsync()
    {
        if (_otherTools.Count == 0) return;
        if (await _desktop.RemoveOtherToolsElevatedAsync(_otherTools).ConfigureAwait(true)) ApplyOtherTools([]);
    }

    private static async Task Safe(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (IpcException)
        {
        }
    }
}
