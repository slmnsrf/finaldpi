using System.Globalization;

namespace FinalDPI.Core.Presets;

/// <summary>Short readable method names, shared by the service (status) and the app (the method list in Ayrıntılar).</summary>
public static class MethodNames
{
    /// <summary>"GoodbyeDPI · Standart", "GoodbyeDPI · 7", "Zapret2 · multidisorder (ses)".</summary>
    public static string Display(Candidate c)
    {
        ArgumentNullException.ThrowIfNull(c);
        var engine = c.Engine == EngineKind.GoodbyeDpi ? "GoodbyeDPI" : "Zapret2";
        var rest = c.Id.Contains('-') ? c.Id[(c.Id.IndexOf('-') + 1)..] : c.Id;
        rest = rest == "standard" ? "Standart"
            : int.TryParse(rest, out var n) ? n.ToString(CultureInfo.InvariantCulture)
            : rest.EndsWith("-voice", StringComparison.Ordinal) ? rest[..^"-voice".Length] + " (ses)"
            : rest;
        return $"{engine} · {rest}";
    }
}
