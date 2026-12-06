using FinalDPI.Core.Dns;
using FinalDPI.Core.Testing;

namespace FinalDPI.Service;

/// <summary>
/// The test runner's DNS step (A14) on top of <see cref="DnsManager"/>. The Automatic policy turns on encrypted DNS with
/// Cloudflare when the baseline shows redirection (spec §11) or the system DNS is broken; any failure leaves DNS as it was (DnsManager never leaves
/// adapters half-switched). <see cref="RestoreAsync"/> puts back the committed choice.
/// </summary>
public sealed class ServiceDnsStep(DnsManager dns, Func<string?> customDns) : IDnsStep
{
    /// <summary>What the Automatic policy switches to.</summary>
    public const DnsChoice AutomaticChoice = DnsChoice.Cloudflare;

    public async Task<DnsChoice> ApplyAutomaticAsync(DnsChoice current, CancellationToken ct)
    {
        var result = await dns.ApplyAsync(AutomaticChoice, null, ct).ConfigureAwait(false);
        return result == DnsApplyResult.Applied ? AutomaticChoice : current;
    }

    public async Task RestoreAsync(DnsChoice committed, CancellationToken ct)
    {
        if (committed is DnsChoice.Keep or DnsChoice.Automatic)
        {
            await dns.RestoreAsync(ct).ConfigureAwait(false);
            return;
        }

        var result = await dns.ApplyAsync(committed, committed == DnsChoice.Custom ? customDns() : null, ct).ConfigureAwait(false);
        if (result != DnsApplyResult.Applied)
        {
            // The committed resolver cannot come back: the user's own DNS is the safe fallback.
            await dns.RestoreAsync(ct).ConfigureAwait(false);
        }
    }
}
