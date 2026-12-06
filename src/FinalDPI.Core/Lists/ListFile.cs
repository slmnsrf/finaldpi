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
    /// <param name="reader">Source text.</param>
    /// <param name="allowTopLevelDomains">Accept single-label entries such as <c>porn</c> (OISD lists whole adult
    /// TLDs on purpose). Only for curated upstream files.</param>
    public static IReadOnlyList<Entry> Read(TextReader reader, bool allowTopLevelDomains = false)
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

            var entry = EntryParser.Parse(line, allowTopLevelDomains).Entry;
            if (entry is not null && seen.Add(entry.Value))
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    /// <summary>
    /// Reads a file; a <c>.gz</c> extension means gzip. Opened with delete sharing so it can be replaced meanwhile.
    /// </summary>
    /// <param name="path">File path.</param>
    /// <param name="allowTopLevelDomains">See <see cref="Read"/>.</param>
    public static IReadOnlyList<Entry> ReadFile(string path, bool allowTopLevelDomains = false)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using Stream s = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? new GZipStream(fs, CompressionMode.Decompress) : fs;
        using var reader = new StreamReader(s, Encoding.UTF8);
        return Read(reader, allowTopLevelDomains);
    }
}
