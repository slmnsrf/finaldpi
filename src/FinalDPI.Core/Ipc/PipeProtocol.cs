using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FinalDPI.Core.State;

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
}

/// <summary>
/// Line-delimited JSON framing for the FinalDPI pipe (one UTF-8 JSON object per line).
/// Lines longer than <see cref="MaxLineBytes"/> are rejected and the connection should be closed.
/// </summary>
public static class PipeProtocol
{
    public const string PipeName = "FinalDPI.v1";
    public const int MaxLineBytes = 64 * 1024;
    public const int MaxClients = 4;
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions Wire = new(JsonFile.Options) { WriteIndented = false };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Wire);

    public static T? Deserialize<T>(string line) => JsonSerializer.Deserialize<T>(line, Wire);

    public static JsonNode? ToNode<T>(T value) => JsonSerializer.SerializeToNode(value, Wire);

    public static T? FromNode<T>(JsonNode? node) => node is null ? default : node.Deserialize<T>(Wire);

    public static async Task WriteLineAsync(Stream stream, string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json + "\n");
        if (bytes.Length > MaxLineBytes) throw new InvalidDataException(IpcErrors.TooLarge);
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
