using System.Net;
using System.Net.Sockets;
using FinalDPI.Core.Engines;
using FinalDPI.Core.Ipc;
using FinalDPI.Core.Lists;
using FinalDPI.Core.Presets;
using Microsoft.Extensions.Logging;

namespace FinalDPI.Service;

// Lists (spec §9, §9a, amendments A4, A5, A6, A8): edits, generations, engine acknowledgement, auto-add.
public sealed partial class Supervisor
{
    public static readonly TimeSpan WhitelistRefreshInterval = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan AdultCheckInterval = TimeSpan.FromHours(1);

    private readonly object _ackGate = new();
    private readonly List<(int Generation, TaskCompletionSource Done)> _ackWaiters = [];
    private readonly Dictionary<string, string[]> _resolved = new(StringComparer.Ordinal);
    private int _lastAckedGeneration;
    private CompiledLists? _zapretFiles;
    private CompiledLists? _lastCompiled;
    private bool _applyPending;

    // ------------------------------------------------------------------ pipe: lists

    public Task<ListsSnapshot> GetListsAsync(CancellationToken ct)
    {
        var lists = _lists;
        var groups = lists.Groups.Select(g => g.IsBuiltIn
                ? new ListGroupView(g.Id, g.Enabled, SafeCount(g.Id), [])
                : new ListGroupView(g.Id, g.Enabled, g.Entries.Count, g.Entries.Select(e => View(g, e)).ToList()))
            .ToList();
        var whitelist = lists.Whitelist.Select(e => new ListEntryView(e.Value, e.Kind)).ToList();
        return Task.FromResult(new ListsSnapshot(groups, whitelist, lists.Revision));
    }

    private static ListEntryView View(ListGroup g, Entry e) =>
        new(e.Value, e.Kind, g.AddedAt is not null && g.AddedAt.TryGetValue(e.Value, out var at) ? at : null);

    public Task<RevisionResult> SetGroupAsync(SetGroupParams p, CancellationToken ct) =>
        Mutate(() => Task.FromResult(new RevisionResult(Edit(s => _listStore.SetEnabled(s, p.Group, p.Enabled)))), ct);

    public Task<AddEntriesResult> AddEntriesAsync(AddEntriesParams p, CancellationToken ct)
    {
        if (ListGroup.IsBuiltInGroup(p.Group) || p.Text is null)
        {
            throw new IpcException(IpcErrors.BadRequest);
        }

        return Mutate(() =>
        {
            var added = new List<string>();
            var present = new List<string>();
            var rejected = new List<RejectedLine>();
            var whitelisted = new List<WhitelistedLine>();
            var next = _lists;
            foreach (var r in EntryParser.ParseMany(p.Text))
            {
                if (r.Entry is not { } entry)
                {
                    rejected.Add(new RejectedLine(r.Input, r.Error ?? ParseError.NotADomainOrIp));
                    continue;
                }

                if (next.Group(p.Group).Entries.Contains(entry))
                {
                    present.Add(entry.Value);
                }
                else if (next.FindWhitelistCover(entry) is { } cover)
                {
                    whitelisted.Add(new WhitelistedLine(entry.Value, cover.Value));
                }
                else
                {
                    next = _listStore.AddEntry(next, p.Group, entry);
                    added.Add(entry.Value);
                }
            }

            var revision = Commit(next);
            return Task.FromResult(new AddEntriesResult(added, present, rejected, whitelisted, revision));
        }, ct);
    }

    public Task<RevisionResult> RemoveEntryAsync(RemoveEntryParams p, CancellationToken ct)
    {
        if (ListGroup.IsBuiltInGroup(p.Group))
        {
            throw new IpcException(IpcErrors.BadRequest);
        }

        return Mutate(() =>
        {
            var before = _lists;
            var revision = Edit(s => _listStore.RemoveEntry(s, p.Group, p.Value));
            if (p.Group == GroupId.AutoAdded)
            {
                PruneZapretAutoFile(before.Group(GroupId.AutoAdded).Entries.Except(_lists.Group(GroupId.AutoAdded).Entries));
            }

            return Task.FromResult(new RevisionResult(revision));
        }, ct);
    }

    public Task<AddEntriesResult> AddWhitelistAsync(AddWhitelistParams p, CancellationToken ct)
    {
        if (p.Text is null)
        {
            throw new IpcException(IpcErrors.BadRequest);
        }

        return Mutate(() =>
        {
            var added = new List<string>();
            var present = new List<string>();
            var rejected = new List<RejectedLine>();
            var next = _lists;
            foreach (var r in EntryParser.ParseMany(p.Text))
            {
                if (r.Entry is not { } entry)
                {
                    rejected.Add(new RejectedLine(r.Input, r.Error ?? ParseError.NotADomainOrIp));
                }
                else if (next.Whitelist.Contains(entry))
                {
                    present.Add(entry.Value);
                }
                else
                {
                    next = _listStore.AddWhitelist(next, entry);
                    added.Add(entry.Value);
                }
            }

            var revision = Commit(next);
            return Task.FromResult(new AddEntriesResult(added, present, rejected, [], revision));
        }, ct);
    }

    public Task<RevisionResult> RemoveWhitelistAsync(RemoveWhitelistParams p, CancellationToken ct) =>
        Mutate(() => Task.FromResult(new RevisionResult(Edit(s => _listStore.RemoveWhitelist(s, p.Value)))), ct);

    public Task<RevisionResult> MoveToWhitelistAsync(MoveToWhitelistParams p, CancellationToken ct)
    {
        if (ListGroup.IsBuiltInGroup(p.Group))
        {
            throw new IpcException(IpcErrors.BadRequest);
        }

        return Mutate(() =>
        {
            ListState next;
            try
            {
                next = _listStore.MoveToWhitelist(_lists, p.Group, p.Value);
            }
            catch (ArgumentException)
            {
                throw new IpcException(IpcErrors.NotFound);
            }

            return Task.FromResult(new RevisionResult(Commit(next)));
        }, ct);
    }

    /// <summary>Applies a pure <see cref="ListStore"/> edit and commits it. Inside the queue.</summary>
    private long Edit(Func<ListState, ListState> edit) => Commit(edit(_lists));

    /// <summary>
    /// Saves a changed list state as a new revision, announces "Uygulanıyor…" and queues the generation (A5). The pipe
    /// call returns now; <c>ListsApplied</c> events follow. Unchanged states (same instance) do nothing.
    /// </summary>
    private long Commit(ListState next)
    {
        if (ReferenceEquals(next, _lists))
        {
            return _lists.Revision;
        }

        _listStore.Save(next);
        _lists = next;
        _sink.PublishListsApplied(new ListsAppliedEvent(next.Revision, ListsApplyState.Applying));
        var revision = next.Revision;
        Enqueue(() => ApplyListsAsync(revision));
        return revision;
    }

    // ------------------------------------------------------------------ generations

    /// <summary>
    /// Compiles the lists into a new generation (A4 soft excludes included), syncs Zapret2's fixed files, and reports the
    /// revision: fork running → "Uygulandı" when it prints <c>lists loaded: generation G</c> (G or later) within the ack
    /// timeout, else "uygulanamadı"; Zapret2 running → winws2 is restarted so the new files are certainly in effect (A5:
    /// its lazy per-file reload gives no reliable evidence) and "Uygulandı" follows a successful restart; no bypass engine
    /// (off, paused, observe-only) → "Kaydedildi". <paramref name="revision"/> null = internal regeneration, no events.
    /// Deferred while a test runs (the outcome handler re-applies). Inside the queue.
    /// </summary>
    private async Task ApplyListsAsync(long? revision)
    {
        if (_testing)
        {
            _applyPending = true;
            return;
        }

        if (revision is not null && revision < _lists.Revision)
        {
            return; // a later edit is queued and covers this one; "Uygulandı" for revision R covers every R' ≤ R
        }

        int generation;
        try
        {
            var compiled = await CompileAsync().ConfigureAwait(false);
            generation = _writer.Write(compiled);
            _writer.SyncZapretFiles(_zapretFiles ?? CompiledLists.Empty, compiled);
            _zapretFiles = compiled;
            _lastCompiled = compiled;
            LastGeneration = generation;
            _log.LogInformation("Lists: generation {Generation} (revision {Revision}): {Hosts} hosts, {Ips} ips, {Excl} excluded hosts",
                generation, _lists.Revision, compiled.Hosts.Count, compiled.Ips.Count, compiled.HostsExclude.Count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            _log.LogError(ex, "Writing list generation failed");
            if (revision is { } failedRevision)
            {
                _sink.PublishListsApplied(new ListsAppliedEvent(failedRevision, ListsApplyState.Failed));
            }

            return;
        }

        if (revision is not { } rev)
        {
            return;
        }

        var run = _running;
        if (run is null || run.Observe || !Engine(run.Candidate.Engine).IsRunning)
        {
            _sink.PublishListsApplied(new ListsAppliedEvent(rev, ListsApplyState.Saved));
            return;
        }

        if (run.Candidate.Engine == EngineKind.GoodbyeDpi)
        {
            var ack = WaitForGenerationAsync(generation);
            _ = ReportAckAsync(ack, rev);
            return;
        }

        // Zapret2 (A5 fallback): restart winws2 on the new files.
        var restarted = await RestartRunningEngineAsync().ConfigureAwait(false);
        _sink.PublishListsApplied(new ListsAppliedEvent(rev, restarted ? ListsApplyState.Applied : ListsApplyState.Failed));
    }

    private async Task ReportAckAsync(Task<bool> ack, long revision)
    {
        var ok = await ack.ConfigureAwait(false);
        if (!ok)
        {
            _log.LogWarning("Engine did not acknowledge list revision {Revision} in time", revision);
        }

        _sink.PublishListsApplied(new ListsAppliedEvent(revision, ok ? ListsApplyState.Applied : ListsApplyState.Failed));
    }

    /// <summary>True when the fork acknowledges <paramref name="generation"/> or a later one within the ack timeout.</summary>
    private async Task<bool> WaitForGenerationAsync(int generation)
    {
        TaskCompletionSource done;
        lock (_ackGate)
        {
            if (_lastAckedGeneration >= generation)
            {
                return true;
            }

            done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ackWaiters.Add((generation, done));
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        try
        {
            var timeout = Task.Delay(_d.ListsAckTimeout, _clock, cts.Token);
            var first = await Task.WhenAny(done.Task, timeout).ConfigureAwait(false);
            return first == done.Task;
        }
        finally
        {
            await cts.CancelAsync().ConfigureAwait(false);
            lock (_ackGate)
            {
                _ackWaiters.RemoveAll(w => w.Done == done);
            }
        }
    }

    private void OnListsLoaded(int generation)
    {
        lock (_ackGate)
        {
            _lastAckedGeneration = Math.Max(_lastAckedGeneration, generation);
            foreach (var w in _ackWaiters.Where(w => w.Generation <= generation))
            {
                w.Done.TrySetResult();
            }
        }
    }

    /// <summary>Stops and restarts the running engine (same candidate, same options). Inside the queue.</summary>
    private async Task<bool> RestartRunningEngineAsync()
    {
        if (_running is not { } run)
        {
            return false;
        }

        await ReconcileEngineAsync(force: true).ConfigureAwait(false);
        return _running == run && Engine(run.Candidate.Engine).IsRunning;
    }

    private async Task<CompiledLists> CompileAsync()
    {
        var lists = _lists;
        var compiled = ListCompiler.Compile(lists, id => _d.BuiltIns.Get(id));
        var hosts = ListCompiler.WhitelistHostsToResolve(lists);
        if (hosts.Count == 0)
        {
            return compiled;
        }

        await ResolveAsync(hosts).ConfigureAwait(false);
        var ips = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in hosts)
        {
            if (_resolved.TryGetValue(h, out var addresses))
            {
                ips.UnionWith(addresses);
            }
        }

        return compiled.WithSoftExcludes(ips);
    }

    /// <summary>A4: A/AAAA of whitelisted hosts, within <see cref="SupervisorDeps.WhitelistResolveBudget"/>; misses keep the cache.</summary>
    private async Task ResolveAsync(IReadOnlyList<string> hosts)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        cts.CancelAfter(_d.WhitelistResolveBudget);
        var lookups = hosts.Select(async h =>
        {
            try
            {
                var addresses = await _d.ResolveHost(h, cts.Token).WaitAsync(cts.Token).ConfigureAwait(false);
                return (Host: h, Addresses: Usable(addresses));
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException)
            {
                return (Host: h, Addresses: (string[]?)null);
            }
        });
        foreach (var (host, addresses) in await Task.WhenAll(lookups).ConfigureAwait(false))
        {
            if (addresses is not null)
            {
                _resolved[host] = addresses;
            }
        }
    }

    private static string[] Usable(IPAddress[] addresses) =>
        addresses
            .Where(a => !IPAddress.IsLoopback(a) && !a.Equals(IPAddress.Any) && !a.Equals(IPAddress.IPv6Any)
                        && !a.IsIPv6LinkLocal && a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
            .Select(a => (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString())
            .Where(s => EntryParser.Parse(s).Entry is { IsIp: true })
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <summary>Every 30 minutes (A4): re-resolve the whitelist; a changed answer writes a new generation.</summary>
    private async Task RefreshWhitelistAsync()
    {
        var hosts = ListCompiler.WhitelistHostsToResolve(_lists);
        if (hosts.Count == 0)
        {
            return;
        }

        await _queue.RunAsync(async () =>
        {
            var before = _lastCompiled?.IpsSoftExclude;
            var compiled = await CompileAsync().ConfigureAwait(false);
            if (before is null || !before.SequenceEqual(compiled.IpsSoftExclude))
            {
                await ApplyListsAsync(revision: null).ConfigureAwait(false);
            }
        }, _stopping.Token).ConfigureAwait(false);
    }

    /// <summary>Hourly: refresh the adult list when due (daily, spec §9) while the group is on; regenerate when it changed.</summary>
    private async Task RefreshAdultAsync()
    {
        if (!_lists.Group(GroupId.Adult).Enabled)
        {
            return;
        }

        if (await _d.BuiltIns.RefreshAdultIfDueAsync(_stopping.Token).ConfigureAwait(false))
        {
            _log.LogInformation("Adult list refreshed");
            await _queue.RunAsync(async () =>
            {
                await ApplyListsAsync(revision: null).ConfigureAwait(false);
                Publish();
            }, _stopping.Token).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ Zapret2 files

    private string ZapretAutoFile => EngineArgs.ZapretListPath(new EnginePaths(_d.Paths.Zapret2Dir, _d.Paths.ListsDir), EngineArgs.ZapretAutoHosts);

    /// <summary>Zapret2 needs every list file to exist at start-up; the auto-host file is watched for new hosts (spec §9a).</summary>
    private void PrepareZapret()
    {
        if (_zapretFiles is null && _lastCompiled is { } compiled)
        {
            _writer.SyncZapretFiles(CompiledLists.Empty, compiled);
            _zapretFiles = compiled;
        }

        var auto = ZapretAutoFile;
        Directory.CreateDirectory(Path.GetDirectoryName(auto)!);
        if (!File.Exists(auto))
        {
            File.WriteAllText(auto, "");
        }

        _autoAdd.WatchZapretFile(auto);
    }

    /// <summary>Removed auto-added hosts also leave Zapret2's own auto list, or it would keep bypassing them.</summary>
    private void PruneZapretAutoFile(IEnumerable<Entry> removed)
    {
        var hosts = removed.Select(e => e.HostName).ToHashSet(StringComparer.Ordinal);
        var path = ZapretAutoFile;
        if (hosts.Count == 0 || !File.Exists(path))
        {
            return;
        }

        try
        {
            var kept = File.ReadAllLines(path).Where(l => !hosts.Contains(l.Trim().ToLowerInvariant())).ToList();
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, kept.Count == 0 ? "" : string.Join('\n', kept) + "\n");
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Could not prune {File}", path);
        }
    }

    // ------------------------------------------------------------------ auto-add

    /// <summary>
    /// One auto-add batch (A8): every host not whitelisted and not already in the group joins "Otomatik eklenenler" with
    /// today's date, as one revision and one generation, then one coalesced notification ("3 site otomatik eklendi").
    /// </summary>
    private Task FlushAutoAddedAsync(IReadOnlyList<Entry> batch) =>
        _queue.RunAsync(async () =>
        {
            if (!_settings.AutoAddEnabled)
            {
                return;
            }

            var next = _lists;
            var added = new List<string>();
            foreach (var e in batch)
            {
                var after = _listStore.AddEntry(next, GroupId.AutoAdded, e);
                if (!ReferenceEquals(after, next))
                {
                    added.Add(e.Value);
                    next = after;
                }
            }

            if (added.Count == 0)
            {
                return;
            }

            _listStore.Save(next);
            _lists = next;
            _log.LogInformation("Auto-added {Count} site(s)", added.Count);
            await ApplyListsAsync(revision: null).ConfigureAwait(false);
            _sink.PublishAutoAdded(new AutoAddedEvent(added, added.Count));
            Publish();
        }, _stopping.Token);
}
