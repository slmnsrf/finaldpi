namespace FinalDPI.Core.Isp;

/// <summary>ISP profiles FinalDPI knows presets for (spec §10.1). Names are persisted (marks, settings): do not rename.</summary>
public enum IspId
{
    Unknown,
    TurkTelekom,
    Superonline,
    Vodafone,
    Kablonet,
    TelekomMobil,
    TurkcellMobil,
    VodafoneMobil,
}

/// <summary>Display data for <see cref="IspId"/>. ISP names are proper nouns and are the same in Turkish and English.</summary>
public static class IspProfile
{
    public static string DisplayName(IspId isp) => isp switch
    {
        IspId.TurkTelekom => "Türk Telekom",
        IspId.Superonline => "Superonline",
        IspId.Vodafone => "Vodafone",
        IspId.Kablonet => "Türksat Kablonet",
        IspId.TelekomMobil => "Türk Telekom Mobil",
        IspId.TurkcellMobil => "Turkcell Mobil",
        IspId.VodafoneMobil => "Vodafone Mobil",
        _ => "Unknown",
    };
}
