using System.Reflection;
using System.Text.RegularExpressions;
using FinalDPI.App.Localization;

namespace FinalDPI.App.ViewModels;

public enum AboutBlockKind
{
    Heading,
    Paragraph,
    Item,
}

/// <summary>One rendered block of THIRD_PARTY_NOTICES.md. Items come from table rows: a title and "Header: value" lines.</summary>
public sealed record AboutBlock(AboutBlockKind Kind, string Text, IReadOnlyList<string> Lines)
{
    public bool IsHeading => Kind == AboutBlockKind.Heading;

    public bool IsParagraph => Kind == AboutBlockKind.Paragraph;

    public bool IsItem => Kind == AboutBlockKind.Item;

    public override string ToString() => Text;
}

/// <summary>"Hakkında ve lisanslar": version and the shipped <c>licenses\THIRD_PARTY_NOTICES.md</c>, rendered plainly.</summary>
public sealed partial class AboutViewModel
{
    public AboutViewModel(string? noticesPath = null)
    {
        var v = Assembly.GetEntryAssembly()?.GetName().Version ?? typeof(AboutViewModel).Assembly.GetName().Version;
        Version = Loc.Instance.Format("About.Version", v is null ? "?" : $"{v.Major}.{v.Minor}.{v.Build}");
        var path = noticesPath ?? FindNotices();
        Blocks = path is not null && File.Exists(path) ? Parse(File.ReadAllText(path)) : [];
        Missing = Blocks.Count == 0;
    }

    public string Version { get; }

    public IReadOnlyList<AboutBlock> Blocks { get; }

    public bool Missing { get; }

    /// <summary>Next to the exe (installed), else the repository root (development).</summary>
    public static string? FindNotices()
    {
        var shipped = Path.Combine(AppContext.BaseDirectory, "licenses", "THIRD_PARTY_NOTICES.md");
        if (File.Exists(shipped)) return shipped;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "THIRD_PARTY_NOTICES.md");
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    public static IReadOnlyList<AboutBlock> Parse(string markdown)
    {
        var blocks = new List<AboutBlock>();
        var paragraph = new List<string>();
        string[]? headers = null;
        var lines = markdown.Replace("\r", "", StringComparison.Ordinal).Split('\n');

        void Flush()
        {
            if (paragraph.Count == 0) return;
            blocks.Add(new AboutBlock(AboutBlockKind.Paragraph, string.Join(" ", paragraph), []));
            paragraph.Clear();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith('#'))
            {
                Flush();
                headers = null;
                blocks.Add(new AboutBlock(AboutBlockKind.Heading, Plain(line.TrimStart('#').Trim()), []));
            }
            else if (line.StartsWith('|'))
            {
                Flush();
                var cells = Cells(line);
                if (headers is null)
                {
                    headers = cells;
                    if (i + 1 < lines.Length && lines[i + 1].Trim().StartsWith("|-", StringComparison.Ordinal)) i++;
                    continue;
                }

                var title = Plain(cells.ElementAtOrDefault(0) ?? "");
                var detail = new List<string>();
                for (var c = 1; c < cells.Length; c++)
                {
                    var value = Plain(cells[c]);
                    if (value.Length == 0) continue;
                    var header = c < headers.Length ? Plain(headers[c]) : "";
                    detail.Add(header.Length > 0 ? $"{header}: {value}" : value);
                }

                blocks.Add(new AboutBlock(AboutBlockKind.Item, title, detail));
            }
            else if (line.Length == 0)
            {
                Flush();
                headers = null;
            }
            else
            {
                headers = null;
                paragraph.Add(Plain(line.TrimStart('-', '*', ' ')));
            }
        }

        Flush();
        return blocks;
    }

    private static string[] Cells(string row) => row.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();

    /// <summary>Drops Markdown syntax: links keep their text, code and emphasis markers go.</summary>
    public static string Plain(string s)
    {
        s = LinkRegex().Replace(s, "$1");
        return s.Replace("**", "", StringComparison.Ordinal).Replace("`", "", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal).Trim();
    }

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex LinkRegex();
}
