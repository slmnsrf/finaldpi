using System.Windows;
using Microsoft.Win32;

namespace FinalDPI.App.Theme;

/// <summary>Follows the Windows app theme (light/dark) and swaps the colour dictionary live.</summary>
public static class ThemeManager
{
    private static readonly Uri LightUri = new("pack://application:,,,/FinalDPI;component/Theme/Light.xaml");
    private static readonly Uri DarkUri = new("pack://application:,,,/FinalDPI;component/Theme/Dark.xaml");
    private static readonly Uri HighContrastUri = new("pack://application:,,,/FinalDPI;component/Theme/HighContrast.xaml");
    private static bool _highContrast;
    private static ResourceDictionary? _current;

    public static bool IsDark { get; private set; }

    public static event Action? Changed;

    public static void Initialize(Application app)
    {
        Apply(app, ReadIsDark());
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle or UserPreferenceCategory.Accessibility)
                app.Dispatcher.Invoke(() => Apply(app, ReadIsDark()));
        };
    }

    public static void Apply(Application app, bool dark)
    {
        var hc = SystemParameters.HighContrast;
        if (_current is not null && dark == IsDark && hc == _highContrast) return;
        var dict = new ResourceDictionary { Source = hc ? HighContrastUri : dark ? DarkUri : LightUri };
        _highContrast = hc;
        if (_current is not null) app.Resources.MergedDictionaries.Remove(_current);
        app.Resources.MergedDictionaries.Insert(0, dict);
        _current = dict;
        IsDark = dark;
        Changed?.Invoke();
    }

    private static bool ReadIsDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
    }
}
