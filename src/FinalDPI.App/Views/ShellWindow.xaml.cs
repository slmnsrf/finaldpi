using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using FinalDPI.App.Theme;
using FinalDPI.App.ViewModels;
using Microsoft.Win32;

namespace FinalDPI.App.Views;

/// <summary>
/// The 380 × 560 DIP window (tokens §2): custom title bar, Mica when available, closes to the tray, grows with Windows
/// text size up to the work area (review #4).
/// </summary>
public partial class ShellWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmsbtMainWindow = 2;
    private const int DwmsbtNone = 1;
    private const int DwmwcpRound = 2;

    private bool _mica;

    public ShellWindow(ShellViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.ShowWindowRequested += (_, _) => ShowAndActivate();
        ThemeManager.Changed += ApplyBackdrop;
        TextScale.Changed += FitToTextScale;
        SourceInitialized += (_, _) =>
        {
            ApplyBackdrop();
            FitToTextScale();
        };
        Loaded += (_, _) => Shell.FocusFirst();
    }

    /// <summary>Set by the app when it really exits, so Close stops hiding to the tray.</summary>
    public bool AllowClose { get; set; }

    public ShellView ShellView => Shell;

    /// <summary>Brings the window back from the tray, minimised or behind other windows.</summary>
    public void ShowAndActivate()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Close hides to the tray; the service keeps running (tokens §2).
        if (!AllowClose)
        {
            e.Cancel = true;
            Hide();
        }

        base.OnClosing(e);
    }

    private void OnMinimize(object sender, ExecutedRoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void OnClose(object sender, ExecutedRoutedEventArgs e) => Close();

    /// <summary>Window size follows Windows text size (tokens §2, A7), capped by the work area; content scrolls beyond.</summary>
    private void FitToTextScale()
    {
        var f = TextScale.Factor;
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Math.Round(380 * Math.Min(f, 1.6)), area.Width);
        Height = Math.Min(Math.Round(560 * f), area.Height);
        if (Top + Height > area.Bottom) Top = Math.Max(area.Top, area.Bottom - Height);
        if (Left + Width > area.Right) Left = Math.Max(area.Left, area.Right - Width);
    }

    private void ApplyBackdrop()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var dark = ThemeManager.IsDark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        var corner = DwmwcpRound;
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));

        var want = MicaAvailable();
        var chrome = WindowChrome.GetWindowChrome(this);
        var source = HwndSource.FromHwnd(hwnd);
        if (want)
        {
            var type = DwmsbtMainWindow;
            want = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref type, sizeof(int)) == 0;
        }

        if (want)
        {
            chrome.GlassFrameThickness = new Thickness(-1);

            // With the frame extended DWM would draw its own caption buttons over ours; without WS_SYSMENU it does not.
            // Alt+F4 and the taskbar's "Close window" still work.
            SetWindowLongPtr(hwnd, GwlStyle, (IntPtr)((long)GetWindowLongPtr(hwnd, GwlStyle) & ~WsSysMenu));
            if (source?.CompositionTarget is not null) source.CompositionTarget.BackgroundColor = Colors.Transparent;
            Background = Brushes.Transparent;
            Shell.Background = Brushes.Transparent;
        }
        else
        {
            if (_mica)
            {
                var none = DwmsbtNone;
                _ = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref none, sizeof(int));
            }

            chrome.GlassFrameThickness = new Thickness(0);
            SetResourceReference(BackgroundProperty, "Brush.Surface");
            Shell.SetResourceReference(BackgroundProperty, "Brush.Surface");
        }

        _mica = want;
    }

    /// <summary>Mica on Windows 11 22H2+ with transparency effects on, never in High Contrast.</summary>
    private static bool MicaAvailable()
    {
        if (SystemParameters.HighContrast || Environment.OSVersion.Version.Build < 22621) return false;
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("EnableTransparency") is not int t || t != 0;
    }

    private const int GwlStyle = -16;
    private const long WsSysMenu = 0x00080000L;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
