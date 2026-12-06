namespace FinalDPI.Core.Engines;

/// <summary>Coarse service/driver state. Paused and pause/continue-pending map to <see cref="Running"/> (still loaded).</summary>
public enum ServiceState
{
    Absent,
    Stopped,
    StartPending,
    StopPending,
    Running,
}

/// <summary>
/// Windows service control, abstracted so Core stays free of Windows APIs.
/// The Windows implementation is <c>FinalDPI.Service.Windows.ScServiceControl</c>.
/// </summary>
public interface IServiceControl
{
    /// <summary>Read-only query. <see cref="ServiceState.Absent"/> when the service does not exist.</summary>
    ServiceState Query(string name);

    /// <summary>Sends a stop request and returns without waiting.</summary>
    void Stop(string name);

    /// <summary>Marks the service for deletion.</summary>
    void Delete(string name);

    /// <summary>
    /// Sends a start request and returns without waiting. Used only to restart other tools FinalDPI itself stopped
    /// (amendment A16: <c>RestoreOtherTools</c>, uninstall).
    /// </summary>
    void Start(string name);
}
