using FinalDPI.Core.Engines;
using FinalDPI.Core.Presets;

namespace FinalDPI.Core.Testing;

public enum ReadinessResult
{
    Ready,

    /// <summary>The engine kept running but never acknowledged its lists in time.</summary>
    NoAck,

    /// <summary>The engine exited before it counted as ready.</summary>
    Exited,
}

/// <summary>When a freshly started engine counts as ready (A5). One strategy per <see cref="EngineKind"/>.</summary>
public interface IReadinessStrategy
{
    /// <summary>Subscribes to <paramref name="engine"/>. Call before <see cref="IEngine.StartAsync"/> so no event is missed.</summary>
    IReadinessWait Begin(IEngine engine, TimeProvider clock);
}

public interface IReadinessWait : IDisposable
{
    /// <summary>Call after <see cref="IEngine.StartAsync"/>; the time window starts here.</summary>
    Task<ReadinessResult> WaitAsync(CancellationToken ct);
}

/// <summary>Default readiness strategies.</summary>
public static class EngineReadiness
{
    /// <summary>Fork: must print <c>lists loaded: generation G</c> within 5 s.</summary>
    public static readonly TimeSpan ForkAckTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Zapret2: loads lists lazily (on the first matching packet), so it is ready once it ran 1.5 s without exiting.</summary>
    public static readonly TimeSpan Zapret2StableWindow = TimeSpan.FromSeconds(1.5);

    public static IReadinessStrategy For(EngineKind kind) => kind switch
    {
        EngineKind.GoodbyeDpi => new AckReadiness(ForkAckTimeout),
        EngineKind.Zapret2 => new StableRunReadiness(Zapret2StableWindow),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}

/// <summary>Ready on <see cref="ListsLoaded"/> within <c>timeout</c>; <see cref="Exited"/> first → Exited; else NoAck.</summary>
public sealed class AckReadiness(TimeSpan timeout) : IReadinessStrategy
{
    public TimeSpan Timeout { get; } = timeout;

    public IReadinessWait Begin(IEngine engine, TimeProvider clock) => new EventWait(engine, clock, Timeout, needsAck: true);
}

/// <summary>Ready when the engine is still running after <c>window</c>; an <see cref="Exited"/> event first → Exited.</summary>
public sealed class StableRunReadiness(TimeSpan window) : IReadinessStrategy
{
    public TimeSpan Window { get; } = window;

    public IReadinessWait Begin(IEngine engine, TimeProvider clock) => new EventWait(engine, clock, Window, needsAck: false);
}

internal sealed class EventWait : IReadinessWait
{
    private readonly IEngine _engine;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _window;
    private readonly bool _needsAck;
    private readonly TaskCompletionSource<ReadinessResult> _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public EventWait(IEngine engine, TimeProvider clock, TimeSpan window, bool needsAck)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _window = window;
        _needsAck = needsAck;
        _engine.Event += OnEvent;
    }

    public async Task<ReadinessResult> WaitAsync(CancellationToken ct)
    {
        if (_settled.Task.IsCompleted)
            return _settled.Task.Result;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var delay = Task.Delay(_window, _clock, cts.Token);
            var first = await Task.WhenAny(_settled.Task, delay).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (first == _settled.Task || _settled.Task.IsCompleted)
                return _settled.Task.Result;
            if (_needsAck)
                return ReadinessResult.NoAck;
            return _engine.IsRunning ? ReadinessResult.Ready : ReadinessResult.Exited;
        }
        finally
        {
            cts.Cancel();
        }
    }

    public void Dispose() => _engine.Event -= OnEvent;

    private void OnEvent(EngineEvent e)
    {
        switch (e)
        {
            case ListsLoaded when _needsAck:
                _settled.TrySetResult(ReadinessResult.Ready);
                break;
            case Exited:
                _settled.TrySetResult(ReadinessResult.Exited);
                break;
        }
    }
}
