using System.Globalization;
using System.Windows;
using System.Windows.Input;
using FinalDPI.App.Localization;
using FinalDPI.App.Services;
using FinalDPI.App.Theme;
using FinalDPI.App.ViewModels;
using FinalDPI.App.Views;
using FinalDPI.Core.Ipc;

namespace FinalDPI.App;

/// <summary>Command line: <c>--demo</c>, <c>--claim &lt;token&gt;</c>, <c>--screenshots &lt;dir&gt;</c>, <c>--tray</c>, <c>--lang tr|en</c>, <c>--text-scale f</c>.</summary>
public sealed record AppArgs(bool Demo, string? Claim, string? Screenshots, bool Tray, string? RemoveOtherTools, double? TextScale, string? Language)
{
    public static AppArgs Parse(IReadOnlyList<string> args)
    {
        string? Value(string name)
        {
            for (var i = 0; i < args.Count - 1; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }

        bool Flag(string name) => args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        var scale = double.TryParse(Value("--text-scale"), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : (double?)null;
        return new AppArgs(Flag("--demo"), Value("--claim"), Value("--screenshots"), Flag("--tray"), Value("--remove-other-tools"), scale, Value("--lang"));
    }
}

public partial class App : Application
{
    private SingleInstance? _instance;
    private IFinalDpiClient? _client;
    private TrayController? _tray;
    private ShellWindow? _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = AppArgs.Parse(e.Args);

        if (args.RemoveOtherTools is { } names)
        {
            // Elevated one-shot from Ayrıntılar → Gelişmiş (admin-only pipe method, A16).
            _ = RunOneShotAsync(c => c.RemoveOtherToolsAsync(names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
            return;
        }

        ThemeManager.Initialize(this);
        TextScale.Initialize(this, args.TextScale);
        if (args.Language is not null) Loc.Instance.SetLanguage(args.Language);

        if (args.Screenshots is { } dir)
        {
            Dispatcher.BeginInvoke(async () =>
            {
                var code = 0;
                try
                {
                    await Screenshots.RunAsync(this, Path.GetFullPath(dir), args.Language ?? "tr");
                }
                catch (Exception ex)
                {
                    await File.WriteAllTextAsync(Path.Combine(Path.GetFullPath(dir), "_error.txt"), ex.ToString());
                    code = 1;
                }

                Shutdown(code);
            });
            return;
        }

        _instance = SingleInstance.TryAcquire(signalExisting: !args.Tray);
        if (_instance is null)
        {
            // Another FinalDPI runs and has been asked to show itself. A claim from the installer is still delivered.
            if (args.Claim is { } token && !args.Demo)
            {
                _ = RunOneShotAsync(async c =>
                {
                    await c.ClaimOwnerAsync(token);
                    Autostart.Register();
                });
            }
            else
            {
                Shutdown();
            }

            return;
        }

        var demo = args.Demo ? new DemoClient(interactive: true) : null;
        _client = demo ?? (IFinalDpiClient)new PipeClient();
        IServiceHost host = demo ?? (IServiceHost)new WindowsServiceHost();
        IDesktop desktop = demo is not null ? new DemoDesktop() : new WindowsDesktop();
        if (args.Language is null && desktop.Language is { } chosen) Loc.Instance.SetLanguage(chosen);
        var vm = new ShellViewModel(_client, host, desktop, new ShellOptions { DescribeArgs = PresetText.Describe, Methods = PresetText.Methods });

        _window = new ShellWindow(vm);
        _tray = new TrayController(vm);
        _instance.Listen(() => Dispatcher.BeginInvoke(() => _window.ShowAndActivate()));

        if (demo is not null)
        {
            // Demo only: Ctrl+Shift+N walks through every service state.
            _window.InputBindings.Add(new KeyBinding(new DemoNextCommand(demo), Key.N, ModifierKeys.Control | ModifierKeys.Shift));
        }

        if (args.Claim is { } claim && demo is null) ClaimOnceConnected(_client, claim);

        _client.Start();
        if (!args.Tray) _window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        if (_window is not null) _window.AllowClose = true;
        _client?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        _instance?.Dispose();
        base.OnExit(e);
    }

    /// <summary>The installer's one-time claim token (A17): sent once on the first connection; success registers autostart.</summary>
    private static void ClaimOnceConnected(IFinalDpiClient client, string token)
    {
        var done = 0;
        client.ConnectionChanged += async (_, connected) =>
        {
            if (!connected || Interlocked.Exchange(ref done, 1) == 1) return;
            try
            {
                await client.ClaimOwnerAsync(token).ConfigureAwait(false);
                Autostart.Register();
            }
            catch (IpcException)
            {
                // Already claimed or wrong token: the app runs as a viewer/owner as the service decides.
            }
        };
    }

    private async Task RunOneShotAsync(Func<PipeClient, Task> action)
    {
        var code = 1;
        var client = new PipeClient(new PipeClientOptions { Subscribe = false });
        try
        {
            client.Start();
            if (await client.WaitForConnectionAsync(TimeSpan.FromSeconds(10)))
            {
                await action(client);
                code = 0;
            }
        }
        catch (IpcException)
        {
        }
        finally
        {
            await client.DisposeAsync();
        }

        Shutdown(code);
    }

    private sealed class DemoNextCommand(DemoClient demo) : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter) => demo.Next();
    }
}
