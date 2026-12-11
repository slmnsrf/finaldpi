using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FinalDPI.App.Localization;
using FinalDPI.App.Theme;
using FinalDPI.App.ViewModels;
using FinalDPI.App.Views;
using FinalDPI.Core.Ipc;

namespace FinalDPI.App.Services;

/// <summary>
/// <c>--screenshots &lt;dir&gt;</c>: renders every state and sheet with <see cref="DemoClient"/> (no pipe, no network) in
/// light and dark at 1.0, 1.5 and 2.0 scale to PNG via RenderTargetBitmap, plus contact sheets for review.
/// </summary>
public static class Screenshots
{
    private static readonly double[] Scales = [1.0, 1.5, 2.0];

    private sealed record Shot(string Name, Action<ShellViewModel, DemoClient> Setup, bool Tall = false, double TextScale = 1.0);

    public static async Task RunAsync(Application app, string dir, string language)
    {
        Directory.CreateDirectory(dir);
        Motion.Disabled = true;
        Loc.Instance.SetLanguage(language);
        var today = DateTimeOffset.Now;
        var fixedNow = new DateTimeOffset(2026, 12, 6, 14, 20, 0, today.Offset);
        var demo = new DemoClient(interactive: false) { Now = () => fixedNow, Speed = 0 };
        var vm = new ShellViewModel(demo, demo, new DemoDesktop(), new ShellOptions
        {
            Grace = TimeSpan.Zero,
            ServicePoll = TimeSpan.Zero,
            Delay = _ => new TaskCompletionSource().Task, // "Uygulandı" stays on screen
            DescribeArgs = PresetText.Describe,
            Methods = PresetText.Methods,
        });
        demo.Start();
        var view = new ShellView { DataContext = vm };
        var host = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Left = -30000,
            Top = -30000,
            Width = 380,
            Height = 560,
            Content = view,
        };
        host.Show();

        var shots = BuildShots();
        var contact = new Dictionary<string, List<(string Name, BitmapSource Image)>>();
        foreach (var dark in new[] { false, true })
        {
            ThemeManager.Apply(app, dark);
            var theme = dark ? "dark" : "light";
            foreach (var shot in shots)
            {
                TextScale.Apply(app, shot.TextScale);
                vm.ActiveSheet = Sheet.None;
                await Pump();
                shot.Setup(vm, demo);
                await Pump();
                var width = 380 * Math.Min(shot.TextScale, 1.6);
                var height = 560 * shot.TextScale;
                Layout(host, view, width, height);
                if (shot.Tall && view.ActiveScroller is { } scroller)
                {
                    height += Math.Max(0, scroller.ExtentHeight - scroller.ViewportHeight);
                    Layout(host, view, width, height);
                }
                else if (shot.Tall)
                {
                    var main = Tree.FindDescendant<ScrollViewer>(view.MainView);
                    if (main is not null) height += Math.Max(0, main.ExtentHeight - main.ViewportHeight);
                    Layout(host, view, width, height);
                }

                await Pump();
                foreach (var scale in shot.TextScale == 1.0 ? Scales : [1.0])
                {
                    var bmp = Render(view, width, height, scale);
                    var name = $"{shot.Name}-{theme}@{scale.ToString("0.0", CultureInfo.InvariantCulture)}x.png";
                    Save(bmp, Path.Combine(dir, name));
                    var key = $"{theme}@{scale.ToString("0.0", CultureInfo.InvariantCulture)}x";
                    if (!contact.TryGetValue(key, out var list)) contact[key] = list = [];
                    list.Add((shot.Name, bmp));
                }
            }

            TextScale.Apply(app, 1.0);
            foreach (var scale in Scales)
            {
                var tray = RenderTray(vm, demo, dark, scale);
                var key = $"{theme}@{scale.ToString("0.0", CultureInfo.InvariantCulture)}x";
                Save(tray, Path.Combine(dir, $"40-tray-menu-{key}.png"));
                contact[key].Add(("40-tray-menu", tray));
            }
        }

        host.Close();
        // One overview per theme at 1.0 for review; the per-scale PNGs are the reference.
        foreach (var (key, list) in contact.Where(c => c.Key.EndsWith("@1.0x", StringComparison.Ordinal)))
        {
            Save(ContactSheet(list, 1.0), Path.Combine(dir, $"_contact-{key}.png"));
        }
    }

    private static List<Shot> BuildShots()
    {
        static Action<ShellViewModel, DemoClient> S(DemoScenario s) => (_, d) => d.Apply(s);
        return
        [
            new("01-first-run", S(DemoScenario.FirstRun)),
            new("02-testing", S(DemoScenario.Testing)),
            new("03-testing-restoring", S(DemoScenario.TestingRestoring)),
            new("04-working", S(DemoScenario.Working)),
            new("05-working-voice-row", S(DemoScenario.WorkingVoiceUnchecked)),
            new("06-voice-prompt", (vm, d) =>
            {
                d.Apply(DemoScenario.WorkingVoiceUnchecked);
                vm.CheckVoiceCommand.Execute(null);
            }),
            new("07-voice-searching", (vm, d) =>
            {
                d.Apply(DemoScenario.WorkingVoiceUnchecked);
                vm.VoiceNoCommand.Execute(null);
                d.RaiseProgress(new TestProgressEvent(TestStep.CheckingDiscord, new TestChecklist(null, null, null), 5, 12));
            }),
            new("08-voice-trial", S(DemoScenario.VoiceTrial)),
            new("09-partial", S(DemoScenario.Partial)),
            new("10-nothing-to-fix", S(DemoScenario.NothingToFix)),
            new("11-paused", S(DemoScenario.Paused)),
            new("11b-off", S(DemoScenario.Off)),
            new("12-exhausted", S(DemoScenario.Exhausted)),
            new("13-failed", S(DemoScenario.Failed)),
            new("14-offline", S(DemoScenario.Offline)),
            new("15-offline-queued", S(DemoScenario.OfflineQueued)),
            new("16-service-unknown", S(DemoScenario.ServiceUnknown)),
            new("17-service-stopped", S(DemoScenario.ServiceStopped)),
            new("18-other-tool", S(DemoScenario.OtherToolRunning)),
            new("19-restart-required", S(DemoScenario.RestartRequired)),
            new("20-resolver-failed", S(DemoScenario.ResolverFailed)),
            new("21-engine-failed", S(DemoScenario.EngineFailed)),
            new("21b-system-dns-broken", S(DemoScenario.SystemDnsBroken)),
            new("22-sites", (vm, d) =>
            {
                d.Apply(DemoScenario.Working);
                vm.OpenSitesCommand.Execute(null);
            }),
            new("23-sites-paste", PasteMixed),
            new("24-sites-paste-full", PasteMixed, Tall: true),
            new("25-sites-autoadd-off-full", (vm, d) =>
            {
                d.Apply(DemoScenario.Working);
                d.SetAutoAddAsync(false).GetAwaiter().GetResult();
                vm.OpenSitesCommand.Execute(null);
            }, Tall: true),
            new("26-sites-long-full", (vm, d) =>
            {
                d.Apply(DemoScenario.Working, longLists: true);
                vm.OpenSitesCommand.Execute(null);
            }, Tall: true),
            new("27-sites-while-searching", (vm, d) =>
            {
                d.Apply(DemoScenario.Testing);
                vm.OpenSitesCommand.Execute(null);
            }),
            new("28-details", (vm, d) =>
            {
                d.Apply(DemoScenario.Working);
                vm.Details.AdvancedExpanded = false;
                vm.OpenDetailsCommand.Execute(null);
            }),
            new("28b-details-method-picked", (vm, d) =>
            {
                d.Apply(DemoScenario.Working);
                vm.Details.AdvancedExpanded = false;
                vm.OpenDetailsCommand.Execute(null);
                vm.Details.SelectedMethod = vm.Details.MethodOptions.LastOrDefault(); // the longest name in the catalog
            }),
            new("29-details-advanced-full", (vm, d) =>
            {
                d.Apply(DemoScenario.Working);
                d.RaiseOtherTools(["GoodbyeDPI"]);
                vm.Details.AdvancedExpanded = true;
                vm.OpenDetailsCommand.Execute(null);
            }, Tall: true),
            new("30-details-custom-dns", (vm, d) =>
            {
                d.Apply(DemoScenario.Working);
                vm.Details.AdvancedExpanded = false;
                vm.OpenDetailsCommand.Execute(null);
                vm.Details.SelectedDns = vm.Details.DnsOptions.First(o => o.Value == Core.Dns.DnsChoice.Custom);
                vm.Details.CustomDns = "1.1.1.";
                vm.Details.ApplyCustomDnsCommand.Execute(null);
            }),
            new("31-about", (vm, d) =>
            {
                d.Apply(DemoScenario.Working);
                vm.OpenDetailsCommand.Execute(null);
                vm.Details.OpenAboutCommand.Execute(null);
            }),
            new("50-text150-first-run", S(DemoScenario.FirstRun), TextScale: 1.5),
            new("51-text200-working-voice", S(DemoScenario.WorkingVoiceUnchecked), TextScale: 2.0),
            new("52-text200-sites", (vm, d) =>
            {
                d.Apply(DemoScenario.Working);
                vm.OpenSitesCommand.Execute(null);
            }, TextScale: 2.0),
            new("53-text200-details-advanced-full", (vm, d) =>
            {
                d.Apply(DemoScenario.Working);
                vm.Details.AdvancedExpanded = true;
                vm.OpenDetailsCommand.Execute(null);
            }, Tall: true, TextScale: 2.0),
        ];
    }

    private static void PasteMixed(ShellViewModel vm, DemoClient d)
    {
        d.Apply(DemoScenario.Working);
        vm.OpenSitesCommand.Execute(null);
        vm.Sites.MineField.PasteAsync("deviantart.com\nhttps://www.flickr.com/explore\nmedium.com\n185.199.108.153\nornek..com").GetAwaiter().GetResult();
        vm.Sites.OnListsApplied(new ListsAppliedEvent(long.MaxValue, ListsApplyState.Applied));
    }

    private static void Layout(Window host, FrameworkElement view, double width, double height)
    {
        host.Width = width;
        host.Height = height;
        view.Width = width;
        view.Height = height;
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
    }

    private static async Task Pump()
    {
        for (var i = 0; i < 3; i++) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    private static RenderTargetBitmap Render(FrameworkElement element, double width, double height, double scale)
    {
        var bmp = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle((Brush)Application.Current.Resources["Brush.Surface"], null, new Rect(0, 0, width, height));
            dc.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(0, 0, width, height));
        }

        bmp.Render(visual);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>The tray menu above a strip of taskbar, like the mockup (mark in the taskbar's ink).</summary>
    private static BitmapSource RenderTray(ShellViewModel vm, DemoClient demo, bool dark, double scale)
    {
        demo.Apply(DemoScenario.Working);
        vm.ActiveSheet = Sheet.None;
        var menu = new Border { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 16, 64) };
        var chrome = new Border { Width = 260, Padding = new Thickness(4), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
        chrome.SetResourceReference(Border.BackgroundProperty, "Brush.SurfaceRaised");
        chrome.SetResourceReference(Border.BorderBrushProperty, "Brush.Separator");
        var items = new StackPanel();
        foreach (var item in TrayController.BuildItems(vm)) items.Children.Add(item);
        chrome.Child = items;
        menu.Child = chrome;
        chrome.SetValue(TextElement.FontFamilyProperty, Application.Current.Resources["Font.Text"]);
        chrome.SetValue(TextElement.FontSizeProperty, 14.0);

        var light = !dark;
        var icon = new Image
        {
            Width = 16,
            Height = 16,
            Source = new BitmapImage(new Uri($"pack://application:,,,/FinalDPI;component/Assets/{TrayController.IconName(TrayBadge.Ok, light)}")),
        };
        var taskbar = new Border
        {
            Height = 48,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = new SolidColorBrush(light ? Color.FromRgb(0xEE, 0xEE, 0xEE) : Color.FromRgb(0x1C, 0x1C, 0x1C)),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 0, 12, 0),
                Children =
                {
                    new Border { Width = 32, Height = 40, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(Color.FromArgb(0x2E, 0x80, 0x80, 0x80)), Child = icon },
                    new TextBlock
                    {
                        Text = "14.20\n6.12.2026", TextAlignment = TextAlignment.Right, Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
                        FontSize = 12, Foreground = new SolidColorBrush(light ? Color.FromRgb(0x1B, 0x1B, 0x1B) : Color.FromRgb(0xF3, 0xF3, 0xF3)),
                        FontFamily = (FontFamily)Application.Current.Resources["Font.Small"],
                    },
                },
            },
        };
        var desk = new Grid
        {
            Width = 380,
            Height = 560,
            Background = new SolidColorBrush(light ? Color.FromRgb(0xDA, 0xDB, 0xD8) : Color.FromRgb(0x16, 0x16, 0x16)),
            Children = { taskbar, menu },
        };
        var host = new Window { WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Left = -30000, Top = -30000, Width = 380, Height = 560, Content = desk };
        host.Show();
        Layout(host, desk, 380, 560);
        var bmp = Render(desk, 380, 560, scale);
        host.Close();
        return bmp;
    }

    private static BitmapSource ContactSheet(List<(string Name, BitmapSource Image)> shots, double scale)
    {
        const int columns = 6;
        const double gap = 24;
        var cellW = shots.Max(s => s.Image.Width);
        var rows = (int)Math.Ceiling(shots.Count / (double)columns);
        var rowHeights = Enumerable.Range(0, rows).Select(r => shots.Skip(r * columns).Take(columns).Max(s => s.Image.Height) + 24).ToList();
        var width = columns * (cellW + gap) + gap;
        var height = rowHeights.Sum(h => h + gap) + gap;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xC9, 0xC9, 0xC7)), null, new Rect(0, 0, width, height));
            var y = gap;
            for (var r = 0; r < rows; r++)
            {
                for (var c = 0; c < columns && r * columns + c < shots.Count; c++)
                {
                    var (name, img) = shots[r * columns + c];
                    var x = gap + c * (cellW + gap);
                    var label = new FormattedText(name, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12, Brushes.Black, 1.0);
                    dc.DrawText(label, new Point(x, y));
                    dc.DrawImage(img, new Rect(x, y + 20, img.Width, img.Height));
                }

                y += rowHeights[r] + gap;
            }
        }

        var bmp = new RenderTargetBitmap((int)(width * scale), (int)(height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bmp.Render(visual);
        return bmp;
    }

    private static void Save(BitmapSource bmp, string path)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
