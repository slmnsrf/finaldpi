using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FinalDPI.App.Views;

/// <summary>
/// The only motion in the app (tokens §8): 150 ms sheet open/close and state cross-fade. Honors reduced motion
/// (<see cref="SystemParameters.ClientAreaAnimation"/> false → no translation, state changes instant).
/// </summary>
public static class Motion
{
    public static readonly Duration Standard = new(TimeSpan.FromMilliseconds(150));

    /// <summary>Forced off for screenshots so images are deterministic.</summary>
    public static bool Disabled { get; set; }

    public static bool Reduced => Disabled || !SystemParameters.ClientAreaAnimation;

    /// <summary>State change on the main screen: content fades in; the footer does not move.</summary>
    public static void FadeIn(UIElement element)
    {
        if (Reduced)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1;
            return;
        }

        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, Standard) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
    }

    /// <summary>Sheet in/out: opacity plus a 16 DIP upward slide (no slide under reduced motion).</summary>
    public static void Sheet(FrameworkElement sheet, bool open, Action? completed = null)
    {
        if (sheet.RenderTransform is not TranslateTransform t)
        {
            t = new TranslateTransform();
            sheet.RenderTransform = t;
        }

        if (Disabled)
        {
            sheet.BeginAnimation(UIElement.OpacityProperty, null);
            t.BeginAnimation(TranslateTransform.YProperty, null);
            sheet.Opacity = open ? 1 : 0;
            t.Y = 0;
            completed?.Invoke();
            return;
        }

        var ease = new QuadraticEase { EasingMode = open ? EasingMode.EaseOut : EasingMode.EaseIn };
        var fade = new DoubleAnimation(open ? 0 : 1, open ? 1 : 0, Standard) { EasingFunction = ease };
        if (completed is not null) fade.Completed += (_, _) => completed();
        sheet.BeginAnimation(UIElement.OpacityProperty, fade);
        if (Reduced)
        {
            t.BeginAnimation(TranslateTransform.YProperty, null);
            t.Y = 0;
        }
        else
        {
            t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(open ? 16 : 0, open ? 0 : 16, Standard) { EasingFunction = ease });
        }
    }

    /// <summary>Opposite fade for the content under a sheet, so the two cross-fade (works over Mica).</summary>
    /// <remarks>Hidden once faded out, so screen readers do not read the content under a sheet.</remarks>
    public static void Under(UIElement element, bool visible)
    {
        if (visible) element.Visibility = Visibility.Visible;
        if (Disabled)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = visible ? 1 : 0;
            if (!visible) element.Visibility = Visibility.Hidden;
            return;
        }

        var fade = new DoubleAnimation(visible ? 1 : 0, Standard);
        if (!visible)
        {
            fade.Completed += (_, _) =>
            {
                if (element.Opacity == 0) element.Visibility = Visibility.Hidden;
            };
        }

        element.BeginAnimation(UIElement.OpacityProperty, fade);
    }
}
