using System.Text.Json;
using System.Text.Json.Serialization;

namespace FinalDPI.Core.Lists;

/// <summary>
/// Persists <see cref="ListState"/> to <c>&lt;dataDir&gt;\lists-state.json</c> and applies edits.
/// Edit methods are pure: they return a new state with <see cref="ListState.Revision"/> + 1, or the very same
/// instance when nothing changed (so callers can skip writing a generation with <c>ReferenceEquals</c>).
/// Invariant kept by the edits: <see cref="GroupId.Mine"/> and <see cref="GroupId.AutoAdded"/> never hold an entry
/// the whitelist covers. Not thread-safe; the service serialises mutations.
/// </summary>
public sealed class ListStore
{
    /// <summary>File name of the persisted state inside the data directory.</summary>
    public const string StateFileName = "lists-state.json";

    private readonly TimeProvider _clock;

    /// <summary>Creates a store rooted at <paramref name="dataDir"/> (e.g. <c>%ProgramData%\FinalDPI</c>).</summary>
    /// <param name="dataDir">Directory holding <see cref="StateFileName"/>; created on first save.</param>
    /// <param name="clock">Source of "added at" timestamps; defaults to <see cref="TimeProvider.System"/>.</param>
    public ListStore(string dataDir, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataDir);
        DataDir = dataDir;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The data directory.</summary>
    public string DataDir { get; }

    /// <summary>Full path of the state file.</summary>
    public string StatePath => Path.Combine(DataDir, StateFileName);

    /// <summary>
    /// Loads the saved state, or <see cref="ListState.Default"/> when no file exists. Entries are re-validated with
    /// <see cref="EntryParser"/> (invalid ones dropped); entries stored for built-in groups are ignored; missing groups
    /// get their defaults.
    /// </summary>
    /// <exception cref="InvalidDataException">The file exists but is not a readable state file.</exception>
    public ListState Load()
    {
        if (!File.Exists(StatePath))
        {
            return ListState.Default;
        }

        ListStateDto? dto;
        try
        {
            using var fs = new FileStream(StatePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            dto = JsonSerializer.Deserialize(fs, ListsJsonContext.Default.ListStateDto);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"List state file is corrupt: {StatePath}", ex);
        }

        if (dto is null)
        {
            throw new InvalidDataException($"List state file is empty: {StatePath}");
        }

        var groups = new List<ListGroup>();
        foreach (var def in ListState.Default.Groups)
        {
            var stored = dto.Groups?.FirstOrDefault(g => g.Id == def.Id);
            if (stored is null)
            {
                groups.Add(def);
                continue;
            }

            if (def.IsBuiltIn)
            {
                groups.Add(def with { Enabled = stored.Enabled });
                continue;
            }

            var entries = new List<Entry>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var addedAt = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            foreach (var e in stored.Entries ?? [])
            {
                var entry = e.Value is null ? null : EntryParser.Parse(e.Value).Entry;
                if (entry is null || !seen.Add(entry.Value))
                {
                    continue;
                }

                entries.Add(entry);
                if (e.AddedAt is { } at)
                {
                    addedAt[entry.Value] = at;
                }
            }

            groups.Add(new ListGroup(def.Id, stored.Enabled, entries, addedAt));
        }

        var whitelist = new List<Entry>();
        foreach (var w in dto.Whitelist ?? [])
        {
            var entry = w.Value is null ? null : EntryParser.Parse(w.Value).Entry;
            if (entry is not null && !whitelist.Contains(entry))
            {
                whitelist.Add(entry);
            }
        }

        return new ListState(groups, whitelist, dto.Revision);
    }

    /// <summary>Writes the state atomically: temp file in the same directory, flushed, then renamed over the old one.</summary>
    public void Save(ListState s)
    {
        ArgumentNullException.ThrowIfNull(s);
        var dto = new ListStateDto
        {
            Version = 1,
            Revision = s.Revision,
            Groups = s.Groups.Select(g => new GroupDto
            {
                Id = g.Id,
                Enabled = g.Enabled,
                Entries = g.IsBuiltIn
                    ? []
                    : g.Entries.Select(e => new EntryDto
                    {
                        Value = e.Value,
                        AddedAt = g.AddedAt is not null && g.AddedAt.TryGetValue(e.Value, out var at) ? at : null,
                    }).ToList(),
            }).ToList(),
            Whitelist = s.Whitelist.Select(e => new EntryDto { Value = e.Value }).ToList(),
        };

        Directory.CreateDirectory(DataDir);
        AtomicFile.Write(StatePath, stream => JsonSerializer.Serialize(stream, dto, ListsJsonContext.Default.ListStateDto));
    }

    /// <summary>
    /// Adds <paramref name="e"/> to a user group with the current time. Unchanged when the group already holds the
    /// value or the whitelist covers it (use <see cref="ListState.FindWhitelistCover"/> to tell the user why).
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="g"/> is a built-in group.</exception>
    public ListState AddEntry(ListState s, GroupId g, Entry e)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(e);
        if (ListGroup.IsBuiltInGroup(g))
        {
            throw new ArgumentException($"Group {g} is built in; its entries cannot be edited.", nameof(g));
        }

        var group = s.Group(g);
        if (group.Entries.Contains(e) || s.FindWhitelistCover(e) is not null)
        {
            return s;
        }

        var addedAt = new Dictionary<string, DateTimeOffset>(group.AddedAt ?? new Dictionary<string, DateTimeOffset>(), StringComparer.Ordinal)
        {
            [e.Value] = _clock.GetUtcNow(),
        };
        return Replace(s, group with { Entries = [.. group.Entries, e], AddedAt = addedAt }) with { Revision = s.Revision + 1 };
    }

    /// <summary>
    /// Removes the entry whose canonical value equals <paramref name="value"/> (or what <paramref name="value"/>
    /// parses to) from a user group. Unchanged when absent.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="g"/> is a built-in group.</exception>
    public ListState RemoveEntry(ListState s, GroupId g, string value)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (ListGroup.IsBuiltInGroup(g))
        {
            throw new ArgumentException($"Group {g} is built in; its entries cannot be edited.", nameof(g));
        }

        var group = s.Group(g);
        var target = Find(group.Entries, value);
        if (target is null)
        {
            return s;
        }

        return Replace(s, Without(group, e => e.Value == target.Value)) with { Revision = s.Revision + 1 };
    }

    /// <summary>
    /// Adds <paramref name="e"/> to the whitelist and removes every entry it covers from <see cref="GroupId.Mine"/>
    /// and <see cref="GroupId.AutoAdded"/> (the same value included). Unchanged when already whitelisted.
    /// </summary>
    public ListState AddWhitelist(ListState s, Entry e)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(e);
        if (s.Whitelist.Contains(e))
        {
            return s;
        }

        var next = s with { Whitelist = [.. s.Whitelist, e], Revision = s.Revision + 1 };
        foreach (var id in new[] { GroupId.Mine, GroupId.AutoAdded })
        {
            var group = next.Group(id);
            if (group.Entries.Any(e.Covers))
            {
                next = Replace(next, Without(group, e.Covers));
            }
        }

        return next;
    }

    /// <summary>Removes a whitelist entry by value (canonical or parseable). Unchanged when absent.</summary>
    public ListState RemoveWhitelist(ListState s, string value)
    {
        ArgumentNullException.ThrowIfNull(s);
        var target = Find(s.Whitelist, value);
        if (target is null)
        {
            return s;
        }

        return s with { Whitelist = s.Whitelist.Where(w => w.Value != target.Value).ToList(), Revision = s.Revision + 1 };
    }

    /// <summary>
    /// "Asla dokunma'ya taşı" (A6): moves an entry from a user group to the whitelist as one change (one revision,
    /// hence one generation). Same effect as <see cref="AddWhitelist"/> with that entry.
    /// </summary>
    /// <exception cref="ArgumentException">The group does not hold <paramref name="value"/>, or the group is built in.</exception>
    public ListState MoveToWhitelist(ListState s, GroupId g, string value)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (ListGroup.IsBuiltInGroup(g))
        {
            throw new ArgumentException($"Group {g} is built in; its entries cannot be moved.", nameof(g));
        }

        var entry = Find(s.Group(g).Entries, value)
            ?? throw new ArgumentException($"Group {g} does not contain '{value}'.", nameof(value));
        return AddWhitelist(s, entry);
    }

    /// <summary>Turns a group on or off. Unchanged when already in that state.</summary>
    public ListState SetEnabled(ListState s, GroupId g, bool on)
    {
        ArgumentNullException.ThrowIfNull(s);
        var group = s.Group(g);
        return group.Enabled == on ? s : Replace(s, group with { Enabled = on }) with { Revision = s.Revision + 1 };
    }

    private static Entry? Find(IReadOnlyList<Entry> entries, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var exact = entries.FirstOrDefault(e => e.Value == value);
        if (exact is not null)
        {
            return exact;
        }

        var parsed = EntryParser.Parse(value).Entry;
        return parsed is null ? null : entries.FirstOrDefault(e => e == parsed);
    }

    private static ListGroup Without(ListGroup group, Func<Entry, bool> remove)
    {
        var entries = group.Entries.Where(e => !remove(e)).ToList();
        var kept = entries.Select(e => e.Value).ToHashSet(StringComparer.Ordinal);
        var addedAt = group.AddedAt?
            .Where(kv => kept.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        return group with { Entries = entries, AddedAt = addedAt };
    }

    private static ListState Replace(ListState s, ListGroup group) =>
        s with { Groups = s.Groups.Select(g => g.Id == group.Id ? group : g).ToList() };
}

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

internal sealed class ListStateDto
{
    public int Version { get; set; }

    public long Revision { get; set; }

    public List<GroupDto>? Groups { get; set; }

    public List<EntryDto>? Whitelist { get; set; }
}

internal sealed class GroupDto
{
    public GroupId Id { get; set; }

    public bool Enabled { get; set; }

    public List<EntryDto>? Entries { get; set; }
}

internal sealed class EntryDto
{
    public string? Value { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? AddedAt { get; set; }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(ListStateDto))]
internal sealed partial class ListsJsonContext : JsonSerializerContext;
