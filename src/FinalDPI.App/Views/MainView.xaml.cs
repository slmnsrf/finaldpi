using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FinalDPI.App.ViewModels;

namespace FinalDPI.App.Views;

/// <summary>The main screen. Thin: fades on state change and keeps keyboard focus sensible.</summary>
public partial class MainView : UserControl
{
    private ShellViewModel? _vm;
    private ScreenKind _kind = ScreenKind.Blank;

    public MainView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as ShellViewModel);
    }

    /// <summary>The first sensible tab stop: primary key, İptal, Siteler.</summary>
    public void FocusFirst()
    {
        if (_vm?.Screen.IsVoicePrompt == true)
        {
            FocusHeadline();
            return;
        }

        _ = Tree.TryFocus(Primary) || Tree.TryFocus(Cancel) || Tree.TryFocus(SitesButton);
    }

    private void Attach(ShellViewModel? vm)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmChanged;
            _vm.VoicePromptShown -= OnVoicePrompt;
        }

        _vm = vm;
        if (vm is null) return;
        vm.PropertyChanged += OnVmChanged;
        vm.VoicePromptShown += OnVoicePrompt;
        _kind = vm.Screen.Kind;
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ShellViewModel.Screen) || _vm is null) return;
        var kind = _vm.Screen.Kind;
        if (kind == _kind) return;
        _kind = kind;
        Headline.Focusable = kind == ScreenKind.VoicePrompt;
        Motion.FadeIn(Root);

        // Keep focus inside the window when the focused control disappeared with the old state.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsVisible || _vm?.HasSheet == true) return;
            if (Keyboard.FocusedElement is UIElement { IsVisible: true } focused && IsAncestorOf(focused as DependencyObject ?? this)) return;
            if (Window.GetWindow(this)?.IsActive == true) FocusFirst();
        });
    }

    private void OnVoicePrompt(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusHeadline);

    /// <summary>The voice question's heading takes initial focus (review #5).</summary>
    private void FocusHeadline()
    {
        Headline.Focusable = true;
        KeyboardNavigation.SetIsTabStop(Headline, true);
        Headline.Focus();
    }
}
