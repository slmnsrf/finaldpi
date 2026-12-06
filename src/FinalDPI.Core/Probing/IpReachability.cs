using System.Net;

namespace FinalDPI.Core.Probing;

/// <summary>A well-known anycast address and the name its certificate is issued for.</summary>
public sealed record DnsFreeTarget(IPAddress Address, string Sni);

/// <summary>TCP + TLS to an IP literal: no system DNS involved.</summary>
public interface IIpTlsTransport
{
    /// <summary>Returns the handshake latency; throws <see cref="ProbeFailureException"/> with a <see cref="ProbeFailures"/> code on failure.</summary>
    Task<TimeSpan> HandshakeAsync(IPAddress address, string sni, int port, CancellationToken ct);
}

/// <summary>
/// Reachability of an IP literal on 443 with a validated TLS handshake (SNI = <see cref="DnsFreeTarget.Sni"/>), bypassing the
/// system resolver entirely. Target id: <c>ip:&lt;address&gt;</c>. Timeout 4 s.
/// </summary>
public sealed class IpTlsProbe : IProbe
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(4);

    private readonly IIpTlsTransport _transport;
    private readonly TimeSpan _timeout;

    public IpTlsProbe(DnsFreeTarget target, IIpTlsTransport? transport = null, TimeSpan? timeout = null)
    {
        Endpoint = target ?? throw new ArgumentNullException(nameof(target));
        _transport = transport ?? SocketHttpsTransport.Instance;
        _timeout = timeout ?? DefaultTimeout;
    }

    public DnsFreeTarget Endpoint { get; }

    public string Target => "ip:" + Endpoint.Address;

    public Task<ProbeResult> RunAsync(CancellationToken ct)
        => ProbeRunner.RunAsync(Target, _timeout, ct, async t =>
        {
            var latency = await _transport.HandshakeAsync(Endpoint.Address, Endpoint.Sni, 443, t).ConfigureAwait(false);
            return new ProbeResult(Target, true, latency, null);
        });
}

/// <summary>
/// "Is the internet there when we do not ask the system resolver?" Used when the connectivity gate fails with DNS errors, to
/// tell a broken system DNS (e.g. adapters left on 127.0.0.1 by an uninstalled local resolver) from a network that is down.
/// Reachable when at least one probe succeeds; the probes run in parallel.
/// </summary>
public sealed class IpReachability
{
    /// <summary>Public resolvers' anycast addresses (their certificates name these hosts).</summary>
    public static readonly IReadOnlyList<DnsFreeTarget> DefaultTargets =
    [
        new(IPAddress.Parse("1.1.1.1"), "one.one.one.one"),
        new(IPAddress.Parse("8.8.8.8"), "dns.google"),
        new(IPAddress.Parse("9.9.9.9"), "dns.quad9.net"),
    ];

    public IpReachability(IEnumerable<IProbe> probes)
    {
        ArgumentNullException.ThrowIfNull(probes);
        Probes = probes.ToList();
    }

    public IReadOnlyList<IProbe> Probes { get; }

    /// <summary>The real check over <see cref="DefaultTargets"/>.</summary>
    public static IpReachability Default() => new(DefaultTargets.Select(t => new IpTlsProbe(t)));

    public async Task<bool> AnyReachableAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Probes.Count == 0)
            return false;
        var results = await Task.WhenAll(Probes.Select(p => RunOneAsync(p, ct))).ConfigureAwait(false);
        return results.Any(r => r.Ok);
    }

    private static async Task<ProbeResult> RunOneAsync(IProbe probe, CancellationToken ct)
    {
        try
        {
            return await probe.RunAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ProbeResult(probe.Target, false, null, ProbeFailures.Error, ex.GetType().Name + ": " + ex.Message);
        }
    }
}
