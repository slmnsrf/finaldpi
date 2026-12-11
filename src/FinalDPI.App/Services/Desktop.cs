using System.ComponentModel;
using System.Diagnostics;
using FinalDPI.App.ViewModels;
using FinalDPI.Core.Presets;
using FinalDPI.Core.State;
using Microsoft.Win32;

namespace FinalDPI.App.Services;

/// <summary>Real <see cref="IDesktop"/>: Explorer, the user's Desktop folder, elevation, per-user preferences in HKCU.</summary>
public sealed class WindowsDesktop : IDesktop
{
    private const string PrefsKey = @"Software\FinalDPI";

    public string DesktopFolder => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    public TestMode TestMode
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(PrefsKey);
            return Enum.TryParse<TestMode>(key?.GetValue("TestMode") as string, out var m) ? m : TestMode.Standard;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(PrefsKey);
            key.SetValue("TestMode", value.ToString());
        }
    }

    public string? Language
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(PrefsKey);
            return key?.GetValue("Language") as string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(PrefsKey);
            if (value is null) key.DeleteValue("Language", false);
            else key.SetValue("Language", value);
        }
    }

    public void OpenFolder(string path) => Start("explorer.exe", $"\"{path}\"");

    public void RevealFile(string path) => Start("explorer.exe", $"/select,\"{path}\"");

    public async Task<bool> RemoveOtherToolsElevatedAsync(IReadOnlyList<string> names)
    {
        var exe = Environment.ProcessPath;
        if (exe is null) return false;
        var info = new ProcessStartInfo(exe, $"--remove-other-tools \"{string.Join(',', names)}\"") { UseShellExecute = true, Verb = "runas" };
        try
        {
            using var p = Process.Start(info);
            if (p is null) return false;
            await p.WaitForExitAsync().ConfigureAwait(true);
            return p.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false; // UAC declined
        }
    }

    private static void Start(string file, string args)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
        }
    }
}

/// <summary>Inert desktop for <c>--demo</c> and screenshots: never touches Explorer, UAC or the registry.</summary>
public sealed class DemoDesktop : IDesktop
{
    public string DesktopFolder => Path.GetTempPath();

    public TestMode TestMode { get; set; } = TestMode.Standard;

    public string? Language { get; set; }

    public void OpenFolder(string path)
    {
    }

    public void RevealFile(string path)
    {
    }

    public Task<bool> RemoveOtherToolsElevatedAsync(IReadOnlyList<string> names) => Task.FromResult(true);
}

/// <summary>"FinalDPI" in HKCU Run: the tray app starts hidden at sign-in, unelevated (A8, A17).</summary>
public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "FinalDPI";

    public static void Register()
    {
        var exe = Environment.ProcessPath;
        if (exe is null) return;
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        key.SetValue(ValueName, $"\"{exe}\" --tray");
    }
}

/// <summary>Read-only method parameters for Gelişmiş, from the shipped preset catalog (never sent to the service).</summary>
public static class PresetText
{
    private static PresetCatalog? _catalog;
    private static IReadOnlyList<ActiveMethod>? _methods;
    private static bool _loaded;

    public static string? Describe(string candidateId)
    {
        var c = Catalog()?.Find(candidateId);
        if (c is null) return null;
        var exe = c.Engine == EngineKind.GoodbyeDpi ? "goodbyedpi.exe" : "winws2.exe";
        return exe + " " + string.Join(" ", c.Args);
    }

    /// <summary>The bundled methods in catalog order, named as the service names them (Ayrıntılar → Yöntem).</summary>
    public static IReadOnlyList<ActiveMethod> Methods() =>
        _methods ??= Catalog() is { } catalog
            ? catalog.All.Select(c => new ActiveMethod(c.Id, c.Engine, MethodNames.Display(c))).ToList()
            : [];

    private static PresetCatalog? Catalog()
    {
        if (_loaded) return _catalog;
        _loaded = true;
        var dir = FindPresets();
        try
        {
            _catalog = dir is null ? null : PresetCatalog.Load(dir);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _catalog = null;
        }

        return _catalog;
    }

    private static string? FindPresets()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "data", "presets");
            if (File.Exists(Path.Combine(candidate, PresetCatalog.GoodbyeDpiFile))) return candidate;
        }

        return null;
    }
}
