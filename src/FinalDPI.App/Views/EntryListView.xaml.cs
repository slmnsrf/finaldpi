using System.Windows;
using System.Windows.Controls;

namespace FinalDPI.App.Views;

/// <summary>An editable list (Sitelerim, Otomatik eklenenler, Asla dokunma) with its optional search field.</summary>
public partial class EntryListView : UserControl
{
    public static readonly DependencyProperty SearchNameProperty = DependencyProperty.Register(
        nameof(SearchName), typeof(string), typeof(EntryListView), new PropertyMetadata(""));

    public static readonly DependencyProperty ListNameProperty = DependencyProperty.Register(
        nameof(ListName), typeof(string), typeof(EntryListView), new PropertyMetadata(""));

    public static readonly DependencyProperty HideSearchProperty = DependencyProperty.Register(
        nameof(HideSearch), typeof(bool), typeof(EntryListView), new PropertyMetadata(false, (d, e) =>
        {
            var view = (EntryListView)d;
            if ((bool)e.NewValue) view.SearchHost.Visibility = Visibility.Collapsed;
        }));

    public EntryListView() => InitializeComponent();

    /// <summary>The sheet places this list's search field itself (directly under the heading, above the add field).</summary>
    public bool HideSearch
    {
        get => (bool)GetValue(HideSearchProperty);
        set => SetValue(HideSearchProperty, value);
    }

    /// <summary>"Sitelerim listesinde ara" etc. (review #11).</summary>
    public string SearchName
    {
        get => (string)GetValue(SearchNameProperty);
        set => SetValue(SearchNameProperty, value);
    }

    public string ListName
    {
        get => (string)GetValue(ListNameProperty);
        set => SetValue(ListNameProperty, value);
    }

    /// <summary>After a removal, focus the remove button of the row now at <paramref name="index"/> (or the last row).</summary>
    public bool FocusRow(int index)
    {
        Rows.UpdateLayout();
        var count = Rows.Items.Count;
        if (count == 0) return false;
        var container = Rows.ItemContainerGenerator.ContainerFromIndex(Math.Clamp(index, 0, count - 1)) as DependencyObject;
        if (container is null) return false;
        var button = Tree.FindDescendant<Button>(container, b => b.Style == (Style)FindResource("IconButton"));
        return Tree.TryFocus(button);
    }

    public void FocusFirst() => _ = Tree.TryFocus(Tree.FindDescendant<Button>(Rows)) || Tree.TryFocus(SearchBox);
}
