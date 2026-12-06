using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace FinalDPI.Core.Probing;

/// <summary>Opens a WebSocket and returns the first text message.</summary>
public interface IWebSocketProbeTransport
{
    /// <summary>Throws <see cref="ProbeFailureException"/> with a <see cref="ProbeFailures"/> code on failure.</summary>
    Task<string> ConnectAndReceiveFirstTextAsync(Uri uri, CancellationToken ct);
}

/// <summary>
/// Discord gateway probe (plan Global Constraints): WebSocket to <c>wss://gateway.discord.gg/?v=10&amp;encoding=json</c>;
/// success = HTTP 101 upgrade and a first frame that is JSON with <c>"op": 10</c> (Hello). Timeout 8 s.
/// Latency = connect + Hello.
/// </summary>
public sealed class GatewayProbe : IProbe
{
    public const string DefaultTarget = "wss://gateway.discord.gg";
    public static readonly Uri DefaultUri = new("wss://gateway.discord.gg/?v=10&encoding=json");
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(8);

    private readonly IWebSocketProbeTransport _transport;
    private readonly Uri _uri;
    private readonly TimeSpan _timeout;

    public GatewayProbe()
        : this(ClientWebSocketTransport.Instance)
    {
    }

    public GatewayProbe(IWebSocketProbeTransport transport, Uri? uri = null, TimeSpan? timeout = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _uri = uri ?? DefaultUri;
        _timeout = timeout ?? DefaultTimeout;
        Target = uri is null ? DefaultTarget : _uri.GetLeftPart(UriPartial.Authority);
    }

    public string Target { get; }

    public Task<ProbeResult> RunAsync(CancellationToken ct)
        => ProbeRunner.RunAsync(Target, _timeout, ct, async t =>
        {
            var start = Stopwatch.GetTimestamp();
            var first = await _transport.ConnectAndReceiveFirstTextAsync(_uri, t).ConfigureAwait(false);
            var elapsed = Stopwatch.GetElapsedTime(start);
            return IsHello(first)
                ? new ProbeResult(Target, true, elapsed, null)
                : new ProbeResult(Target, false, null, ProbeFailures.WsUnexpected, first.Length > 80 ? first[..80] : first);
        });

    internal static bool IsHello(string frame)
    {
        try
        {
            using var doc = JsonDocument.Parse(frame);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("op", out var op)
                && op.ValueKind == JsonValueKind.Number
                && op.TryGetInt32(out var value)
                && value == 10;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// <summary>Real transport over <see cref="ClientWebSocket"/> (portable .NET).</summary>
public sealed class ClientWebSocketTransport : IWebSocketProbeTransport
{
    public static readonly ClientWebSocketTransport Instance = new();

    private const int MaxMessageBytes = 64 * 1024;

    public async Task<string> ConnectAndReceiveFirstTextAsync(Uri uri, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        try
        {
            await ws.ConnectAsync(uri, ct).ConfigureAwait(false);
            var buffer = new byte[MaxMessageBytes];
            var count = 0;
            while (true)
            {
                if (count == buffer.Length)
                {
                    throw new ProbeFailureException(ProbeFailures.WsUnexpected, "first message too large");
                }

                var r = await ws.ReceiveAsync(buffer.AsMemory(count), ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    throw new ProbeFailureException(ProbeFailures.WsFailed, "closed before Hello");
                }

                count += r.Count;
                if (r.EndOfMessage)
                {
                    break;
                }
            }

            try
            {
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                // best effort
            }

            return Encoding.UTF8.GetString(buffer, 0, count);
        }
        catch (WebSocketException ex)
        {
            throw new ProbeFailureException(ProbeFailures.WsFailed, ex.InnerException?.Message ?? ex.Message, ex);
        }
    }
}
