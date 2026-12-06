namespace FinalDPI.Core.Engines;

public enum GuardResult
{
    /// <summary>The driver service is stopped or absent: an engine may start.</summary>
    Ready,

    /// <summary>The driver stayed in STOP_PENDING for the whole timeout: tell the user to restart Windows (spec §13).</summary>
    StuckStopPending,

    /// <summary>The driver is still running (or starting) after the timeout: another WinDivert consumer holds it.</summary>
    StillRunning,
}

/// <summary>
/// Waits until the shared <c>WinDivert</c> driver service is STOPPED or absent before an engine starts (spec §5).
/// Polls every 250 ms for up to 10 s — never a blind sleep. Purely passive: it never stops or deletes the driver,
/// because stopping a driver that still has open handles is what leaves it stuck in STOP_PENDING, and a foreign
/// WinDivert consumer must keep its driver (amendment A16).
/// </summary>
public sealed class WinDivertGuard
{
    public const string DefaultDriverServiceName = "WinDivert";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly IServiceControl _sc;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _timeout;

    public WinDivertGuard(IServiceControl sc, TimeProvider clock, TimeSpan? timeout = null, string driverServiceName = DefaultDriverServiceName)
    {
        _sc = sc ?? throw new ArgumentNullException(nameof(sc));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _timeout = timeout ?? DefaultTimeout;
        ArgumentException.ThrowIfNullOrWhiteSpace(driverServiceName);
        DriverServiceName = driverServiceName;
    }

    public string DriverServiceName { get; }

    public async Task<GuardResult> EnsureStoppedAsync(CancellationToken ct)
    {
        var deadline = _clock.GetUtcNow() + _timeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var state = _sc.Query(DriverServiceName);
            if (state is ServiceState.Absent or ServiceState.Stopped)
            {
                return GuardResult.Ready;
            }

            if (_clock.GetUtcNow() >= deadline)
            {
                return state == ServiceState.StopPending ? GuardResult.StuckStopPending : GuardResult.StillRunning;
            }

            await Task.Delay(PollInterval, _clock, ct).ConfigureAwait(false);
        }
    }
}
