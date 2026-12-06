using System.IO.Compression;
using System.Text.Json;
using FinalDPI.Core.State;

namespace FinalDPI.Service;

/// <summary>
/// "Tanılama dışa aktar" (plan Task 16/17): a zip under <c>ProgramData\FinalDPI\diagnostics\</c> with the logs, the
/// settings without the owner SID, the decided state and the last test report. No list entries (they are the user's
/// domains) and no SIDs. The app copies the zip to the user's Desktop.
/// </summary>
public static class Diagnostics
{
    public const int MaxFiles = 10;

    public static string Export(ServicePaths paths, AppSettings settings, PersistedState state, ServiceStatus status, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(paths);
        Directory.CreateDirectory(paths.DiagnosticsDir);
        var stamp = clock.GetLocalNow().ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var zipPath = Path.Combine(paths.DiagnosticsDir, $"finaldpi-diagnostics-{stamp}.zip");
        var tmp = zipPath + ".tmp";

        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            AddJson(zip, "settings.json", settings.WithoutIdentity());
            AddJson(zip, "state.json", state);
            AddJson(zip, "status.json", status);
            if (File.Exists(paths.LastTestFile))
            {
                AddFile(zip, paths.LastTestFile, "last-test.json");
            }

            if (Directory.Exists(paths.LogsDir))
            {
                foreach (var log in Directory.EnumerateFiles(paths.LogsDir, "*.log"))
                {
                    AddFile(zip, log, "logs/" + Path.GetFileName(log));
                }
            }
        }

        File.Move(tmp, zipPath, overwrite: true);
        Prune(paths.DiagnosticsDir);
        return zipPath;
    }

    private static void AddJson<T>(ZipArchive zip, string name, T value)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var s = entry.Open();
        JsonSerializer.Serialize(s, value, JsonFile.Options);
    }

    private static void AddFile(ZipArchive zip, string path, string name)
    {
        try
        {
            // Logs are open for writing by the logger: share read/write.
            using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            using var dst = entry.Open();
            src.CopyTo(dst);
        }
        catch (IOException)
        {
            // a rotated-away log: skip
        }
    }

    private static void Prune(string dir)
    {
        foreach (var old in Directory.EnumerateFiles(dir, "finaldpi-diagnostics-*.zip")
                     .OrderByDescending(f => f, StringComparer.Ordinal)
                     .Skip(MaxFiles))
        {
            try
            {
                File.Delete(old);
            }
            catch (IOException)
            {
            }
        }
    }
}
