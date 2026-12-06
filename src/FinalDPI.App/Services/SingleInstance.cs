namespace FinalDPI.App.Services;

/// <summary>
/// One app per Windows session (named mutex). A second launch (Start menu, installer) signals the first through a
/// named event and exits; the first reopens its window even when the tray icon is hidden (review #13).
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private const string MutexName = @"Local\FinalDPI.App.Instance";
    private const string EventName = @"Local\FinalDPI.App.Activate";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private readonly CancellationTokenSource _stop = new();

    private SingleInstance(Mutex mutex, EventWaitHandle activate)
    {
        _mutex = mutex;
        _activate = activate;
    }

    /// <summary>Returns the instance guard, or null when another instance runs (it has been signalled to show itself).</summary>
    public static SingleInstance? TryAcquire(bool signalExisting)
    {
        var mutex = new Mutex(initiallyOwned: true, MutexName, out var created);
        var activate = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);
        if (created) return new SingleInstance(mutex, activate);
        if (signalExisting) activate.Set();
        activate.Dispose();
        mutex.Dispose();
        return null;
    }

    /// <summary>Calls <paramref name="onActivate"/> (on a background thread) each time another launch signals.</summary>
    public void Listen(Action onActivate)
    {
        var thread = new Thread(() =>
        {
            var handles = new[] { _activate, _stop.Token.WaitHandle };
            while (WaitHandle.WaitAny(handles) == 0) onActivate();
        })
        {
            IsBackground = true,
            Name = "FinalDPI activation",
        };
        thread.Start();
    }

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
        }

        _mutex.Dispose();
        _activate.Dispose();
        _stop.Dispose();
    }
}
