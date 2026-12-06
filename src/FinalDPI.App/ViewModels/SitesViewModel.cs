using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FinalDPI.App.Localization;
using FinalDPI.App.Services;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Lists;
using FinalDPI.Core.State;
using FinalDPI.Core.Text;

namespace FinalDPI.App.ViewModels;

public enum ListKind
{
    Mine,
    AutoAdded,
    Whitelist,
}

public enum ApplyPhase
{
    None,
    Applying,
    Applied,
    Saved,
    Failed,
}

/// <summary>One group switch row (Discord, Roblox, Yetişkinlere yönelik siteler).</summary>
public sealed partial class GroupSwitch(GroupId id, Func<GroupSwitch, Task> toggled) : ObservableObject
{
    private bool _syncing;

    public GroupId Id { get; } = id;

    [ObservableProperty]
    private string _label = "";

    /// <summary>"441.765 site" for the adult group; empty otherwise.</summary>
    [ObservableProperty]
    private string _caption = "";

    [ObservableProperty]
    private bool _isOn;

    public void Sync(bool on)
    {
        _syncing = true;
        IsOn = on;
        _syncing = false;
    }

    partial void OnIsOnChanged(bool value)
    {
        if (!_syncing) _ = toggled(this);
    }

    public override string ToString() => Label;
}

/// <summary>One list entry row with actions named by their target (review #7).</summary>
public sealed class EntryItem
{
    public EntryItem(string value, string? dateText, ListKind list, IRelayCommand<EntryItem> remove, IRelayCommand<EntryItem>? move)
    {
        Value = value;
        DateText = dateText ?? "";
        List = list;
        RemoveCommand = remove;
        MoveCommand = move;
        Host = value.StartsWith('^') ? value[1..] : value;
    }

    public string Value { get; }

    /// <summary>Shown host ("^" exact marker dropped).</summary>
    public string Host { get; }

    public string DateText { get; }

    public bool HasDate => DateText.Length > 0;

    public ListKind List { get; }

    public bool CanMove => MoveCommand is not null;

    public IRelayCommand<EntryItem> RemoveCommand { get; }

    public IRelayCommand<EntryItem>? MoveCommand { get; }

    /// <summary>"pixiv.net sitesini listeden kaldır".</summary>
    public string RemoveName => Loc.Instance.Format("Sites.RemoveNamed", Host);

    /// <summary>"pixiv.net sitesini Asla dokunma listesine taşı".</summary>
    public string MoveName => Loc.Instance.Format("Sites.MoveNamed", Host);

    public override string ToString() => DateText.Length > 0 ? $"{Host}, {DateText}" : Host;
}

/// <summary>A list section: all entries, a search filter shown above 12 entries (review #11), and the visible rows.</summary>
public sealed partial class EntryList(ListKind kind) : ObservableObject
{
    public const int SearchThreshold = 12;

    private List<EntryItem> _all = [];

    public ListKind Kind { get; } = kind;

    public ObservableCollection<EntryItem> Visible { get; } = [];

    [ObservableProperty]
    private string _search = "";

    [ObservableProperty]
    private bool _showSearch;

    [ObservableProperty]
    private bool _noMatch;

    public int Count => _all.Count;

    public bool HasItems => Visible.Count > 0;

    public void Set(IEnumerable<EntryItem> items)
    {
        _all = items.ToList();
        ShowSearch = _all.Count > SearchThreshold;
        if (!ShowSearch) Search = "";
        Refilter();
        OnPropertyChanged(nameof(Count));
    }

    partial void OnSearchChanged(string value) => Refilter();

    private void Refilter()
    {
        var q = Search.Trim();
        var items = q.Length == 0 ? _all : _all.Where(e => e.Host.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        Visible.Clear();
        foreach (var e in items) Visible.Add(e);
        NoMatch = q.Length > 0 && Visible.Count == 0;
        OnPropertyChanged(nameof(HasItems));
    }
}

/// <summary>An add field ("Sitelerim listesine ekle" / "Asla dokunma listesine ekle") with its feedback lines.</summary>
public sealed partial class AddField(ListKind kind, Func<AddField, string, Task> add) : ObservableObject
{
    public ListKind Kind { get; } = kind;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    private string _text = "";

    /// <summary>True while rejected lines are kept in the field: warn outline (review #6).</summary>
    [ObservableProperty]
    private bool _isInvalid;

    [ObservableProperty]
    private string _feedback = "";

    [ObservableProperty]
    private bool _feedbackIsWarning;

    [ObservableProperty]
    private bool _busy;

    public bool HasFeedback => Feedback.Length > 0;

    partial void OnFeedbackChanged(string value) => OnPropertyChanged(nameof(HasFeedback));

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private Task AddAsync() => add(this, Text);

    private bool CanAdd() => !string.IsNullOrWhiteSpace(Text);

    /// <summary>A multi-line paste is added at once (paste-many); returns the task for tests.</summary>
    public Task PasteAsync(string text)
    {
        Text = text;
        return add(this, text);
    }

    public void Clear()
    {
        Text = "";
        IsInvalid = false;
        Feedback = "";
        FeedbackIsWarning = false;
    }
}

/// <summary>
/// Siteler sheet (A6, A20, Astra review #6, #7, #10, #11, #12). Changes apply immediately; "Uygulandı" only after the
/// engine acknowledged the matching revision (A5).
/// </summary>
public sealed partial class SitesViewModel : ObservableObject
{
    private readonly IFinalDpiClient _client;
    private readonly Func<TimeSpan, Task> _delay;
    private long _pendingRevision = -1;
    private ListsAppliedEvent? _lastApplied;
    private int _phaseToken;
    private bool _syncingAutoAdd;

    public SitesViewModel(IFinalDpiClient client, Func<TimeSpan, Task>? delay = null)
    {
        _client = client;
        _delay = delay ?? (t => Task.Delay(t));
        Groups =
        [
            new GroupSwitch(GroupId.Discord, ToggleGroupAsync),
            new GroupSwitch(GroupId.Roblox, ToggleGroupAsync),
            new GroupSwitch(GroupId.Adult, ToggleGroupAsync),
        ];
        MineField = new AddField(ListKind.Mine, AddAsync);
        WhitelistField = new AddField(ListKind.Whitelist, AddAsync);
        Localize();
    }

    /// <summary>Raised after a row was removed or moved, so the view can keep keyboard focus nearby.</summary>
    public event EventHandler<(ListKind List, int Index)>? RowRemoved;

    public IReadOnlyList<GroupSwitch> Groups { get; }

    public AddField MineField { get; }

    public AddField WhitelistField { get; }

    public EntryList Mine { get; } = new(ListKind.Mine);

    public EntryList Auto { get; } = new(ListKind.AutoAdded);

    public EntryList Whitelist { get; } = new(ListKind.Whitelist);

    [ObservableProperty]
    private bool _autoAddEnabled = true;

    [ObservableProperty]
    private string _autoAddCaption = "";

    [ObservableProperty]
    private ApplyPhase _phase;

    [ObservableProperty]
    private string _phaseText = "";

    /// <summary>Last result sentence, announced through a live region without moving focus (review #6).</summary>
    [ObservableProperty]
    private string _announcement = "";

    [ObservableProperty]
    private bool _isOwner = true;

    [ObservableProperty]
    private bool _loadFailed;

    public bool AutoEmpty => Auto.Count == 0;

    public bool IsFailed => Phase == ApplyPhase.Failed;

    public bool ShowChip => Phase is ApplyPhase.Applying or ApplyPhase.Applied or ApplyPhase.Saved;

    partial void OnPhaseChanged(ApplyPhase value)
    {
        PhaseText = value switch
        {
            ApplyPhase.Applying => Loc.Instance["Sites.Applying"],
            ApplyPhase.Applied => Loc.Instance["Sites.Applied"],
            ApplyPhase.Saved => Loc.Instance["Sites.Saved"],
            ApplyPhase.Failed => Loc.Instance["Sites.ApplyFailed"],
            _ => "",
        };
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(ShowChip));
    }

    partial void OnAutoAddEnabledChanged(bool value)
    {
        AutoAddCaption = Loc.Instance[value ? "Sites.AutoAdd.Caption" : "Sites.AutoAdd.CaptionOff"];
        if (!_syncingAutoAdd) _ = RunAsync(() => _client.SetAutoAddAsync(value));
    }

    /// <summary>Opening the sheet: empty fields, no status (review #6), fresh lists.</summary>
    public async Task OpenAsync()
    {
        MineField.Clear();
        WhitelistField.Clear();
        Phase = ApplyPhase.None;
        Announcement = "";
        await LoadAsync().ConfigureAwait(true);
    }

    public void Localize()
    {
        Groups[0].Label = Loc.Instance["Sites.Group.Discord"];
        Groups[1].Label = Loc.Instance["Sites.Group.Roblox"];
        Groups[2].Label = Loc.Instance["Sites.Group.Adult"];
        AutoAddCaption = Loc.Instance[AutoAddEnabled ? "Sites.AutoAdd.Caption" : "Sites.AutoAdd.CaptionOff"];
        OnPhaseChanged(Phase);
    }

    /// <summary>Status updates: group switches, adult count, auto-add switch, role.</summary>
    public void ApplyStatus(ServiceStatus status, CallerRole role)
    {
        IsOwner = role != CallerRole.Viewer;
        foreach (var g in Groups)
        {
            var summary = status.Groups.FirstOrDefault(x => x.Id == g.Id);
            if (summary is null) continue;
            g.Sync(summary.Enabled);
            if (g.Id == GroupId.Adult) g.Caption = Loc.Instance.Format("Sites.Group.Count", summary.Count.ToString("N0", Loc.Instance.Culture));
        }

        _syncingAutoAdd = true;
        AutoAddEnabled = status.AutoAddEnabled;
        _syncingAutoAdd = false;
        AutoAddCaption = Loc.Instance[AutoAddEnabled ? "Sites.AutoAdd.Caption" : "Sites.AutoAdd.CaptionOff"];
    }

    public async Task LoadAsync()
    {
        try
        {
            var snap = await _client.GetListsAsync().ConfigureAwait(true);
            LoadFailed = false;
            var mine = snap.Groups.FirstOrDefault(g => g.Id == GroupId.Mine)?.Entries ?? [];
            var auto = snap.Groups.FirstOrDefault(g => g.Id == GroupId.AutoAdded)?.Entries ?? [];
            Mine.Set(mine.Select(e => new EntryItem(e.Value, null, ListKind.Mine, RemoveCommand, null)));
            Auto.Set(auto.OrderByDescending(e => e.AddedAt).Select(e => new EntryItem(e.Value, AddedOn(e.AddedAt), ListKind.AutoAdded, RemoveCommand, MoveCommand)));
            Whitelist.Set(snap.Whitelist.Select(e => new EntryItem(e.Value, null, ListKind.Whitelist, RemoveCommand, null)));
            foreach (var g in Groups)
            {
                var v = snap.Groups.FirstOrDefault(x => x.Id == g.Id);
                if (v is null) continue;
                g.Sync(v.Enabled);
                if (g.Id == GroupId.Adult) g.Caption = Loc.Instance.Format("Sites.Group.Count", v.Count.ToString("N0", Loc.Instance.Culture));
            }

            OnPropertyChanged(nameof(AutoEmpty));
        }
        catch (IpcException)
        {
            LoadFailed = true;
        }
    }

    /// <summary>"6 Aralık'ta eklendi" (tr, locative by pronunciation) / "Added December 6" (en).</summary>
    public static string? AddedOn(DateTimeOffset? when)
    {
        if (when is null) return null;
        var c = Loc.Instance.Culture;
        var local = when.Value.ToLocalTime();
        if (c.TwoLetterISOLanguageName == "tr")
        {
            var date = local.ToString("d MMMM", c);
            var month = c.DateTimeFormat.GetMonthName(local.Month);
            return Loc.Instance.Format("Sites.AddedOn", date, TurkishSuffix.Locative(month));
        }

        return Loc.Instance.Format("Sites.AddedOn", local.ToString("MMMM d", CultureInfo.InvariantCulture), "");
    }

    // ------------------------------------------------------------------ events from the service

    public void OnListsApplied(ListsAppliedEvent e)
    {
        _lastApplied = e;
        if (_pendingRevision < 0 || e.Revision < _pendingRevision) return;
        ShowApplied(e.State);
    }

    // ------------------------------------------------------------------ actions

    private async Task ToggleGroupAsync(GroupSwitch g)
    {
        var on = g.IsOn;
        await RunAsync(async () => Track((await _client.SetGroupAsync(g.Id, on).ConfigureAwait(true)).Revision)).ConfigureAwait(true);
    }

    private async Task AddAsync(AddField field, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        field.Busy = true;
        try
        {
            var result = field.Kind == ListKind.Whitelist
                ? await _client.AddWhitelistAsync(text).ConfigureAwait(true)
                : await _client.AddEntriesAsync(GroupId.Mine, text).ConfigureAwait(true);
            var (message, warn) = Describe(result);
            field.Text = string.Join(Environment.NewLine, result.Rejected.Select(r => r.Input));
            field.IsInvalid = result.Rejected.Count > 0;
            field.Feedback = message;
            field.FeedbackIsWarning = warn;
            Announcement = message;
            if (result.Added.Count > 0) Track(result.Revision);
            await LoadAsync().ConfigureAwait(true);
        }
        catch (IpcException)
        {
            field.Feedback = Loc.Instance["Sites.ListsUnavailable"];
            field.FeedbackIsWarning = true;
            Announcement = field.Feedback;
        }
        finally
        {
            field.Busy = false;
        }
    }

    /// <summary>
    /// Builds the result sentence: "4 site eklendi · 1 satır düzeltilmeli" + the specific reason
    /// ("Alanda art arda iki nokta olamaz.", "Eklenmedi · üst alan adı Asla dokunma listesinde.").
    /// </summary>
    public static (string Message, bool Warn) Describe(AddEntriesResult r)
    {
        var L = Loc.Instance;
        var lines = new List<string>();
        var rejected = r.Rejected.Count;
        var added = r.Added.Count;
        var total = added + rejected + r.AlreadyPresent.Count + r.Whitelisted.Count;
        if (rejected > 0 && total > 1)
        {
            lines.Add(L.Format("Sites.PasteResult", added, rejected));
        }
        else if (added > 0)
        {
            lines.Add(added == 1 ? L["Sites.AddedOne"] : L.Format("Sites.AddedCount", added));
        }

        if (rejected == 1)
        {
            lines.Add(Reason(r.Rejected[0]));
        }
        else
        {
            lines.AddRange(r.Rejected.Take(3).Select(x => L.Format("Sites.LineReason", x.Input, Reason(x))));
        }

        if (r.Whitelisted.Count == 1 && total == 1)
        {
            lines.Add(L["Sites.ParentWhitelisted"]);
        }
        else
        {
            lines.AddRange(r.Whitelisted.Take(3).Select(w => L.Format("Sites.LineReason", w.Value, L["Sites.ParentWhitelisted"])));
        }

        if (r.AlreadyPresent.Count > 0 && added == 0 && rejected == 0 && r.Whitelisted.Count == 0) lines.Add(L["Sites.AlreadyPresent"]);
        return (string.Join(Environment.NewLine, lines), rejected > 0 || r.Whitelisted.Count > 0);
    }

    /// <summary>Localised reason for a rejected line. "ornek..com" gets the specific double-dot reason (review #6).</summary>
    public static string Reason(RejectedLine line)
    {
        if (line.Error == ParseError.NotADomainOrIp && line.Input.Contains("..", StringComparison.Ordinal))
            return Loc.Instance["Sites.Error.DoubleDot"];
        return Loc.Instance["Sites.Error." + line.Error];
    }

    [RelayCommand]
    private async Task RemoveAsync(EntryItem? item)
    {
        if (item is null) return;
        var list = ListOf(item.List);
        var index = list.Visible.IndexOf(item);
        await RunAsync(async () =>
        {
            var rev = item.List switch
            {
                ListKind.Whitelist => await _client.RemoveWhitelistAsync(item.Value).ConfigureAwait(true),
                ListKind.AutoAdded => await _client.RemoveEntryAsync(GroupId.AutoAdded, item.Value).ConfigureAwait(true),
                _ => await _client.RemoveEntryAsync(GroupId.Mine, item.Value).ConfigureAwait(true),
            };
            Track(rev.Revision);
            await LoadAsync().ConfigureAwait(true);
            RowRemoved?.Invoke(this, (item.List, index));
        }).ConfigureAwait(true);
    }

    /// <summary>"Asla dokunma'ya taşı": one MoveToWhitelist op, one revision, both lists update (A6, review #12).</summary>
    [RelayCommand]
    private async Task MoveAsync(EntryItem? item)
    {
        if (item is null) return;
        var index = ListOf(item.List).Visible.IndexOf(item);
        await RunAsync(async () =>
        {
            var group = item.List == ListKind.AutoAdded ? GroupId.AutoAdded : GroupId.Mine;
            Track((await _client.MoveToWhitelistAsync(group, item.Value).ConfigureAwait(true)).Revision);
            await LoadAsync().ConfigureAwait(true);
            RowRemoved?.Invoke(this, (item.List, index));
        }).ConfigureAwait(true);
    }

    private EntryList ListOf(ListKind kind) => kind switch
    {
        ListKind.AutoAdded => Auto,
        ListKind.Whitelist => Whitelist,
        _ => Mine,
    };

    private void Track(long revision)
    {
        _pendingRevision = revision;
        if (_lastApplied is { } e && e.Revision >= revision)
        {
            ShowApplied(e.State);
        }
        else
        {
            Phase = ApplyPhase.Applying;
        }
    }

    private void ShowApplied(ListsApplyState state)
    {
        var token = ++_phaseToken;
        switch (state)
        {
            case ListsApplyState.Applying:
                Phase = ApplyPhase.Applying;
                return;
            case ListsApplyState.Failed:
                Phase = ApplyPhase.Failed;
                Announcement = PhaseText;
                return;
            case ListsApplyState.Applied:
                Phase = ApplyPhase.Applied;
                break;
            default:
                Phase = ApplyPhase.Saved;
                break;
        }

        // "Uygulandı" stays 2 s (tokens §8).
        _ = _delay(TimeSpan.FromSeconds(2)).ContinueWith(
            _ =>
            {
                if (token == _phaseToken && Phase is ApplyPhase.Applied or ApplyPhase.Saved) Phase = ApplyPhase.None;
            },
            UiScheduler());
    }

    private static TaskScheduler UiScheduler() =>
        SynchronizationContext.Current is null ? TaskScheduler.Default : TaskScheduler.FromCurrentSynchronizationContext();

    private async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (IpcException)
        {
            Phase = ApplyPhase.Failed;
            Announcement = PhaseText;
        }
    }
}
