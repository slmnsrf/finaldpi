using System.Globalization;
using System.Text;

namespace FinalDPI.Core.Lists;

/// <summary>
/// Writes compiled lists for the engines (spec §9, amendment A4).
/// <para>
/// <b>GoodbyeDPI fork (manifest format, shared with the C engine):</b> every <see cref="Write"/> creates a new
/// directory <c>&lt;listsDir&gt;\gen-&lt;n&gt;\</c> holding <see cref="FileNames"/>: <c>hosts.txt</c>,
/// <c>hosts-exclude.txt</c>, <c>ips.txt</c>, <c>ips-exclude.txt</c>, <c>ips-soft-exclude.txt</c>; one entry per line,
/// <c>\n</c> line ends, UTF-8 without BOM (in practice ASCII), <c>^host</c> = exact match. The directory is built as
/// <c>gen-&lt;n&gt;.tmp</c> and renamed when complete. Then the manifest file <c>&lt;listsDir&gt;\current</c> is
/// replaced (temp file + rename); it contains exactly the directory name, e.g. <c>gen-17</c>, with no line break,
/// relative to the manifest's folder. Generations older than n-2 are deleted.
/// </para>
/// <para>
/// <b>Zapret2:</b> it reloads each list file on its own, so <see cref="SyncZapretFiles"/> keeps fixed-path copies in
/// <c>&lt;listsDir&gt;\zapret\</c> and changes them narrowing-first, so no moment bypasses anything the new
/// whitelist excludes or that neither the old nor the new lists include.
/// </para>
/// Not thread-safe; the service serialises list writes.
/// </summary>
public sealed class GenerationWriter
{
    /// <summary>Manifest file name inside the lists directory.</summary>
    public const string ManifestFileName = "current";

    /// <summary>Directory (inside the lists directory) holding Zapret2's fixed-path copies.</summary>
    public const string ZapretDirName = "zapret";

    /// <summary>Prefix of generation directory names.</summary>
    public const string GenerationPrefix = "gen-";

    /// <summary>Bypass hosts.</summary>
    public const string HostsFile = "hosts.txt";

    /// <summary>Whitelisted hosts.</summary>
    public const string HostsExcludeFile = "hosts-exclude.txt";

    /// <summary>Bypass IPs / networks.</summary>
    public const string IpsFile = "ips.txt";

    /// <summary>Whitelisted IPs / networks.</summary>
    public const string IpsExcludeFile = "ips-exclude.txt";

    /// <summary>Addresses of whitelisted hosts; skip unknown-host connections to them (A4).</summary>
    public const string IpsSoftExcludeFile = "ips-soft-exclude.txt";

    private const int GenerationsKept = 3;

    /// <summary>Creates a writer for <paramref name="listsDir"/> (e.g. <c>%ProgramData%\FinalDPI\lists</c>); created on first write.</summary>
    public GenerationWriter(string listsDir)
    {
        ArgumentException.ThrowIfNullOrEmpty(listsDir);
        ListsDir = listsDir;
    }

    /// <summary>The five per-generation file names, in the order they are written.</summary>
    public static IReadOnlyList<string> FileNames { get; } =
        [HostsFile, HostsExcludeFile, IpsFile, IpsExcludeFile, IpsSoftExcludeFile];

    /// <summary>The lists directory.</summary>
    public string ListsDir { get; }

    /// <summary>Full path of the manifest (<c>current</c>); this is what <c>--fdpi-manifest</c> gets.</summary>
    public string ManifestPath => Path.Combine(ListsDir, ManifestFileName);

    /// <summary>Directory of Zapret2's fixed-path list copies.</summary>
    public string ZapretDir => Path.Combine(ListsDir, ZapretDirName);

    /// <summary>Test hook: called with the full path after each Zapret2 file is replaced.</summary>
    internal Action<string>? FileWritten { get; set; }

    /// <summary>
    /// A host name that never resolves (RFC 2606 <c>.invalid</c>), unique per generation. If Zapret2 gives no reload
    /// evidence of its own (A5), the service may add it to the hosts list and look for it in the engine's debug log.
    /// </summary>
    public static string CanaryHost(int generation) =>
        string.Create(CultureInfo.InvariantCulture, $"fdpi-canary-{generation}.invalid");

    /// <summary>
    /// Writes the next generation and switches the manifest to it. Numbering continues from the highest existing
    /// generation (or the manifest), so it survives restarts.
    /// </summary>
    /// <returns>The new generation number <c>n</c>; the fork acknowledges it as <c>lists loaded: generation n</c>.</returns>
    /// <exception cref="ArgumentException">An entry is empty or contains a line break.</exception>
    public int Write(CompiledLists lists)
    {
        ArgumentNullException.ThrowIfNull(lists);
        var contents = Contents(lists);
        foreach (var list in contents)
        {
            Validate(list);
        }

        Directory.CreateDirectory(ListsDir);
        var n = HighestGeneration() + 1;
        var name = GenerationPrefix + n.ToString(CultureInfo.InvariantCulture);
        var finalDir = Path.Combine(ListsDir, name);
        var tmpDir = finalDir + ".tmp";
        DeleteDirectory(tmpDir);
        DeleteDirectory(finalDir);
        Directory.CreateDirectory(tmpDir);

        for (var i = 0; i < FileNames.Count; i++)
        {
            using var fs = new FileStream(Path.Combine(tmpDir, FileNames[i]), FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024);
            AtomicFile.WriteLinesTo(fs, contents[i]);
            fs.Flush(flushToDisk: true);
        }

        Directory.Move(tmpDir, finalDir);
        AtomicFile.Write(ManifestPath, stream => stream.Write(Encoding.ASCII.GetBytes(name)));

        DeleteOldGenerations(n);
        return n;
    }

    /// <summary>
    /// Brings Zapret2's fixed-path files (<see cref="ZapretDir"/>, same five names) from <paramref name="previous"/>
    /// (what the files hold now; <see cref="CompiledLists.Empty"/> on first use) to <paramref name="next"/>.
    /// Phase 1 narrows: exclude files get their additions (previous ∪ next), include files lose their removals
    /// (previous ∩ next). Phase 2 widens: every file gets its final content. Each file is replaced atomically and only
    /// when its content changes (or it does not exist yet), so an unchanged 450k-host list is not reloaded.
    /// </summary>
    public void SyncZapretFiles(CompiledLists previous, CompiledLists next)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(next);
        var prev = Contents(previous);
        var nxt = Contents(next);
        foreach (var list in nxt)
        {
            Validate(list);
        }

        Directory.CreateDirectory(ZapretDir);

        // Index into FileNames: 0 hosts, 1 hosts-exclude, 2 ips, 3 ips-exclude, 4 ips-soft-exclude.
        int[] phase1Order = [1, 3, 4, 0, 2];
        int[] phase2Order = [0, 2, 1, 3, 4];
        var current = new HashSet<string>[FileNames.Count];

        foreach (var i in phase1Order)
        {
            var prevSet = prev[i].ToHashSet(StringComparer.Ordinal);
            var nextSet = nxt[i].ToHashSet(StringComparer.Ordinal);
            var isExclude = i is 1 or 3 or 4;
            var narrowed = new HashSet<string>(prevSet, StringComparer.Ordinal);
            if (isExclude)
            {
                narrowed.UnionWith(nextSet);
            }
            else
            {
                narrowed.IntersectWith(nextSet);
            }

            // narrowed ⊇ prev (exclude) or ⊆ prev (include): equal sets iff equal counts.
            if (narrowed.Count != prevSet.Count || !File.Exists(ZapretPath(i)))
            {
                WriteZapretFile(i, narrowed);
            }

            current[i] = narrowed;
        }

        foreach (var i in phase2Order)
        {
            var nextSet = nxt[i].ToHashSet(StringComparer.Ordinal);

            // current ⊆ next (include) or ⊇ next (exclude): equal sets iff equal counts.
            if (nextSet.Count != current[i].Count)
            {
                WriteZapretFile(i, nextSet);
            }
        }
    }

    private string ZapretPath(int index) => Path.Combine(ZapretDir, FileNames[index]);

    private void WriteZapretFile(int index, HashSet<string> content)
    {
        var path = ZapretPath(index);
        AtomicFile.WriteLines(path, ListCompiler.Sorted(content));
        FileWritten?.Invoke(path);
    }

    private static IReadOnlyList<string>[] Contents(CompiledLists l) =>
        [l.Hosts, l.HostsExclude, l.Ips, l.IpsExclude, l.IpsSoftExclude];

    private static void Validate(IReadOnlyList<string> list)
    {
        foreach (var item in list)
        {
            if (string.IsNullOrEmpty(item) || item.AsSpan().IndexOfAny('\r', '\n') >= 0)
            {
                throw new ArgumentException($"List entry is empty or contains a line break: '{item}'.", nameof(list));
            }
        }
    }

    private int HighestGeneration()
    {
        var highest = 0;
        foreach (var dir in Directory.EnumerateDirectories(ListsDir, GenerationPrefix + "*"))
        {
            if (TryParseGeneration(Path.GetFileName(dir), out var g))
            {
                highest = Math.Max(highest, g);
            }
        }

        if (File.Exists(ManifestPath) && TryParseGeneration(File.ReadAllText(ManifestPath).Trim(), out var current))
        {
            highest = Math.Max(highest, current);
        }

        return highest;
    }

    private static bool TryParseGeneration(string name, out int generation)
    {
        generation = 0;
        return name.StartsWith(GenerationPrefix, StringComparison.Ordinal)
               && name.Length > GenerationPrefix.Length
               && name.AsSpan(GenerationPrefix.Length).IndexOfAnyExceptInRange('0', '9') < 0
               && int.TryParse(name.AsSpan(GenerationPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out generation);
    }

    private void DeleteOldGenerations(int newest)
    {
        foreach (var dir in Directory.EnumerateDirectories(ListsDir, GenerationPrefix + "*"))
        {
            var name = Path.GetFileName(dir);
            var stale = name.EndsWith(".tmp", StringComparison.Ordinal)
                        || (TryParseGeneration(name, out var g) && g <= newest - GenerationsKept);
            if (stale)
            {
                try
                {
                    DeleteDirectory(dir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // An engine may still be reading it; the next write retries.
                }
            }
        }
    }

    private static void DeleteDirectory(string dir)
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
