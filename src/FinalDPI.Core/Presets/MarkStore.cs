using System.Text.Json;
using FinalDPI.Core.Isp;

namespace FinalDPI.Core.Presets;

/// <summary>
/// Methods the user marked as "not working for me" ("Sorun mu var? Başka yöntem dene"), per ISP/network.
/// Persisted to <c>&lt;dataDir&gt;\marks.json</c> (temp file + rename). Thread-safe.
/// A missing or corrupt file starts empty: losing marks only means a marked method may be tried again.
/// </summary>
public sealed class MarkStore
{
    public const string FileName = "marks.json";

    private readonly string _path;
    private readonly object _gate = new();
    private readonly Dictionary<IspId, HashSet<string>> _marks;

    public MarkStore(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _path = Path.Combine(dataDir, FileName);
        _marks = Read(_path);
    }

    /// <summary>A copy of the marked candidate ids for <paramref name="isp"/>.</summary>
    public ISet<string> Get(IspId isp)
    {
        lock (_gate)
            return _marks.TryGetValue(isp, out var set) ? new HashSet<string>(set, StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
    }

    public void Mark(IspId isp, string candidateId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateId);
        lock (_gate)
        {
            if (!_marks.TryGetValue(isp, out var set))
                _marks[isp] = set = new HashSet<string>(StringComparer.Ordinal);
            if (set.Add(candidateId))
                Save();
        }
    }

    /// <summary>Clears the marks of one network (A13: "Bu ağdaki yöntemleri yeniden dene").</summary>
    public void Reset(IspId isp)
    {
        lock (_gate)
        {
            if (_marks.Remove(isp))
                Save();
        }
    }

    /// <summary>Clears the marks of every network.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _marks.Clear();
            Save();
        }
    }

    private void Save()
    {
        var data = _marks
            .Where(kv => kv.Value.Count > 0)
            .ToDictionary(kv => kv.Key.ToString(), kv => kv.Value.Order(StringComparer.Ordinal).ToArray());
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _path, overwrite: true);
    }

    private static Dictionary<IspId, HashSet<string>> Read(string path)
    {
        var result = new Dictionary<IspId, HashSet<string>>();
        if (!File.Exists(path))
            return result;
        try
        {
            var data = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(path));
            foreach (var (key, ids) in data ?? [])
            {
                if (Enum.TryParse<IspId>(key, out var isp) && Enum.IsDefined(isp) && ids is not null)
                    result[isp] = new HashSet<string>(ids.Where(id => !string.IsNullOrWhiteSpace(id)), StringComparer.Ordinal);
            }
        }
        catch (JsonException)
        {
            result.Clear();
        }
        return result;
    }
}
