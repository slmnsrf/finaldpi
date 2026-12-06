using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FinalDPI.App.Views;

/// <summary>An icon glyph (Segoe Fluent Icons). Decorative: no automation peer, so screen readers never speak it.</summary>
public sealed class Glyph : TextBlock
{
    protected override AutomationPeer? OnCreateAutomationPeer() => null;
}

/// <summary>Text that screen readers skip (a field's placeholder: the field already carries the name).</summary>
public sealed class SilentText : TextBlock
{
    protected override AutomationPeer? OnCreateAutomationPeer() => null;
}

/// <summary>Corner radius for a row's hover fill so it follows the group's rounded corners (first/last row).</summary>
public static class Corners
{
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.RegisterAttached(
        "Radius", typeof(CornerRadius), typeof(Corners), new FrameworkPropertyMetadata(new CornerRadius(0)));

    public static CornerRadius GetRadius(DependencyObject o) => (CornerRadius)o.GetValue(RadiusProperty);

    public static void SetRadius(DependencyObject o, CornerRadius v) => o.SetValue(RadiusProperty, v);
}

/// <summary>
/// Live region: when the TextBlock's text changes it is announced politely, without moving keyboard focus
/// (Astra review #2, #6).
/// </summary>
public static class LiveRegion
{
    public static readonly DependencyProperty IsLiveProperty = DependencyProperty.RegisterAttached(
        "IsLive", typeof(bool), typeof(LiveRegion), new PropertyMetadata(false, OnIsLiveChanged));

    private static readonly DependencyPropertyDescriptor TextDescriptor =
        DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));

    public static bool GetIsLive(DependencyObject o) => (bool)o.GetValue(IsLiveProperty);

    public static void SetIsLive(DependencyObject o, bool v) => o.SetValue(IsLiveProperty, v);

    private static void OnIsLiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock tb) return;
        if ((bool)e.NewValue)
        {
            AutomationProperties.SetLiveSetting(tb, AutomationLiveSetting.Polite);
            TextDescriptor.AddValueChanged(tb, OnTextChanged);
        }
        else
        {
            TextDescriptor.RemoveValueChanged(tb, OnTextChanged);
        }
    }

    private static void OnTextChanged(object? sender, EventArgs e)
    {
        if (sender is not TextBlock tb || string.IsNullOrEmpty(tb.Text)) return;
        var peer = UIElementAutomationPeer.FromElement(tb) ?? UIElementAutomationPeer.CreatePeerForElement(tb);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}

/// <summary>
/// A non-interactive item with one spoken name ("Discord, tamamlandı"): its visual children (glyph, label) are hidden
/// from UI Automation so the row is read once, by its name.
/// </summary>
public sealed class NamedItem : ContentControl
{
    static NamedItem()
    {
        FocusableProperty.OverrideMetadata(typeof(NamedItem), new FrameworkPropertyMetadata(false));
        IsTabStopProperty.OverrideMetadata(typeof(NamedItem), new FrameworkPropertyMetadata(false));
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(NamedItem owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;

        protected override string GetClassNameCore() => nameof(NamedItem);

        protected override List<AutomationPeer>? GetChildrenCore() => null;

        protected override bool IsContentElementCore() => true;

        protected override bool IsControlElementCore() => true;
    }
}

/// <summary>
/// A list row: content (host + date) on the left, actions on the right. When the content does not fit on one line
/// next to the actions, the actions move under it with an 8 DIP gap (Astra review #10).
/// First child = content, second child = actions.
/// </summary>
public sealed class ActionRowPanel : Panel
{
    private const double Gap = 8;
    private bool _stacked;

    protected override Size MeasureOverride(Size available)
    {
        if (InternalChildren.Count < 2) return MeasureSingle(available);
        var content = InternalChildren[0];
        var actions = InternalChildren[1];
        actions.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var natural = content.DesiredSize.Width;
        var width = double.IsInfinity(available.Width) ? natural + Gap + actions.DesiredSize.Width : available.Width;
        _stacked = natural + Gap + actions.DesiredSize.Width > width + 0.5;
        if (_stacked)
        {
            content.Measure(new Size(width, double.PositiveInfinity));
            return new Size(width, content.DesiredSize.Height + Gap + actions.DesiredSize.Height);
        }

        content.Measure(new Size(Math.Max(0, width - Gap - actions.DesiredSize.Width), double.PositiveInfinity));
        return new Size(width, Math.Max(content.DesiredSize.Height, actions.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size final)
    {
        if (InternalChildren.Count < 2)
        {
            foreach (UIElement c in InternalChildren) c.Arrange(new Rect(final));
            return final;
        }

        var content = InternalChildren[0];
        var actions = InternalChildren[1];
        if (_stacked)
        {
            content.Arrange(new Rect(0, 0, final.Width, content.DesiredSize.Height));
            actions.Arrange(new Rect(0, content.DesiredSize.Height + Gap, actions.DesiredSize.Width, actions.DesiredSize.Height));
        }
        else
        {
            var aw = actions.DesiredSize.Width;
            content.Arrange(new Rect(0, (final.Height - content.DesiredSize.Height) / 2, Math.Max(0, final.Width - aw - Gap), content.DesiredSize.Height));
            actions.Arrange(new Rect(final.Width - aw, (final.Height - actions.DesiredSize.Height) / 2, aw, actions.DesiredSize.Height));
        }

        return final;
    }

    private Size MeasureSingle(Size available)
    {
        var size = default(Size);
        foreach (UIElement c in InternalChildren)
        {
            c.Measure(available);
            size = new Size(Math.Max(size.Width, c.DesiredSize.Width), Math.Max(size.Height, c.DesiredSize.Height));
        }

        return size;
    }
}

/// <summary>Small visual-tree helpers for the views.</summary>
public static class Tree
{
    public static T? FindDescendant<T>(DependencyObject root, Func<T, bool>? match = null)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t && (match is null || match(t))) return t;
            var found = FindDescendant(child, match);
            if (found is not null) return found;
        }

        return null;
    }

    /// <summary>Focuses <paramref name="element"/> if it can take keyboard focus; returns whether it did.</summary>
    public static bool TryFocus(IInputElement? element) =>
        element is UIElement { IsVisible: true, Focusable: true, IsEnabled: true } ui && ui.Focus();
}
