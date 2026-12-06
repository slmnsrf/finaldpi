namespace FinalDPI.Core.Text;

/// <summary>
/// Turkish case suffixes for numbers written in digits, following how the number is read aloud
/// ("14.35" is read "on dört otuz beş", so the dative is "14.35'e"; "14.30" → "otuz" → "14.30'a").
/// </summary>
public static class TurkishSuffix
{
    private static readonly string[] Units = ["sıfır", "bir", "iki", "üç", "dört", "beş", "altı", "yedi", "sekiz", "dokuz"];
    private static readonly string[] Tens = ["", "on", "yirmi", "otuz", "kırk", "elli", "altmış", "yetmiş", "seksen", "doksan"];

    /// <summary>
    /// The dative suffix with its apostrophe for a clock time or number: <c>"14.35"</c> → <c>"'e"</c>,
    /// <c>"14.30"</c> → <c>"'a"</c>, <c>"09.06"</c> → <c>"'ya"</c>, <c>"20.00"</c> → <c>"'ye"</c>.
    /// A time whose minutes are <c>00</c> is read by its hour ("14.00" → "on dört").
    /// </summary>
    public static string Dative(string time)
    {
        ArgumentNullException.ThrowIfNull(time);
        var word = SpokenLastWord(time);
        var back = LastVowelIsBack(word);
        var buffer = EndsWithVowel(word) ? "y" : string.Empty;
        return "'" + buffer + (back ? "a" : "e");
    }

    /// <summary>
    /// The locative suffix with its apostrophe for a proper noun such as a month: <c>"Aralık"</c> → <c>"'ta"</c>,
    /// <c>"Nisan"</c> → <c>"'da"</c>, <c>"Eylül"</c> → <c>"'de"</c> ("6 Aralık'ta eklendi").
    /// </summary>
    public static string Locative(string word)
    {
        ArgumentNullException.ThrowIfNull(word);
        var w = word.Trim().ToLower(Turkish);
        if (w.Length == 0) throw new FormatException("Empty word.");
        if (char.IsAsciiDigit(w[^1])) w = SpokenLastWord(w);
        var voiceless = "fstkçşhp".Contains(w[^1], StringComparison.Ordinal);
        return "'" + (voiceless ? "t" : "d") + (LastVowelIsBack(w) ? "a" : "e");
    }

    private static readonly System.Globalization.CultureInfo Turkish = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");

    /// <summary>The last word spoken when reading <paramref name="text"/> aloud ("14.35" → "beş").</summary>
    internal static string SpokenLastWord(string text)
    {
        var groups = text.Split(['.', ':', ',', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Where(g => g.All(char.IsAsciiDigit))
            .ToList();
        if (groups.Count == 0) throw new FormatException($"No number in '{text}'.");

        // "14.00" is read "on dört": skip all-zero trailing groups when an earlier group exists.
        var index = groups.Count - 1;
        while (index > 0 && groups[index].All(c => c == '0')) index--;
        return LastWordOf(groups[index]);
    }

    private static string LastWordOf(string digits)
    {
        var value = digits.TrimStart('0');
        if (value.Length == 0) return Units[0];
        var n = long.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        if (n % 10 != 0) return Units[n % 10];
        if (n % 100 != 0) return Tens[n / 10 % 10];
        if (n % 1000 != 0) return "yüz";
        if (n % 1_000_000 != 0) return "bin";
        return n % 1_000_000_000 != 0 ? "milyon" : "milyar";
    }

    private static bool LastVowelIsBack(string word)
    {
        for (var i = word.Length - 1; i >= 0; i--)
        {
            switch (word[i])
            {
                case 'a' or 'ı' or 'o' or 'u':
                    return true;
                case 'e' or 'i' or 'ö' or 'ü':
                    return false;
            }
        }

        return false;
    }

    private static bool EndsWithVowel(string word) => word.Length > 0 && "aeıioöuü".Contains(word[^1], StringComparison.Ordinal);
}
