namespace FinalDPI.Core.Lists;

/// <summary>
/// The five per-generation files, each sorted ordinally and free of duplicates. See <see cref="GenerationWriter"/>.
/// </summary>
/// <param name="Hosts">Bypass hosts (<c>hosts.txt</c>); <c>^host</c> = exact match.</param>
/// <param name="HostsExclude">Whitelisted hosts (<c>hosts-exclude.txt</c>).</param>
/// <param name="Ips">Bypass addresses/networks (<c>ips.txt</c>).</param>
/// <param name="IpsExclude">Whitelisted addresses/networks (<c>ips-exclude.txt</c>).</param>
public sealed record CompiledLists(
    IReadOnlyList<string> Hosts,
    IReadOnlyList<string> HostsExclude,
    IReadOnlyList<string> Ips,
    IReadOnlyList<string> IpsExclude)
{
    /// <summary>Nothing listed.</summary>
    public static CompiledLists Empty { get; } = new([], [], [], []);

    /// <summary>
    /// Addresses of whitelisted host names (<c>ips-soft-exclude.txt</c>, amendment A4). The engine skips a
    /// connection whose host is unknown (no readable SNI/Host) and whose address is here, even when the address
    /// is in <see cref="Ips"/>; connections with a known, listed host are unaffected. Empty unless set with
    /// <see cref="WithSoftExcludes"/>.
    /// </summary>
    public IReadOnlyList<string> IpsSoftExclude { get; init; } = [];

    /// <summary>
    /// Returns a copy whose <see cref="IpsSoftExclude"/> holds <paramref name="ips"/>, normalised, de-duplicated and
    /// sorted. Core does no DNS: the service resolves <see cref="ListCompiler.WhitelistHostsToResolve"/> (A and AAAA)
    /// with every generation and every 30 minutes and passes the addresses in here.
    /// </summary>
    /// <exception cref="ArgumentException">An item is not an IP address or CIDR network.</exception>
    public CompiledLists WithSoftExcludes(IEnumerable<string> ips)
    {
        ArgumentNullException.ThrowIfNull(ips);
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ip in ips)
        {
            var entry = EntryParser.Parse(ip).Entry;
            if (entry is null || !entry.IsIp)
            {
                throw new ArgumentException($"Not an IP address or network: '{ip}'.", nameof(ips));
            }

            set.Add(entry.Value);
        }

        return this with { IpsSoftExclude = ListCompiler.Sorted(set) };
    }
}

/// <summary>Turns a <see cref="ListState"/> into the engine-facing <see cref="CompiledLists"/>.</summary>
public static class ListCompiler
{
    /// <summary>
    /// Compiles enabled groups into include lists and the whitelist into exclude lists. Host entries go to the host
    /// files, IP/CIDR entries to the IP files. Duplicates across groups collapse; <c>^host</c> is dropped when
    /// <c>host</c> itself (which already covers it) is listed. Include entries the whitelist covers are kept: the
    /// engines give exclusions priority. Output is sorted ordinally.
    /// </summary>
    /// <param name="state">Current list state.</param>
    /// <param name="builtIn">Entries for built-in groups (Discord, Roblox, Adult); only called for enabled ones.</param>
    public static CompiledLists Compile(ListState state, Func<GroupId, IEnumerable<Entry>> builtIn)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(builtIn);

        var hosts = new HashSet<string>(StringComparer.Ordinal);
        var ips = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in state.Groups)
        {
            if (!group.Enabled)
            {
                continue;
            }

            var entries = group.IsBuiltIn ? builtIn(group.Id) : group.Entries;
            foreach (var e in entries)
            {
                (e.IsHost ? hosts : ips).Add(e.Value);
            }
        }

        hosts.RemoveWhere(h => h[0] == '^' && hosts.Contains(h[1..]));

        var hostsExclude = new HashSet<string>(StringComparer.Ordinal);
        var ipsExclude = new HashSet<string>(StringComparer.Ordinal);
        foreach (var w in state.Whitelist)
        {
            (w.IsHost ? hostsExclude : ipsExclude).Add(w.Value);
        }

        hostsExclude.RemoveWhere(h => h[0] == '^' && hostsExclude.Contains(h[1..]));

        return new CompiledLists(Sorted(hosts), Sorted(hostsExclude), Sorted(ips), Sorted(ipsExclude));
    }

    /// <summary>
    /// Host names (without <c>^</c>) on the whitelist, sorted and unique: what the service resolves into
    /// <see cref="CompiledLists.IpsSoftExclude"/>.
    /// </summary>
    public static IReadOnlyList<string> WhitelistHostsToResolve(ListState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return Sorted(state.Whitelist.Where(e => e.IsHost).Select(e => e.HostName).ToHashSet(StringComparer.Ordinal));
    }

    internal static string[] Sorted(HashSet<string> set)
    {
        var array = new string[set.Count];
        set.CopyTo(array);
        Array.Sort(array, StringComparer.Ordinal);
        return array;
    }
}
