using FinalDPI.Core.Dns;

namespace FinalDPI.Core.Testing;

/// <summary>
/// DNS inside selection (A14), implemented by the service on top of <see cref="DnsManager"/> so the runner never touches
/// adapters itself. Called only when the user's setting is <see cref="DnsChoice.Automatic"/> and the baseline shows
/// redirection (<see cref="Probing.ProbeFailures.Poisoned"/>) — a resolver timeout is not redirection evidence — or the
/// system DNS is broken (<see cref="Probing.NetworkCondition.SystemDnsBroken"/>).
/// </summary>
public interface IDnsStep
{
    /// <summary>
    /// Applies the Automatic policy's choice (encrypted DNS, spec §11): verifies the resolver, switches adapters.
    /// Returns the DNS now in effect: the new choice, or <paramref name="current"/> if nothing changed (e.g. the
    /// resolver failed and adapters were left alone).
    /// </summary>
    Task<DnsChoice> ApplyAutomaticAsync(DnsChoice current, CancellationToken ct);

    /// <summary>Puts DNS back to <paramref name="committed"/> (<see cref="DnsChoice.Keep"/> = the user's original settings).</summary>
    Task RestoreAsync(DnsChoice committed, CancellationToken ct);
}
