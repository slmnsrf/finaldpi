namespace FinalDPI.Core.Probing;

/// <summary>Outcome of one probe run.</summary>
/// <param name="Target">Stable target id (e.g. <c>www.google.com</c>, <c>dns:discord.com</c>, <c>wss://gateway.discord.gg</c>).</param>
/// <param name="Ok">True when the target behaved as a working, unblocked site.</param>
/// <param name="Latency">Measured latency for successful runs (TLS handshake + first byte, DNS resolve time, or time to the gateway Hello).</param>
/// <param name="Failure">One of <see cref="ProbeFailures"/> when not OK.</param>
/// <param name="Detail">Optional diagnostic detail (e.g. the sinkhole IP that was returned). Never shown as UI copy.</param>
public sealed record ProbeResult(string Target, bool Ok, TimeSpan? Latency, string? Failure, string? Detail = null);

/// <summary>
/// Failure codes (spec §10, amendment A12). The DNS codes deliberately separate a resolver
/// that did not answer (<see cref="DnsTimeout"/>) from evidence of redirection (<see cref="Poisoned"/>):
/// only the latter is a reason to change DNS.
/// </summary>
public static class ProbeFailures
{
    /// <summary>The probe as a whole exceeded its timeout.</summary>
    public const string Timeout = "timeout";

    /// <summary>The resolver did not answer in time (or said "try again"). Not redirection evidence.</summary>
    public const string DnsTimeout = "dns_timeout";

    /// <summary>An answer was a known block-page IP or a bogon: redirection evidence.</summary>
    public const string Poisoned = "poisoned";

    /// <summary>The resolver answered NXDOMAIN.</summary>
    public const string DnsNxDomain = "dns_nxdomain";

    /// <summary>Resolution failed in another way (no data, empty answer, ...).</summary>
    public const string DnsFailed = "dns_failed";

    /// <summary>TCP connect failed (refused, unreachable, timed out at socket level).</summary>
    public const string ConnectFailed = "connect_failed";

    /// <summary>Connection reset/closed during the TLS handshake: typical DPI behaviour.</summary>
    public const string TlsReset = "tls_reset";

    /// <summary>The TLS handshake completed but certificate validation failed (block page, captive portal, MITM).</summary>
    public const string TlsFailed = "tls_failed";

    /// <summary>The HTTPS request after the handshake failed or did not return an HTTP response.</summary>
    public const string HttpFailed = "http_failed";

    /// <summary>The WebSocket upgrade or connection failed.</summary>
    public const string WsFailed = "ws_failed";

    /// <summary>The WebSocket connected but the first frame was not the expected Hello.</summary>
    public const string WsUnexpected = "ws_unexpected";

    /// <summary>Unexpected exception inside a probe.</summary>
    public const string Error = "error";
}

/// <summary>Thrown by probe transports to report a classified failure.</summary>
public sealed class ProbeFailureException : Exception
{
    public ProbeFailureException(string code, string? detail = null, Exception? inner = null)
        : base($"{code}{(detail is null ? "" : ": " + detail)}", inner)
    {
        Code = code;
        Detail = detail;
    }

    public string Code { get; }

    public string? Detail { get; }
}
