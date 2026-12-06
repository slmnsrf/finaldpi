using System.IO.Compression;
using System.Text;

namespace FinalDPI.Core.Lists;

/// <summary>Reads plain one-entry-per-line list files (built-in groups, OISD), optionally gzip-compressed.</summary>
public static class ListFile
{
    /// <summary>
    /// Parses every line with <see cref="EntryParser"/>. Blank lines and <c>#</c> comments are skipped;
    /// invalid lines and duplicates are dropped silently (data files are not user input).
    /// </summary>
    public static IReadOnlyList<Entry> Read(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var entries = new List<Entry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.AsSpan().Trim();
            if (trimmed.IsEmpty || trimmed[0] == '#')
            {
                continue;
            }

            var entry = EntryParser.Parse(line).Entry;
            if (entry is not null && seen.Add(entry.Value))
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    /// <summary>Reads a file; a <c>.gz</c> extension means gzip. Opened with delete sharing so it can be replaced meanwhile.</summary>
    public static IReadOnlyList<Entry> ReadFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using Stream s = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? new GZipStream(fs, CompressionMode.Decompress) : fs;
        using var reader = new StreamReader(s, Encoding.UTF8);
        return Read(reader);
    }
}
