using System.IO.Compression;
using System.Text;
using FinalDPI.Core.Lists;

namespace FinalDPI.Service;

/// <summary>Entries of the built-in groups (Discord, Roblox, Adult), which are data files, not user state.</summary>
public interface IBuiltInLists
{
    /// <summary>Entries of a built-in group. The adult list (≈442k hosts) is loaded on first use and kept in memory.</summary>
    IReadOnlyList<Entry> Get(GroupId id);

    /// <summary>Entry count for status/Siteler without loading the adult list into memory.</summary>
    int Count(GroupId id);

    /// <summary>Refreshes the adult list from upstream when due (daily). True when a new list was installed.</summary>
    Task<bool> RefreshAdultIfDueAsync(CancellationToken ct);
}

/// <summary>
/// Production built-ins: <c>data\lists\discord.txt</c>, <c>roblox.txt</c> from the install folder, and the OISD adult
/// list through <see cref="AdultListUpdater"/> (downloaded copy in ProgramData, else the bundled gzip). Thread-safe.
/// </summary>
public sealed class BuiltInLists : IBuiltInLists
{
    private readonly string _bundledDir;
    private readonly AdultListUpdater? _adult;
    private readonly object _gate = new();
    private readonly Dictionary<GroupId, IReadOnlyList<Entry>> _cache = [];
    private int? _adultCount;

    public BuiltInLists(string bundledListsDir, AdultListUpdater? adult)
    {
        _bundledDir = bundledListsDir;
        _adult = adult;
    }

    public IReadOnlyList<Entry> Get(GroupId id)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(id, out var cached))
            {
                return cached;
            }
        }

        var loaded = id switch
        {
            GroupId.Discord => ReadBundled("discord.txt"),
            GroupId.Roblox => ReadBundled("roblox.txt"),
            GroupId.Adult => _adult?.Load().ToList() ?? (IReadOnlyList<Entry>)[],
            _ => throw new ArgumentException($"{id} is not a built-in group.", nameof(id)),
        };

        lock (_gate)
        {
            _cache[id] = loaded;
            if (id == GroupId.Adult)
            {
                _adultCount = loaded.Count;
            }
        }

        return loaded;
    }

    public int Count(GroupId id)
    {
        if (id != GroupId.Adult)
        {
            return Get(id).Count;
        }

        lock (_gate)
        {
            if (_adultCount is { } n)
            {
                return n;
            }
        }

        var count = CountAdultLines();
        lock (_gate)
        {
            _adultCount ??= count;
            return _adultCount.Value;
        }
    }

    public async Task<bool> RefreshAdultIfDueAsync(CancellationToken ct)
    {
        if (_adult is null || !await _adult.RefreshIfDueAsync(ct).ConfigureAwait(false))
        {
            return false;
        }

        lock (_gate)
        {
            _cache.Remove(GroupId.Adult);
            _adultCount = null;
        }

        return true;
    }

    private IReadOnlyList<Entry> ReadBundled(string name)
    {
        var path = Path.Combine(_bundledDir, name);
        return File.Exists(path) ? ListFile.ReadFile(path) : [];
    }

    /// <summary>Counts entry lines without parsing them (cheap; may differ slightly from the parsed count).</summary>
    private int CountAdultLines()
    {
        if (_adult is null)
        {
            return 0;
        }

        var path = File.Exists(_adult.ListPath) ? _adult.ListPath : Path.Combine(_bundledDir, "adult-oisd-nsfw.txt.gz");
        if (!File.Exists(path))
        {
            return 0;
        }

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var reader = new StreamReader(gz, Encoding.UTF8);
        var n = 0;
        while (reader.ReadLine() is { } line)
        {
            var t = line.AsSpan().Trim();
            if (!t.IsEmpty && t[0] != '#')
            {
                n++;
            }
        }

        return n;
    }
}
