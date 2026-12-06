using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FinalDPI.Core.Isp;

/// <summary>
/// Maps an autonomous system number and/or organisation name to an <see cref="IspId"/>:
/// the ASN table (<c>data/presets/isp-asn.json</c>) first, then case- and diacritic-insensitive organisation keywords.
/// </summary>
public sealed class AsnMapper
{
    public const string FileName = "isp-asn.json";

    // Order matters: more specific names first ("Turkcell Superonline" is Superonline, "TT Mobil" is not TTNet).
    private static readonly (string Keyword, IspId Isp)[] Keywords =
    [
        ("tt mobil", IspId.TelekomMobil),
        ("telekom mobil", IspId.TelekomMobil),
        ("avea", IspId.TelekomMobil),
        ("superonline", IspId.Superonline),
        ("turkcell", IspId.TurkcellMobil),
        ("turksat", IspId.Kablonet),
        ("kablonet", IspId.Kablonet),
        ("vodafone", IspId.Vodafone),
        ("turk telekom", IspId.TurkTelekom),
        ("ttnet", IspId.TurkTelekom),
    ];

    private readonly IReadOnlyDictionary<int, IspId> _byAsn;

    public AsnMapper(IReadOnlyDictionary<int, IspId> byAsn) => _byAsn = byAsn;

    /// <summary>Loads <c>isp-asn.json</c> from <paramref name="presetsDir"/>.</summary>
    /// <exception cref="InvalidDataException">The file is malformed or names an unknown ISP.</exception>
    public static AsnMapper Load(string presetsDir)
    {
        var path = Path.Combine(presetsDir, FileName);
        AsnFile? file;
        try
        {
            file = JsonSerializer.Deserialize<AsnFile>(File.ReadAllText(path), JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{path}: {ex.Message}", ex);
        }

        var table = new Dictionary<int, IspId>();
        foreach (var row in file?.Asns ?? [])
        {
            if (row.Asn <= 0 || !Enum.TryParse<IspId>(row.Isp, ignoreCase: false, out var isp) || isp == IspId.Unknown
                || !Enum.IsDefined(isp))
                throw new InvalidDataException($"{path}: bad row AS{row.Asn} '{row.Isp}'.");
            if (!table.TryAdd(row.Asn, isp))
                throw new InvalidDataException($"{path}: AS{row.Asn} listed twice.");
        }
        return new AsnMapper(table);
    }

    public IspId Map(int? asn, string? org)
    {
        if (asn is int a && _byAsn.TryGetValue(a, out var byAsn))
            return byAsn;
        if (string.IsNullOrWhiteSpace(org))
            return IspId.Unknown;

        var normalized = Normalize(org);
        foreach (var (keyword, isp) in Keywords)
        {
            if (normalized.Contains(keyword, StringComparison.Ordinal))
                return isp;
        }
        return IspId.Unknown;
    }

    /// <summary>Lower-case, Turkish letters folded to ASCII, '_' and runs of whitespace to one space.</summary>
    internal static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue; // drops the dot of İ and the marks of ü, ş, ç, ğ, ö
            char c = ch switch
            {
                'ı' or 'I' => 'i',
                '_' => ' ',
                _ => char.ToLowerInvariant(ch),
            };
            if (char.IsWhiteSpace(c))
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private sealed class AsnFile
    {
        [JsonPropertyName("asns")] public List<AsnRow>? Asns { get; set; }
    }

    private sealed class AsnRow
    {
        [JsonPropertyName("asn")] public int Asn { get; set; }
        [JsonPropertyName("isp")] public string? Isp { get; set; }
    }
}
