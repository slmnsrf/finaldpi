using System.Runtime.InteropServices;
using System.Windows;

namespace FinalDPI.App.Theme;

/// <summary>
/// Windows "Text size" (Accessibility → Text size). WPF does not apply it by itself, so the type ramp is scaled here
/// and the window grows with it (A7, review #4).
/// </summary>
public static class TextScale
{
    private static readonly (string Key, double Base)[] Sizes =
    [
        ("Size.Display", 28), ("Line.Display", 34), ("Size.Title", 17), ("Line.Title", 22),
        ("Size.Body", 14), ("Line.Body", 20), ("Size.Caption", 12), ("Line.Caption", 16),
        ("Size.Icon", 16), ("Size.IconSmall", 12),
    ];

    private static Windows.UI.ViewManagement.UISettings? _settings;
    private static double? _override;

    public static double Factor { get; private set; } = 1.0;

    public static event Action? Changed;

    /// <param name="overrideFactor">Fixed factor (screenshots, <c>--text-scale</c>); null follows Windows.</param>
    public static void Initialize(Application app, double? overrideFactor = null)
    {
        _override = overrideFactor;
        if (_override is null)
        {
            try
            {
                _settings = new Windows.UI.ViewManagement.UISettings();
                _settings.TextScaleFactorChanged += (_, _) => app.Dispatcher.BeginInvoke(() => Apply(app, Read()));
            }
            catch (Exception ex) when (ex is COMException or TypeLoadException or PlatformNotSupportedException)
            {
                _settings = null;
            }
        }

        Apply(app, Read());
    }

    public static void Apply(Application app, double factor)
    {
        Factor = Math.Clamp(factor, 1.0, 2.25);
        foreach (var (key, size) in Sizes) app.Resources[key] = Math.Round(size * Factor);
        Changed?.Invoke();
    }

    private static double Read()
    {
        if (_override is { } o) return o;
        try
        {
            return _settings?.TextScaleFactor ?? 1.0;
        }
        catch (COMException)
        {
            return 1.0;
        }
    }
}
