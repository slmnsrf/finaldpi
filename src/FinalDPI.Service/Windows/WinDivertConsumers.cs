using System.Diagnostics;

namespace FinalDPI.Service.Windows;

/// <summary>
/// Is any program that uses WinDivert still running (other than FinalDPI's own engines)? Used to decide whether an
/// idle driver left behind by another tool may be unloaded. Unknown paths count as foreign: never unload under a tool.
/// </summary>
public static class WinDivertConsumers
{
    private static readonly string[] Names = ["goodbyedpi", "winws", "winws2", "zapret", "nfqws", "tpws"];

    public static bool AnyRunning(string ownDirectory)
    {
        foreach (var name in Names)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    string? path = null;
                    try
                    {
                        path = p.MainModule?.FileName;
                    }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                    {
                    }

                    if (path is null || !ScOutputParser.IsUnder(path, ownDirectory))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }
}
