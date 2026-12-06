using System.Windows;
using FinalDPI.App.Theme;

namespace FinalDPI.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ThemeManager.Initialize(this);
        var window = new MainWindow();
        window.Closed += (_, _) => Shutdown();
        window.Show();
    }
}
