using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using FinalDPI.App.Localization;
using FinalDPI.Core.Ipc;

namespace FinalDPI.App.ViewModels;

public enum CheckState
{
    Waiting,
    Running,
    Done,
    Failed,
}

/// <summary>One checklist row: "Discord", "Roblox sitesi", "Diğer sitelerin hızı".</summary>
public sealed partial class CheckRow : ObservableObject
{
    public CheckRow(string key, string label)
    {
        Key = key;
        Label = label;
    }

    public string Key { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutomationName))]
    private string _label;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutomationName))]
    private CheckState _state;

    /// <summary>"Discord, tamamlandı" / "Roblox sitesi, kontrol ediliyor" / "Diğer sitelerin hızı, bekliyor" (review #2).</summary>
    public string AutomationName => Loc.Instance.Format(State switch
    {
        CheckState.Done => "Testing.Row.Done",
        CheckState.Running => "Testing.Row.Running",
        CheckState.Failed => "Testing.Row.Failed",
        _ => "Testing.Row.Waiting",
    }, Label);

    /// <summary>Items controls expose items by ToString to UI Automation.</summary>
    public override string ToString() => AutomationName;
}

/// <summary>
/// The Testing screen. One <see cref="TestProgressEvent"/> step drives the sentence, the checklist and the
/// progress line together (Astra review #2).
/// </summary>
public sealed partial class TestingViewModel : ObservableObject
{
    private TestProgressEvent? _last;
    private double _floor;

    public ObservableCollection<CheckRow> Rows { get; } = [];

    [ObservableProperty]
    private string _stepText = "";

    [ObservableProperty]
    private double _progress;

    /// <summary>İptal is disabled while the previous connection is being restored.</summary>
    [ObservableProperty]
    private bool _canCancel = true;

    /// <summary>Starts a fresh run: progress back to zero, rows waiting.</summary>
    public void Reset(bool discord, bool roblox)
    {
        _floor = 0;
        _last = null;
        Progress = 0;
        CanCancel = true;
        StepText = Loc.Instance["Testing.Step.Preparing"];
        SetRows(discord, roblox);
    }

    /// <summary>Rows follow enabled groups: no Discord row when the Discord group is off (review #1).</summary>
    public void SetRows(bool discord, bool roblox)
    {
        var keys = new List<(string Key, string Label)>();
        if (discord) keys.Add(("discord", Loc.Instance["Testing.Row.Discord"]));
        if (roblox) keys.Add(("roblox", Loc.Instance["Testing.Row.Roblox"]));
        keys.Add(("others_fast", Loc.Instance["Testing.Row.Others"]));
        if (Rows.Select(r => r.Key).SequenceEqual(keys.Select(k => k.Key)))
        {
            for (var i = 0; i < keys.Count; i++) Rows[i].Label = keys[i].Label;
        }
        else
        {
            Rows.Clear();
            foreach (var (key, label) in keys) Rows.Add(new CheckRow(key, label));
        }

        if (_last is not null) Apply(_last);
    }

    public void Apply(TestProgressEvent e)
    {
        _last = e;
        StepText = StepSentence(e.Step);
        CanCancel = e.Step != TestStep.RestoringPrevious;
        foreach (var row in Rows)
        {
            var (result, runningStep) = row.Key switch
            {
                "discord" => (e.Checklist.Discord, TestStep.CheckingDiscord),
                "roblox" => (e.Checklist.Roblox, TestStep.CheckingRoblox),
                _ => (e.Checklist.OthersFast, TestStep.CheckingSpeed),
            };
            row.State = result switch
            {
                true => CheckState.Done,
                false => CheckState.Failed,
                null when e.Step == runningStep => CheckState.Running,
                _ => CheckState.Waiting,
            };
        }

        var within = e.Step switch
        {
            TestStep.Preparing => 0.1,
            TestStep.CheckingConnection => 0.2,
            TestStep.MeasuringBaseline => 0.3,
            TestStep.ApplyingDns => 0.35,
            TestStep.StartingMethod => 0.45,
            TestStep.CheckingDiscord => 0.6,
            TestStep.CheckingRoblox => 0.75,
            TestStep.CheckingSpeed => 0.9,
            _ => 1.0,
        };
        var overall = e.Step == TestStep.RestoringPrevious ? 1.0
            : e.Total > 0 && e.Index > 0 ? (e.Index - 1 + within) / e.Total
            : within * 0.15;

        // The line never goes backwards within a run.
        _floor = Math.Max(_floor, Math.Clamp(overall, 0, 1));
        Progress = _floor;
    }

    public static string StepSentence(TestStep step) => Loc.Instance[step switch
    {
        TestStep.Preparing => "Testing.Step.Preparing",
        TestStep.CheckingConnection => "Testing.Step.Network",
        TestStep.MeasuringBaseline => "Testing.Step.Baseline",
        TestStep.ApplyingDns => "Testing.Step.Dns",
        TestStep.StartingMethod => "Testing.Step.Starting",
        TestStep.CheckingDiscord => "Testing.Step.Discord",
        TestStep.CheckingRoblox => "Testing.Step.Roblox",
        TestStep.CheckingSpeed => "Testing.Step.Speed",
        _ => "Testing.Step.Restoring",
    }];
}
