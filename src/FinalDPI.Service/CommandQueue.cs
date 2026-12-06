namespace FinalDPI.Service;

/// <summary>
/// The supervisor's single mutation queue (plan Task 17, A13): work items run one at a time, in arrival order
/// (<see cref="SemaphoreSlim"/> releases async waiters first-in, first-out). Never await <see cref="RunAsync{T}"/> from
/// inside a work item: it would wait for itself. Fire-and-forget enqueues from inside a work item are fine.
/// </summary>
public sealed class CommandQueue : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<T> RunAsync<T>(Func<Task<T>> work, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task RunAsync(Func<Task> work, CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            await work().ConfigureAwait(false);
            return true;
        }, ct);

    public void Dispose() => _gate.Dispose();
}
