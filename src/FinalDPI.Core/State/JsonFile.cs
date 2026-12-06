using System.Text.Json;
using System.Text.Json.Serialization;

namespace FinalDPI.Core.State;

/// <summary>Reads and atomically writes small JSON state files (temp file + rename).</summary>
public static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static T? Read<T>(string path)
    {
        if (!File.Exists(path)) return default;
        using var s = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(s, Options);
    }

    public static void Write<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        using (var s = File.Create(tmp))
        {
            JsonSerializer.Serialize(s, value, Options);
            s.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}
