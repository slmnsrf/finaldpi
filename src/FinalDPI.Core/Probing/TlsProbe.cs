using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace FinalDPI.Core.Probing;

/// <summary>Performs one HTTPS HEAD and returns the latency (TLS handshake + first response byte).</summary>
public interface IHttpsProbeTransport
{
    /// <summary>Throws <see cref="ProbeFailureException"/> with a <see cref="ProbeFailures"/> code on failure.</summary>
    Task<TimeSpan> HeadAsync(string host, int port, CancellationToken ct);
}

/// <summary>
/// HTTPS reachability probe: TCP connect to 443, TLS with SNI = host and normal certificate validation,
/// <c>HEAD /</c>, first byte. Latency = TLS handshake + first byte (TCP connect excluded: DPI acts on the
/// ClientHello, and connect time only adds noise). Timeout 6 s. Target id = host.
/// </summary>
public sealed class TlsProbe : IProbe
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(6);

    private readonly IHttpsProbeTransport _transport;
    private readonly TimeSpan _timeout;

    public TlsProbe(string host)
        : this(host, SocketHttpsTransport.Instance)
    {
    }

    public TlsProbe(string host, IHttpsProbeTransport transport, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        Host = host;
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _timeout = timeout ?? DefaultTimeout;
    }

    public string Host { get; }

    public string Target => Host;

    public Task<ProbeResult> RunAsync(CancellationToken ct)
        => ProbeRunner.RunAsync(Target, _timeout, ct, async t =>
        {
            var latency = await _transport.HeadAsync(Host, 443, t).ConfigureAwait(false);
            return new ProbeResult(Target, true, latency, null);
        });
}

/// <summary>Real transport over <see cref="Socket"/> + <see cref="SslStream"/> (portable .NET, no Windows API).</summary>
public sealed class SocketHttpsTransport : IHttpsProbeTransport, IIpTlsTransport
{
    public static readonly SocketHttpsTransport Instance = new();

    public async Task<TimeSpan> HeadAsync(string host, int port, CancellationToken ct)
    {
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(host, port, ct).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            var code = ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain
                ? ProbeFailures.DnsFailed
                : ProbeFailures.ConnectFailed;
            throw new ProbeFailureException(code, ex.SocketErrorCode.ToString(), ex);
        }

        await using var ssl = new SslStream(new NetworkStream(socket, ownsSocket: false), leaveInnerStreamOpen: false);
        var start = Stopwatch.GetTimestamp();
        await AuthenticateAsync(ssl, host, ct).ConfigureAwait(false);

        try
        {
            var request = Encoding.ASCII.GetBytes(
                $"HEAD / HTTP/1.1\r\nHost: {host}\r\nUser-Agent: FinalDPI-probe/1\r\nAccept: */*\r\nConnection: close\r\n\r\n");
            await ssl.WriteAsync(request, ct).ConfigureAwait(false);
            await ssl.FlushAsync(ct).ConfigureAwait(false);

            var buffer = new byte[5];
            var read = await ssl.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new ProbeFailureException(ProbeFailures.HttpFailed, "connection closed before response");
            }

            var latency = Stopwatch.GetElapsedTime(start); // first byte arrived
            while (read < buffer.Length)
            {
                var n = await ssl.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }

            return read == buffer.Length && Encoding.ASCII.GetString(buffer) == "HTTP/"
                ? latency
                : throw new ProbeFailureException(ProbeFailures.HttpFailed, "not an HTTP response");
        }
        catch (IOException ex)
        {
            throw new ProbeFailureException(ProbeFailures.HttpFailed, ex.Message, ex);
        }
    }

    /// <summary>
    /// TCP connect to an IP literal (no DNS lookup at all) and a TLS handshake with <paramref name="sni"/> as SNI and normal
    /// certificate validation against that name. Latency = the handshake.
    /// </summary>
    public async Task<TimeSpan> HandshakeAsync(IPAddress address, string sni, int port, CancellationToken ct)
    {
        using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            throw new ProbeFailureException(ProbeFailures.ConnectFailed, ex.SocketErrorCode.ToString(), ex);
        }

        await using var ssl = new SslStream(new NetworkStream(socket, ownsSocket: false), leaveInnerStreamOpen: false);
        var start = Stopwatch.GetTimestamp();
        await AuthenticateAsync(ssl, sni, ct).ConfigureAwait(false);
        return Stopwatch.GetElapsedTime(start);
    }

    private static async Task AuthenticateAsync(SslStream ssl, string host, CancellationToken ct)
    {
        try
        {
            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                },
                ct).ConfigureAwait(false);
        }
        catch (AuthenticationException ex) when (ex.InnerException is IOException or SocketException)
        {
            throw new ProbeFailureException(ProbeFailures.TlsReset, ex.InnerException!.Message, ex);
        }
        catch (AuthenticationException ex)
        {
            throw new ProbeFailureException(ProbeFailures.TlsFailed, ex.Message, ex);
        }
        catch (IOException ex)
        {
            throw new ProbeFailureException(ProbeFailures.TlsReset, ex.Message, ex);
        }
    }
}
