using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace FinalDPI.Core.Ipc;

/// <summary>Request envelope: <c>{"id":n,"m":"Method","p":{...}}</c>.</summary>
public sealed record RequestEnvelope(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("m")] string Method,
    [property: JsonPropertyName("p")] JsonObject? Params);

/// <summary>Response envelope: <c>{"id":n,"ok":true,"r":{...}}</c> or <c>{"id":n,"ok":false,"e":"code"}</c>.</summary>
public sealed record ResponseEnvelope(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("r")] JsonNode? Result = null,
    [property: JsonPropertyName("e")] string? Error = null);

/// <summary>Event envelope: <c>{"ev":"Name","d":{...}}</c>.</summary>
public sealed record EventEnvelope(
    [property: JsonPropertyName("ev")] string Event,
    [property: JsonPropertyName("d")] JsonNode? Data);

public static class IpcErrors
{
    public const string Forbidden = "forbidden";
    public const string UnknownMethod = "unknown_method";
    public const string BadRequest = "bad_request";
    public const string TooLarge = "too_large";
    public const string Busy = "busy";
    public const string Internal = "internal";

    /// <summary>The handler refused because of the service's state (e.g. no test to cancel).</summary>
    public const string InvalidState = "invalid_state";

    /// <summary>The named entry, group or tool does not exist.</summary>
    public const string NotFound = "not_found";

    /// <summary>Client side: no connection to the service, or it dropped before the response.</summary>
    public const string Disconnected = "disconnected";

    /// <summary>Client side: no response within the request timeout.</summary>
    public const string Timeout = "timeout";

    /// <summary>Client side: the pipe is not owned by SYSTEM/Administrators (possible squatter); never connected to.</summary>
    public const string UntrustedServer = "untrusted_server";
}

/// <summary>
/// Line-delimited JSON framing for the FinalDPI pipe (one UTF-8 JSON object per line).
/// Request lines longer than <see cref="MaxLineBytes"/> are rejected and the connection should be closed;
/// service → client lines may be up to <see cref="MaxResponseBytes"/> (a <c>GetLists</c> answer can exceed 64 KB).
/// </summary>
public static class PipeProtocol
{
    public const string PipeName = "FinalDPI.v1";

    /// <summary>Cap for client → service lines (requests).</summary>
    public const int MaxLineBytes = 64 * 1024;

    /// <summary>Cap for service → client lines (responses, events).</summary>
    public const int MaxResponseBytes = 4 * 1024 * 1024;

    public const int MaxClients = 4;
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Wire options: camelCase names, camelCase string enums (integers refused), required constructor parameters and
    /// nullable annotations enforced, so malformed requests fail deserialisation (→ <c>bad_request</c>).
    /// </summary>
    public static JsonSerializerOptions Wire { get; } = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Wire);

    public static T? Deserialize<T>(string line) => JsonSerializer.Deserialize<T>(line, Wire);

    public static JsonNode? ToNode<T>(T value) => JsonSerializer.SerializeToNode(value, Wire);

    public static JsonNode? ToNode(object value, Type type) => JsonSerializer.SerializeToNode(value, type, Wire);

    public static T? FromNode<T>(JsonNode? node) => node is null ? default : node.Deserialize<T>(Wire);

    public static object? FromNode(JsonNode? node, Type type) => node is null ? null : node.Deserialize(type, Wire);

    public static Task WriteLineAsync(Stream stream, string json, CancellationToken ct) =>
        WriteLineAsync(stream, json, MaxLineBytes, ct);

    /// <exception cref="InvalidDataException">The line exceeds <paramref name="maxBytes"/>.</exception>
    public static async Task WriteLineAsync(Stream stream, string json, int maxBytes, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json + "\n");
        if (bytes.Length > maxBytes) throw new InvalidDataException(IpcErrors.TooLarge);
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>Reads one line. Returns null at end of stream.</summary>
    /// <exception cref="InvalidDataException">The line exceeds <see cref="MaxLineBytes"/>.</exception>
    public static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var one = new byte[1];
        while (true)
        {
            var n = await stream.ReadAsync(one, ct);
            if (n == 0) return buffer.Length == 0 ? null : Encoding.UTF8.GetString(buffer.ToArray());
            if (one[0] == (byte)'\n') return Encoding.UTF8.GetString(buffer.ToArray()).TrimEnd('\r');
            if (buffer.Length >= MaxLineBytes) throw new InvalidDataException(IpcErrors.TooLarge);
            buffer.WriteByte(one[0]);
        }
    }
}

/// <summary>
/// Buffered line reader for one connection (the static <see cref="PipeProtocol.ReadLineAsync"/> reads byte by byte).
/// Not thread-safe: one reader loop per stream.
/// </summary>
public sealed class PipeLineReader(Stream stream, int maxBytes)
{
    private readonly byte[] _buffer = new byte[8192];
    private int _start;
    private int _end;

    /// <summary>Reads one line without its terminator. Returns null at end of stream (a trailing partial line is returned first).</summary>
    /// <exception cref="InvalidDataException">The line exceeds the cap given to the constructor.</exception>
    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        MemoryStream? acc = null;
        while (true)
        {
            var nl = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            if (nl >= 0)
            {
                var segment = nl - _start;
                if ((acc?.Length ?? 0) + segment > maxBytes) throw new InvalidDataException(IpcErrors.TooLarge);
                string line;
                if (acc is null)
                {
                    line = Encoding.UTF8.GetString(_buffer, _start, segment);
                }
                else
                {
                    acc.Write(_buffer, _start, segment);
                    line = Encoding.UTF8.GetString(acc.GetBuffer(), 0, (int)acc.Length);
                }

                _start = nl + 1;
                return line.TrimEnd('\r');
            }

            if (_end > _start)
            {
                acc ??= new MemoryStream();
                acc.Write(_buffer, _start, _end - _start);
                if (acc.Length > maxBytes) throw new InvalidDataException(IpcErrors.TooLarge);
            }

            _start = _end = 0;
            var n = await stream.ReadAsync(_buffer, ct);
            if (n == 0)
            {
                return acc is { Length: > 0 } ? Encoding.UTF8.GetString(acc.GetBuffer(), 0, (int)acc.Length) : null;
            }

            _end = n;
        }
    }
}
