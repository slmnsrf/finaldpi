using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FinalDPI.Core.Isp;

namespace FinalDPI.Core.Presets;

/// <summary>
/// The bundled candidates from <c>data/presets/goodbyedpi.json</c> and <c>zapret2.json</c>.
/// </summary>
/// <remarks>
/// Loading is strict, because these arguments are passed to a privileged engine process:
/// <list type="bullet">
/// <item>Candidates that block QUIC globally (GoodbyeDPI <c>-q</c>, or <c>-9</c> which includes it, or the JSON flag) are dropped.</item>
/// <item>Any argument that looks like a path (<c>\</c>, <c>/</c>, <c>@</c>, <c>..</c>, <c>%</c>, quotes, whitespace) is rejected.</item>
/// <item>GoodbyeDPI: <c>--blacklist</c>, <c>--allow-no-sni</c>, <c>--fdpi-*</c>, <c>--dns*</c>, <c>--debug*</c> and <c>--*log*</c> are rejected
/// (lists, DNS and logging are owned by the service / <see cref="Engines.EngineArgs"/>).</item>
/// <item>Zapret2: only in-profile strategy options are allowed (<c>--payload=</c>, <c>--lua-desync=</c>, <c>--in-range=</c>,
/// <c>--out-range=</c>); everything else, e.g. <c>--lua-init</c>, <c>--hostlist*</c>, <c>--ipset*</c>, <c>--wf-*</c>,
/// <c>--filter-*</c>, <c>--new</c>, <c>--debug</c>, <c>--blob</c>, is rejected, and so is the <c>luaexec</c> desync function (arbitrary Lua).</item>
/// </list>
/// Violations throw <see cref="InvalidDataException"/>.
/// </remarks>
public sealed partial class PresetCatalog
{
    public const string GoodbyeDpiFile = "goodbyedpi.json";
    public const string Zapret2File = "zapret2.json";

    private static readonly string[] Zapret2AllowedPrefixes = ["--payload=", "--lua-desync=", "--in-range=", "--out-range="];

    private readonly Dictionary<string, Candidate> _byId;

    private PresetCatalog(IReadOnlyList<Candidate> all)
    {
        All = all;
        _byId = all.ToDictionary(c => c.Id, StringComparer.Ordinal);
    }

    /// <summary>Catalog order: GoodbyeDPI file order, then Zapret2 file order.</summary>
    public IReadOnlyList<Candidate> All { get; }

    public Candidate? Find(string id) => _byId.GetValueOrDefault(id);

    public static PresetCatalog Load(string presetsDir)
    {
        var all = new List<Candidate>();
        all.AddRange(LoadFile(Path.Combine(presetsDir, GoodbyeDpiFile), EngineKind.GoodbyeDpi));
        all.AddRange(LoadFile(Path.Combine(presetsDir, Zapret2File), EngineKind.Zapret2));

        var duplicate = all.GroupBy(c => c.Id, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidDataException($"Preset id '{duplicate.Key}' is defined more than once.");

        return new PresetCatalog(all.Where(c => !c.BlocksQuicGlobally).ToList());
    }

    private static IEnumerable<Candidate> LoadFile(string path, EngineKind engine)
    {
        PresetFile? file;
        try
        {
            file = JsonSerializer.Deserialize<PresetFile>(File.ReadAllText(path), JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{path}: {ex.Message}", ex);
        }
        if (file is null)
            throw new InvalidDataException($"{path}: empty.");
        if (!string.Equals(file.Engine, engine.ToString(), StringComparison.Ordinal))
            throw new InvalidDataException($"{path}: engine must be '{engine}'.");

        var result = new List<Candidate>();
        foreach (var dto in file.Candidates ?? [])
            result.Add(ToCandidate(dto, engine, path));
        return result;
    }

    private static Candidate ToCandidate(PresetDto dto, EngineKind engine, string path)
    {
        var prefix = engine == EngineKind.GoodbyeDpi ? "gd-" : "z2-";
        var id = dto.Id ?? "";
        if (!IdPattern().IsMatch(id) || !id.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException($"{path}: bad id '{id}' (expected {prefix}[a-z0-9-]).");

        var args = dto.Args ?? [];
        if (args.Count == 0)
            throw new InvalidDataException($"{path}: {id} has no args.");
        ValidateArgs(args, engine, $"{path}: {id}");

        if (engine == EngineKind.GoodbyeDpi && (dto.HasVoiceProfile || dto.VoiceArgs is not null))
            throw new InvalidDataException($"{path}: {id}: voice profiles exist only for Zapret2.");
        if (dto.VoiceArgs is not null)
        {
            if (!dto.HasVoiceProfile || dto.VoiceArgs.Count == 0)
                throw new InvalidDataException($"{path}: {id}: voiceArgs needs hasVoiceProfile and at least one arg.");
            ValidateArgs(dto.VoiceArgs, engine, $"{path}: {id} voiceArgs");
        }

        if (dto.Complexity < 0)
            throw new InvalidDataException($"{path}: {id}: complexity must be >= 0.");

        var isps = new List<IspId>();
        foreach (var name in dto.Isps ?? [])
        {
            if (!Enum.TryParse<IspId>(name, ignoreCase: false, out var isp) || !Enum.IsDefined(isp) || isp == IspId.Unknown)
                throw new InvalidDataException($"{path}: {id}: unknown ISP '{name}'.");
            isps.Add(isp);
        }

        bool quic = dto.BlocksQuicGlobally || (engine == EngineKind.GoodbyeDpi && GoodbyeDpiBlocksQuic(args));

        return new Candidate(id, engine, args.ToArray(), isps, quic, dto.HasVoiceProfile, dto.Complexity, dto.Verified,
            dto.VoiceArgs?.ToArray());
    }

    private static void ValidateArgs(IReadOnlyList<string> args, EngineKind engine, string where)
    {
        foreach (var arg in args)
        {
            if (string.IsNullOrEmpty(arg) || UnsafeChars().IsMatch(arg) || arg.Contains("..", StringComparison.Ordinal))
                throw new InvalidDataException($"{where}: argument '{arg}' is empty or path-like.");

            if (engine == EngineKind.GoodbyeDpi)
            {
                if (!arg.StartsWith("--", StringComparison.Ordinal))
                    continue; // short options and option values
                var name = arg[2..].Split('=', 2)[0];
                if (name is "blacklist" or "allow-no-sni"
                    || name.StartsWith("fdpi-", StringComparison.Ordinal)
                    || name.StartsWith("dns", StringComparison.Ordinal)
                    || name.StartsWith("debug", StringComparison.Ordinal)
                    || name.Contains("log", StringComparison.Ordinal))
                    throw new InvalidDataException($"{where}: '{arg}' is reserved for the service.");
            }
            else
            {
                var allowed = Zapret2AllowedPrefixes.FirstOrDefault(p => arg.StartsWith(p, StringComparison.Ordinal));
                if (allowed is null)
                    throw new InvalidDataException($"{where}: '{arg}' is not an in-profile strategy option.");
                if (allowed == "--lua-desync=")
                {
                    var function = arg["--lua-desync=".Length..].Split(':', 2)[0];
                    if (!LuaFunctionName().IsMatch(function) || function == "luaexec")
                        throw new InvalidDataException($"{where}: desync function '{function}' is not allowed.");
                }
            }
        }
    }

    /// <summary>
    /// True if GoodbyeDPI argv enables QUIC blocking: <c>-q</c> or mode <c>-9</c>, also inside short-option clusters
    /// (<c>-pq</c>). Values of <c>-f</c>, <c>-e</c>, <c>-k</c> (<c>-f9</c>, <c>-e 9</c>) are not options.
    /// Note: GoodbyeDPI enables -9 by default only when started with no arguments at all, which never happens here
    /// (the service always passes <c>--fdpi-manifest</c>).
    /// </summary>
    internal static bool GoodbyeDpiBlocksQuic(IReadOnlyList<string> args)
    {
        for (int i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.Length < 2 || a[0] != '-' || a[1] == '-')
                continue;
            for (int j = 1; j < a.Length; j++)
            {
                char c = a[j];
                if (c is 'q' or '9')
                    return true;
                if (c is 'f' or 'e' or 'k')
                {
                    if (j == a.Length - 1) i++; // value is the next token
                    break;                      // or the rest of this token
                }
            }
        }
        return false;
    }

    [GeneratedRegex("^(gd|z2)-[a-z0-9][a-z0-9-]{0,47}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"[\s\\/@%""'`<>|&;\x00-\x1f]", RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeChars();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex LuaFunctionName();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    };

    private sealed class PresetFile
    {
        [JsonPropertyName("engine")] public string? Engine { get; set; }
        [JsonPropertyName("candidates")] public List<PresetDto>? Candidates { get; set; }
    }

    private sealed class PresetDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("args")] public List<string>? Args { get; set; }
        [JsonPropertyName("isps")] public List<string>? Isps { get; set; }
        [JsonPropertyName("blocksQuicGlobally")] public bool BlocksQuicGlobally { get; set; }
        [JsonPropertyName("hasVoiceProfile")] public bool HasVoiceProfile { get; set; }
        [JsonPropertyName("voiceArgs")] public List<string>? VoiceArgs { get; set; }
        [JsonPropertyName("complexity")] public int Complexity { get; set; } = 1;
        [JsonPropertyName("verified")] public bool Verified { get; set; }
    }
}
