namespace FinalDPI.Core.Lists;

/// <summary>
/// Immutable snapshot of all list settings: bypass groups, the whitelist ("Asla dokunma",
/// which wins over every group) and a revision that <see cref="ListStore"/> increments on every change.
/// The service reports the revision over the pipe so the UI can match "Uygulandı" to an edit.
/// </summary>
/// <param name="Groups">All five groups, in <see cref="GroupId"/> order.</param>
/// <param name="Whitelist">Entries never touched, whatever group lists them.</param>
/// <param name="Revision">Monotonic change counter; persisted.</param>
public sealed record ListState(IReadOnlyList<ListGroup> Groups, IReadOnlyList<Entry> Whitelist, long Revision = 0)
{
    /// <summary>Defaults: Discord, Roblox, Mine and AutoAdded enabled; Adult disabled; nothing stored; revision 0.</summary>
    public static ListState Default { get; } = new(
        [
            new ListGroup(GroupId.Discord, true, []),
            new ListGroup(GroupId.Roblox, true, []),
            new ListGroup(GroupId.Adult, false, []),
            new ListGroup(GroupId.Mine, true, []),
            new ListGroup(GroupId.AutoAdded, true, []),
        ],
        []);

    /// <summary>The group with the given id.</summary>
    /// <exception cref="KeyNotFoundException">The state lacks that group.</exception>
    public ListGroup Group(GroupId id) =>
        Groups.FirstOrDefault(g => g.Id == id) ?? throw new KeyNotFoundException($"Group {id} missing from list state.");

    /// <summary>
    /// The whitelist entry that covers <paramref name="entry"/> (same value, parent domain, or containing network),
    /// or null. Lets the UI explain "Eklenmedi · üst alan adı Asla dokunma listesinde."
    /// </summary>
    public Entry? FindWhitelistCover(Entry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        foreach (var w in Whitelist)
        {
            if (w.Covers(entry))
            {
                return w;
            }
        }

        return null;
    }
}
