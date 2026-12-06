using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace FinalDPI.Core.Probing;

/// <summary>
/// Resolves a host with the system resolver and checks every answer against <see cref="SinkholeSet"/>.
/// Distinguishes a resolver that did not answer (<see cref="ProbeFailures.DnsTimeout"/>) from
/// redirection evidence (<see cref="ProbeFailures.Poisoned"/>) — amendments A12/A14.
/// Target id: <c>dns:&lt;host&gt;</c>.
/// </summary>
public sealed class DnsProbe : IProbe
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly SinkholeSet _sinkholes;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly TimeSpan _timeout;

    public DnsProbe(string host, SinkholeSet sinkholes)
        : this(host, sinkholes, static (h, ct) => System.Net.Dns.GetHostAddressesAsync(h, ct))
    {
    }

    /// <param name="resolve">Resolver; injectable so tests never touch the network.</param>
    public DnsProbe(string host, SinkholeSet sinkholes, Func<string, CancellationToken, Task<IPAddress[]>> resolve, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        Host = host;
        _sinkholes = sinkholes ?? throw new ArgumentNullException(nameof(sinkholes));
        _resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        _timeout = timeout ?? DefaultTimeout;
    }

    public string Host { get; }

    public string Target => "dns:" + Host;

    public Task<ProbeResult> RunAsync(CancellationToken ct)
        => ProbeRunner.RunAsync(Target, _timeout, ct, ResolveAsync, ProbeFailures.DnsTimeout);

    private async Task<ProbeResult> ResolveAsync(CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        IPAddress[] answers;
        try
        {
            answers = await _resolve(Host, ct).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            var code = ex.SocketErrorCode switch
            {
                SocketError.TryAgain or SocketError.TimedOut => ProbeFailures.DnsTimeout,
                SocketError.HostNotFound => ProbeFailures.DnsNxDomain,
                _ => ProbeFailures.DnsFailed,
            };
            return new ProbeResult(Target, false, null, code, ex.SocketErrorCode.ToString());
        }

        var elapsed = Stopwatch.GetElapsedTime(start);
        if (answers.Length == 0)
        {
            return new ProbeResult(Target, false, null, ProbeFailures.DnsFailed, "empty answer");
        }

        foreach (var ip in answers)
        {
            if (_sinkholes.Contains(ip))
            {
                var shown = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
                return new ProbeResult(Target, false, null, ProbeFailures.Poisoned, shown.ToString());
            }
        }

        return new ProbeResult(Target, true, elapsed, null);
    }
}
