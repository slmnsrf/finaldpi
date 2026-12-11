using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using FinalDPI.App.Localization;
using FinalDPI.App.ViewModels;
using H.NotifyIcon;
using Microsoft.Win32;

namespace FinalDPI.App.Services;

/// <summary>
/// Tray icon (A8, review #13, #14): badge per state, mark in the taskbar's ink (SystemUsesLightTheme, independent of
/// the window theme), tooltip "FinalDPI — state", menu with the same commands as the window.
/// </summary>
public sealed class TrayController : IDisposable
{
    private const int SmCxSmIcon = 49;

    private readonly ShellViewModel _vm;
    private readonly TaskbarIcon _icon;
    private string? _iconKey;

    public TrayController(ShellViewModel vm)
    {
        _vm = vm;
        _icon = new TaskbarIcon
        {
            NoLeftClickDelay = true,
            LeftClickCommand = vm.OpenWindowCommand,
            ContextMenu = BuildMenu(vm),
        };
        _icon.ContextMenu.DataContext = vm;
        Update();
        _icon.ForceCreate(false);
        vm.PropertyChanged += OnVmChanged;
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
    }

    /// <summary>The tray menu (also rendered by <c>--screenshots</c>). Items bind to <paramref name="vm"/>.</summary>
    public static ContextMenu BuildMenu(ShellViewModel vm)
    {
        var menu = new ContextMenu { DataContext = vm };
        menu.SetResourceReference(FrameworkElement.StyleProperty, "TrayMenu");
        foreach (var item in BuildItems(vm)) menu.Items.Add(item);
        return menu;
    }

    /// <summary>Menu entries: status line, open, try another, pause/resume, on/off, hide icon (A8). No "exit": the service keeps running.</summary>
    public static IEnumerable<Control> BuildItems(ShellViewModel vm)
    {
        var status = new MenuItem { IsHitTestVisible = false, Focusable = false, FontSize = 12 };
        status.SetResourceReference(FrameworkElement.StyleProperty, "TrayItem");
        status.SetResourceReference(Control.ForegroundProperty, "Brush.TextSecondary");
        status.SetBinding(HeaderedItemsControl.HeaderProperty, new Binding(nameof(ShellViewModel.TrayStatus)) { Source = vm });
        status.Icon = BadgeGlyph(vm);
        yield return status;
        yield return Separator();
        yield return Item(vm, "Tray.Open", vm.OpenWindowCommand);
        var tryAnother = Item(vm, "Footer.TryAnother", vm.TryAnotherFromTrayCommand);
        tryAnother.SetBinding(UIElement.IsEnabledProperty, new Binding(nameof(ShellViewModel.FooterEnabled)) { Source = vm });
        yield return tryAnother;
        var pause = new MenuItem { Command = vm.TogglePauseCommand };
        pause.SetResourceReference(FrameworkElement.StyleProperty, "TrayItem");
        pause.SetBinding(HeaderedItemsControl.HeaderProperty, new MultiBinding
        {
            Converter = new PauseText(),
            Bindings = { new Binding(nameof(ShellViewModel.IsPaused)) { Source = vm }, new Binding("Item[]") { Source = Loc.Instance } },
        });
        pause.SetBinding(UIElement.IsEnabledProperty, new Binding(nameof(ShellViewModel.CanPause)) { Source = vm });
        yield return pause;
        var power = new MenuItem { Command = vm.TogglePowerCommand };
        power.SetResourceReference(FrameworkElement.StyleProperty, "TrayItem");
        power.SetBinding(HeaderedItemsControl.HeaderProperty, new MultiBinding
        {
            Converter = new PowerText(),
            Bindings = { new Binding(nameof(ShellViewModel.IsOn)) { Source = vm }, new Binding("Item[]") { Source = Loc.Instance } },
        });
        power.SetBinding(UIElement.IsEnabledProperty, new Binding($"{nameof(ShellViewModel.Screen)}.{nameof(MainScreen.ShowPower)}") { Source = vm });
        yield return power;
        yield return Separator();
        yield return Item(vm, "Tray.HideIcon", vm.HideTrayCommand);
    }

    public void Dispose()
    {
        _vm.PropertyChanged -= OnVmChanged;
        SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
        _icon.Dispose();
    }

    /// <summary>True when the taskbar is light (black ink), from HKCU Personalize\SystemUsesLightTheme.</summary>
    public static bool TaskbarIsLight()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("SystemUsesLightTheme") is int v && v == 1;
    }

    public static string IconName(TrayBadge badge, bool lightTaskbar) =>
        $"tray-{(lightTaskbar ? "light" : "dark")}-{badge.ToString().ToLowerInvariant()}.ico";

    private static MenuItem Item(ShellViewModel vm, string key, System.Windows.Input.ICommand command)
    {
        var item = new MenuItem { Command = command };
        item.SetResourceReference(FrameworkElement.StyleProperty, "TrayItem");
        item.SetBinding(HeaderedItemsControl.HeaderProperty, new Binding($"[{key}]") { Source = Loc.Instance });
        return item;
    }

    private static Separator Separator()
    {
        var s = new Separator();
        s.SetResourceReference(FrameworkElement.StyleProperty, "TraySeparator");
        return s;
    }

    private static FrameworkElement BadgeGlyph(ShellViewModel vm)
    {
        var host = new ContentControl { Width = 8, Height = 8, Focusable = false };
        void Set()
        {
            Shape shape = vm.TrayBadge switch
            {
                TrayBadge.Warn => new System.Windows.Shapes.Path { Data = Geometry.Parse("M4,0 L8,8 L0,8 Z") },
                TrayBadge.Error => new Rectangle { Width = 7, Height = 7 },
                TrayBadge.Ok => new Ellipse { Width = 8, Height = 8 },
                _ => new Ellipse { Width = 8, Height = 8, StrokeThickness = 1.5 },
            };
            var brush = vm.TrayBadge switch
            {
                TrayBadge.Warn => "Brush.StatusWarn",
                TrayBadge.Error => "Brush.StatusError",
                TrayBadge.Ok => "Brush.StatusOk",
                _ => "Brush.TextSecondary",
            };
            shape.SetResourceReference(vm.TrayBadge == TrayBadge.Plain ? Shape.StrokeProperty : Shape.FillProperty, brush);
            host.Content = shape;
        }

        Set();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ShellViewModel.Screen) or nameof(ShellViewModel.TrayBadge)) Set();
        };
        return host;
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.Screen) or nameof(ShellViewModel.TrayIconVisible) or nameof(ShellViewModel.TrayTooltip)) Update();
    }

    private void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
            _icon.Dispatcher.BeginInvoke(Update);
    }

    private void Update()
    {
        _icon.ToolTipText = _vm.TrayTooltip;
        _icon.Visibility = _vm.TrayIconVisible ? Visibility.Visible : Visibility.Collapsed;
        var name = IconName(_vm.TrayBadge, TaskbarIsLight());
        if (name == _iconKey) return;
        _iconKey = name;
        var info = Application.GetResourceStream(new Uri($"pack://application:,,,/FinalDPI;component/Assets/{name}"));
        if (info is null) return;
        using var stream = info.Stream;
        var size = Math.Max(16, GetSystemMetrics(SmCxSmIcon));
        var old = _icon.Icon;
        _icon.Icon = new System.Drawing.Icon(stream, size, size);
        old?.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private sealed class PowerText : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
            Loc.Instance[values.Length > 0 && values[0] is false ? "Tray.TurnOn" : "Tray.TurnOff"];

        public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
    }

    private sealed class PauseText : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
            Loc.Instance[values.Length > 0 && values[0] is true ? "Tray.Resume" : "Tray.Pause"];

        public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
    }
}
