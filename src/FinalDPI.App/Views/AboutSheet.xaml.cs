using System.Windows.Controls;

namespace FinalDPI.App.Views;

/// <summary>Hakkında ve lisanslar.</summary>
public partial class AboutSheet : UserControl
{
    public AboutSheet() => InitializeComponent();

    public ScrollViewer Scroller => Scroll;

    public void FocusFirst()
    {
        Scroll.ScrollToTop();
        Done.Focus();
    }
}
