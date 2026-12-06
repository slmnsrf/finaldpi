using FinalDPI.Core.Lists;

namespace FinalDPI.Service;

/// <summary>
/// Collects auto-add detections (spec §9a) from both engines and hands them over in batches (A8: one notification,
/// one generation per 10 s window): the fork's <c>autohost &lt;host&gt;</c> lines (<see cref="OnHost"/>) and new lines in
/// Zapret2's <c>--hostlist-auto</c> file (<see cref="ScanZapretFile"/>, driven by a <see cref="FileSystemWatcher"/> from
/// <see cref="WatchZapretFile"/>). Hosts are validated with <see cref="EntryParser"/> here; whether they are added
/// (not whitelisted, not already listed) is decided by the supervisor when the batch is flushed. Thread-safe.
/// </summary>
public sealed class AutoAddWatcher : IDisposable
{
    public static readonly TimeSpan DefaultCoalesceWindow = TimeSpan.FromSeconds(10);

    private readonly Func<IReadOnlyList<Entry>, Task> _flush;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _window;
    private readonly object _gate = new();
    private readonly List<Entry> _pending = [];
    private ITimer? _timer;
    private FileSystemWatcher? _watcher;
    private string? _watchedFile;
    private bool _disposed;

    /// <param name="flush">Receives each batch (distinct entries, arrival order) once the window closes.</param>
    public AutoAddWatcher(Func<IReadOnlyList<Entry>, Task> flush, TimeProvider clock, TimeSpan? window = null)
    {
        _flush = flush ?? throw new ArgumentNullException(nameof(flush));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _window = window ?? DefaultCoalesceWindow;
    }

    /// <summary>Raised when a flush throws (logged by the supervisor).</summary>
    public event Action<Exception>? FlushFailed;

    /// <summary>Hosts waiting for the window to close.</summary>
    public int PendingCount
    {
        get { lock (_gate) return _pending.Count; }
    }

    /// <summary>One detected host. Invalid names (and IPs) are ignored. Returns true when it was queued.</summary>
    public bool OnHost(string host)
    {
        var entry = string.IsNullOrWhiteSpace(host) ? null : EntryParser.Parse(host.Trim()).Entry;
        if (entry is null || entry.Kind != EntryKind.Domain)
        {
            return false;
        }

        lock (_gate)
        {
            if (_disposed || _pending.Contains(entry))
            {
                return false;
            }

            _pending.Add(entry);
            _timer ??= _clock.CreateTimer(_ => _ = FlushAsync(), null, _window, Timeout.InfiniteTimeSpan);
        }

        return true;
    }

    /// <summary>Reads Zapret2's auto-host file and queues every host in it (the flush ignores those already added).</summary>
    public int ScanZapretFile(string path)
    {
        string[] lines;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            lines = reader.ReadToEnd().Split('\n');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        var queued = 0;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (OnHost(line))
            {
                queued++;
            }
        }

        return queued;
    }

    /// <summary>Watches Zapret2's auto-host file; changes trigger <see cref="ScanZapretFile"/>.</summary>
    public void WatchZapretFile(string path)
    {
        lock (_gate)
        {
            if (_disposed || string.Equals(_watchedFile, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _watcher?.Dispose();
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            var watcher = new FileSystemWatcher(dir, Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            };
            watcher.Changed += (_, _) => ScanZapretFile(path);
            watcher.Created += (_, _) => ScanZapretFile(path);
            watcher.Renamed += (_, _) => ScanZapretFile(path);
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
            _watchedFile = path;
        }
    }

    /// <summary>Hands the pending batch to the flush callback now (also used when the window timer fires).</summary>
    public async Task FlushAsync()
    {
        List<Entry> batch;
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            if (_pending.Count == 0)
            {
                return;
            }

            batch = [.. _pending];
            _pending.Clear();
        }

        try
        {
            await _flush(batch).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FlushFailed?.Invoke(ex);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
            _watcher?.Dispose();
            _watcher = null;
            _pending.Clear();
        }
    }
}
