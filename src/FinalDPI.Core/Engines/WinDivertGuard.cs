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
    private readonly Func<bool>? _isOwnDriver;
    private readonly Func<bool>? _consumersRunning;

    /// <param name="isOwnDriver">
    /// True when the loaded driver is FinalDPI's own copy (field finding: WinDivert stays loaded after our engine exits,
    /// so a running driver is not by itself a sign of another tool). Same binary, same version: our engines may share it.
    /// </param>
    public WinDivertGuard(IServiceControl sc, TimeProvider clock, TimeSpan? timeout = null, string driverServiceName = DefaultDriverServiceName, Func<bool>? isOwnDriver = null, Func<bool>? consumersRunning = null)
    {
        _sc = sc ?? throw new ArgumentNullException(nameof(sc));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _timeout = timeout ?? DefaultTimeout;
        _isOwnDriver = isOwnDriver;
        _consumersRunning = consumersRunning;
        ArgumentException.ThrowIfNullOrWhiteSpace(driverServiceName);
        DriverServiceName = driverServiceName;
    }

    public string DriverServiceName { get; }

    /// <summary>
    /// Field finding (a friend's PC): another tool's WinDivert driver stays loaded after that tool was stopped. When
    /// <c>consumersRunning</c> says no WinDivert program runs any more, the idle driver is unloaded once
    /// (<c>sc stop</c>); a driver that a running program still holds is never touched.
    /// </summary>
    public async Task<GuardResult> EnsureStoppedAsync(CancellationToken ct)
    {
        var deadline = _clock.GetUtcNow() + _timeout;
        var stopRequested = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var state = _sc.Query(DriverServiceName);
            if (state is ServiceState.Absent or ServiceState.Stopped)
            {
                return GuardResult.Ready;
            }

            if (state is ServiceState.Running && _isOwnDriver?.Invoke() == true)
            {
                return GuardResult.Ready;
            }

            if (state is ServiceState.Running && !stopRequested && _consumersRunning?.Invoke() == false)
            {
                stopRequested = true;
                try
                {
                    _sc.Stop(DriverServiceName);
                }
                catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    // Not stoppable now: keep polling; the timeout reports StillRunning.
                }
            }

            if (_clock.GetUtcNow() >= deadline)
            {
                return state == ServiceState.StopPending ? GuardResult.StuckStopPending : GuardResult.StillRunning;
            }

            await Task.Delay(PollInterval, _clock, ct).ConfigureAwait(false);
        }
    }
}
