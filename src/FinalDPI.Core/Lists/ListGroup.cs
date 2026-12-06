namespace FinalDPI.Core.Lists;

/// <summary>Bypass-list groups (spec §9, §9a). Order is the display order.</summary>
public enum GroupId
{
    /// <summary>Built-in Discord domains (<c>data/lists/discord.txt</c>).</summary>
    Discord,

    /// <summary>Built-in Roblox domains (<c>data/lists/roblox.txt</c>).</summary>
    Roblox,

    /// <summary>OISD NSFW list, maintained upstream (see <see cref="AdultListUpdater"/>). Off by default.</summary>
    Adult,

    /// <summary>The user's own entries ("Sitelerim").</summary>
    Mine,

    /// <summary>Hosts added by auto-add detection ("Otomatik eklenenler"), with the date added.</summary>
    AutoAdded,
}

/// <summary>
/// One bypass group. For built-in groups (<see cref="GroupId.Discord"/>, <see cref="GroupId.Roblox"/>,
/// <see cref="GroupId.Adult"/>) only <see cref="Enabled"/> is stored; their entries come from data files and
/// <see cref="Entries"/> is empty. <see cref="GroupId.Mine"/> and <see cref="GroupId.AutoAdded"/> store their entries.
/// </summary>
/// <param name="Id">Group id.</param>
/// <param name="Enabled">Whether the group is compiled into the bypass list.</param>
/// <param name="Entries">Stored entries (user groups only).</param>
/// <param name="AddedAt">When each entry was added, keyed by canonical <see cref="Entry.Value"/>.</param>
public sealed record ListGroup(
    GroupId Id,
    bool Enabled,
    IReadOnlyList<Entry> Entries,
    IReadOnlyDictionary<string, DateTimeOffset>? AddedAt = null)
{
    /// <summary>True for groups whose entries come from data files rather than the store.</summary>
    public bool IsBuiltIn => IsBuiltInGroup(Id);

    /// <summary>True for <see cref="GroupId.Discord"/>, <see cref="GroupId.Roblox"/> and <see cref="GroupId.Adult"/>.</summary>
    public static bool IsBuiltInGroup(GroupId id) => id is GroupId.Discord or GroupId.Roblox or GroupId.Adult;
}
