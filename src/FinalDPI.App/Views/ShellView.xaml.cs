using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FinalDPI.App.ViewModels;

namespace FinalDPI.App.Views;

/// <summary>
/// Title bar, content (main state + sheets) and the persistent footer. Opens/closes sheets with the 150 ms motion,
/// returns focus to the exact opener (A7, review #8) and closes sheets on Esc.
/// </summary>
public partial class ShellView : UserControl
{
    private ShellViewModel? _vm;
    private Sheet _current = Sheet.None;
    private IInputElement? _opener;

    public ShellView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as ShellViewModel);
        KeyDown += OnKeyDown;
    }

    public MainView MainView => Main;

    public SitesSheet SitesSheet => Sites;

    public DetailsSheet DetailsSheet => Details;

    public AboutSheet AboutSheet => About;

    /// <summary>The scroll viewer of the open sheet, or null (screenshots measure full sheet length with it).</summary>
    public ScrollViewer? ActiveScroller => _current switch
    {
        Sheet.Sites => Sites.Scroller,
        Sheet.Details => Details.Scroller,
        Sheet.About => About.Scroller,
        _ => null,
    };

    public void FocusFirst()
    {
        switch (_current)
        {
            case Sheet.Sites:
                Sites.FocusFirst();
                break;
            case Sheet.Details:
                Details.FocusFirst();
                break;
            case Sheet.About:
                About.FocusFirst();
                break;
            default:
                Main.FocusFirst();
                break;
        }
    }

    private void Attach(ShellViewModel? vm)
    {
        if (_vm is not null) _vm.PropertyChanged -= OnVmChanged;
        _vm = vm;
        if (vm is null) return;
        vm.PropertyChanged += OnVmChanged;
        Switch(vm.ActiveSheet);
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.ActiveSheet) && _vm is not null) Switch(_vm.ActiveSheet);
    }

    private FrameworkElement? SheetFor(Sheet s) => s switch
    {
        Sheet.Sites => Sites,
        Sheet.Details => Details,
        Sheet.About => About,
        _ => null,
    };

    private void Switch(Sheet next)
    {
        if (next == _current) return;
        var previous = _current;
        var from = SheetFor(previous);
        var to = SheetFor(next);
        _current = next;

        if (previous == Sheet.None && Keyboard.FocusedElement is DependencyObject d && IsAncestorOf(d)) _opener = Keyboard.FocusedElement;

        if (from is not null)
        {
            Motion.Sheet(from, open: false, () =>
            {
                if (_current != previous) from.Visibility = Visibility.Collapsed;
            });
            from.IsHitTestVisible = false;
        }

        if (to is not null)
        {
            to.Visibility = Visibility.Visible;
            to.IsHitTestVisible = true;
            Motion.Sheet(to, open: true);
            if (previous == Sheet.None)
            {
                Motion.Under(Main, visible: false);
                Main.IsHitTestVisible = false;
                KeyboardNavigation.SetTabNavigation(Main, KeyboardNavigationMode.None);
                Main.Focusable = false;
            }

            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_current != next) return;
                if (previous == Sheet.About && next == Sheet.Details) Details.FocusAbout();
                else FocusFirst();
            });
        }
        else
        {
            Main.IsHitTestVisible = true;
            KeyboardNavigation.SetTabNavigation(Main, KeyboardNavigationMode.Continue);
            Motion.Under(Main, visible: true);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_current != Sheet.None) return;
                if (!Tree.TryFocus(_opener)) Main.FocusFirst();
                _opener = null;
            });
        }

        // Content under a sheet must not be reachable with Tab.
        Main.SetValue(KeyboardNavigation.IsTabStopProperty, false);
        foreach (var s in new FrameworkElement[] { Sites, Details, About })
        {
            KeyboardNavigation.SetTabNavigation(s, s == to ? KeyboardNavigationMode.Continue : KeyboardNavigationMode.None);
        }

        KeyboardNavigation.SetTabNavigation(Main, to is null ? KeyboardNavigationMode.Continue : KeyboardNavigationMode.None);
    }

    /// <summary>Esc closes the sheet (ComboBox drop-downs handle their own Esc first).</summary>
    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.Handled || _vm is null || !_vm.HasSheet) return;
        _vm.CloseSheetCommand.Execute(null);
        e.Handled = true;
    }
}
