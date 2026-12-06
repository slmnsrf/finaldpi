using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using FinalDPI.App.ViewModels;

namespace FinalDPI.App.Views;

/// <summary>Siteler sheet. Thin: keyboard focus after removals and on open.</summary>
public partial class SitesSheet : UserControl
{
    private SitesViewModel? _vm;

    public SitesSheet()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null) _vm.RowRemoved -= OnRowRemoved;
            _vm = (DataContext as ShellViewModel)?.Sites;
            if (_vm is not null) _vm.RowRemoved += OnRowRemoved;
        };
    }

    public ScrollViewer Scroller => Scroll;

    /// <summary>On open: top of the sheet, first group switch.</summary>
    public void FocusFirst()
    {
        Scroll.ScrollToTop();
        var first = Tree.FindDescendant<ToggleButton>(this);
        if (!Tree.TryFocus(first)) Done.Focus();
    }

    private void OnRowRemoved(object? sender, (ListKind List, int Index) e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var (list, field) = e.List switch
            {
                ListKind.AutoAdded => (AutoList, (UIElement)AutoSwitch),
                ListKind.Whitelist => (WhitelistList, WhitelistField),
                _ => (MineList, MineField),
            };
            if (!list.FocusRow(e.Index))
            {
                if (field is AddFieldView f) f.FocusInput();
                else field.Focus();
            }
        });
}
