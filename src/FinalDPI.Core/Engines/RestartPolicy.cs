namespace FinalDPI.Core.Engines;

/// <summary>
/// Crash back-off for the supervised engine (spec §13): restart after 1 s, 5 s, then 15 s; give up after
/// <see cref="MaxExitsInWindow"/> unexpected exits within <see cref="Window"/>. Not thread-safe; owned by the supervisor.
/// </summary>
public sealed class RestartPolicy
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    public const int MaxExitsInWindow = 3;

    private static readonly TimeSpan[] Delays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];

    private readonly TimeProvider _clock;
    private readonly Queue<DateTimeOffset> _exits = new();

    public RestartPolicy(TimeProvider clock) => _clock = clock;

    /// <summary>Records an unexpected engine exit now.</summary>
    public void RecordExit()
    {
        Prune();
        _exits.Enqueue(_clock.GetUtcNow());
    }

    /// <summary>Unexpected exits within the last <see cref="Window"/>.</summary>
    public int ExitsInWindow
    {
        get
        {
            Prune();
            return _exits.Count;
        }
    }

    /// <summary>True when the engine crashed <see cref="MaxExitsInWindow"/> times within <see cref="Window"/>: stop, restore, report.</summary>
    public bool ShouldGiveUp => ExitsInWindow >= MaxExitsInWindow;

    /// <summary>Wait before the next restart: zero with no recent exit, then 1 s, 5 s, 15 s (capped).</summary>
    public TimeSpan NextDelay
    {
        get
        {
            int n = ExitsInWindow;
            return n == 0 ? TimeSpan.Zero : Delays[Math.Min(n, Delays.Length) - 1];
        }
    }

    /// <summary>Forget past exits, e.g. after a deliberate engine switch.</summary>
    public void Reset() => _exits.Clear();

    private void Prune()
    {
        var cutoff = _clock.GetUtcNow() - Window;
        while (_exits.Count > 0 && _exits.Peek() < cutoff)
            _exits.Dequeue();
    }
}
