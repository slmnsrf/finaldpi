using FinalDPI.Core.Engines;

namespace FinalDPI.Core.Tests.Engines.GuardFakes;

/// <summary>
/// Virtual clock: every timer created advances time by its due time and fires on the thread pool,
/// so <c>Task.Delay(d, clock)</c> completes at once with virtual time moved forward by <c>d</c>.
/// </summary>
internal sealed class AutoAdvanceClock : TimeProvider
{
    private long _ticks = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero).UtcTicks;
    private readonly long _startTicks;

    public AutoAdvanceClock() => _startTicks = _ticks;

    public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref _ticks) - _startTicks);

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FiringTimer();
        if (dueTime != Timeout.InfiniteTimeSpan)
        {
            Interlocked.Add(ref _ticks, dueTime.Ticks);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (!timer.Disposed)
                {
                    callback(state);
                }
            });
        }

        return timer;
    }

    private sealed class FiringTimer : ITimer
    {
        public volatile bool Disposed;

        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose() => Disposed = true;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Service control whose states are scripted against virtual time. Records every mutating call.</summary>
internal sealed class ScriptedServiceControl(AutoAdvanceClock clock) : IServiceControl
{
    private readonly Dictionary<string, Func<TimeSpan, ServiceState>> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public List<string> Calls { get; } = [];

    public int Queries { get; private set; }

    /// <summary>What happens on Stop: by default StopPending for 500 ms, then Stopped.</summary>
    public Func<string, TimeSpan, Func<TimeSpan, ServiceState>> OnStop { get; set; } =
        (_, stopAt) => t => t - stopAt < TimeSpan.FromMilliseconds(500) ? ServiceState.StopPending : ServiceState.Stopped;

    public HashSet<string> FailStop { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Set(string name, ServiceState state) => Script(name, _ => state);

    public void Script(string name, Func<TimeSpan, ServiceState> f)
    {
        lock (_gate)
        {
            _states[name] = f;
        }
    }

    public ServiceState Query(string name)
    {
        lock (_gate)
        {
            Queries++;
            return _states.TryGetValue(name, out var f) ? f(clock.Elapsed) : ServiceState.Absent;
        }
    }

    public void Stop(string name)
    {
        lock (_gate)
        {
            Calls.Add("stop:" + name);
            if (FailStop.Contains(name))
            {
                throw new InvalidOperationException("access denied");
            }

            _states[name] = OnStop(name, clock.Elapsed);
        }
    }

    public void Start(string name)
    {
        lock (_gate)
        {
            Calls.Add("start:" + name);
            _states[name] = _ => ServiceState.Running;
        }
    }

    public void Delete(string name)
    {
        lock (_gate)
        {
            Calls.Add("delete:" + name);
            _states.Remove(name);
        }
    }
}
