using System.ComponentModel;
using System.Globalization;
using System.Resources;

namespace FinalDPI.App.Localization;

/// <summary>
/// Bindable string table: <c>{Binding [Key], Source={x:Static loc:Loc.Instance}}</c>.
/// Turkish when Windows' UI language is Turkish, else English; switchable at runtime.
/// </summary>
public sealed class Loc : INotifyPropertyChanged
{
    private static readonly ResourceManager Resources = new("FinalDPI.App.Localization.Strings", typeof(Loc).Assembly);

    public static Loc Instance { get; } = new();

    private Loc() => Culture = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "tr" ? new CultureInfo("tr-TR") : new CultureInfo("en");

    public CultureInfo Culture { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string this[string key] => Resources.GetString(key, Culture) ?? $"[{key}]";

    public string Format(string key, params object[] args) => string.Format(Culture, this[key], args);

    /// <param name="language">"tr", "en" or null for the Windows language.</param>
    public void SetLanguage(string? language)
    {
        Culture = language switch
        {
            "tr" => new CultureInfo("tr-TR"),
            "en" => new CultureInfo("en"),
            _ => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "tr" ? new CultureInfo("tr-TR") : new CultureInfo("en"),
        };
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
    }
}
