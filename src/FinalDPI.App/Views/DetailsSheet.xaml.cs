using System.Windows.Controls;

namespace FinalDPI.App.Views;

/// <summary>Ayrıntılar sheet.</summary>
public partial class DetailsSheet : UserControl
{
    public DetailsSheet() => InitializeComponent();

    public ScrollViewer Scroller => Scroll;

    public void FocusFirst()
    {
        Scroll.ScrollToTop();
        var combo = Tree.FindDescendant<ComboBox>(this);
        if (!Tree.TryFocus(combo)) Done.Focus();
    }

    /// <summary>Back from "Hakkında ve lisanslar": focus returns to its row.</summary>
    public void FocusAbout() => AboutButton.Focus();
}
