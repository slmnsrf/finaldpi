namespace FinalDPI.Core.Lists;

/// <summary>Write-to-temp, flush, rename-over helper shared by the list writers.</summary>
internal static class AtomicFile
{
    /// <summary>Writes <paramref name="path"/> via <c>path.tmp</c> + rename, retrying the rename briefly on sharing violations.</summary>
    public static void Write(string path, Action<Stream> write)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
        {
            write(fs);
            fs.Flush(flushToDisk: true);
        }

        MoveWithRetry(tmp, path);
    }

    /// <summary>Writes lines joined by <c>\n</c> (UTF-8, no BOM, trailing newline when non-empty) atomically.</summary>
    public static void WriteLines(string path, IEnumerable<string> lines) =>
        Write(path, stream => WriteLinesTo(stream, lines));

    /// <summary>Writes lines joined by <c>\n</c> (UTF-8, no BOM) to an open stream.</summary>
    public static void WriteLinesTo(Stream stream, IEnumerable<string> lines)
    {
        using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false), 64 * 1024, leaveOpen: true) { NewLine = "\n" };
        foreach (var line in lines)
        {
            writer.Write(line);
            writer.Write('\n');
        }
    }

    /// <summary>
    /// Renames <paramref name="from"/> over <paramref name="to"/>. A reader holding the target open without delete
    /// sharing makes the rename fail on Windows; retry for up to ~1 s before giving up.
    /// </summary>
    public static void MoveWithRetry(string from, string to)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(from, to, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20)
            {
                Thread.Sleep(50);
            }
        }
    }
}
