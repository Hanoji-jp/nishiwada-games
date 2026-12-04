using System.Text.RegularExpressions;

namespace NishiwadaLauncher.ViewModels;

/// <summary>Release の本文（Markdown）を、見出し・箇条書き・本文の行に分けた簡易表示用データ。</summary>
public sealed partial record NoteLine(string Text, string Kind)
{
    [GeneratedRegex(@"\[([^\]]+)\]\([^)]+\)")]
    private static partial Regex LinkPattern();

    [GeneratedRegex(@"^\s*([*+-]|\d+\.)\s+")]
    private static partial Regex BulletPattern();

    public static IReadOnlyList<NoteLine> Parse(string? markdown)
    {
        var lines = new List<NoteLine>();
        if (string.IsNullOrWhiteSpace(markdown)) return lines;

        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Trim().Length == 0) continue;

            if (line.TrimStart().StartsWith('#'))
            {
                lines.Add(new NoteLine(Clean(line.TrimStart().TrimStart('#')), "Heading"));
            }
            else if (BulletPattern().Match(line) is { Success: true } m)
            {
                lines.Add(new NoteLine(Clean(line[m.Length..]), "Bullet"));
            }
            else
            {
                lines.Add(new NoteLine(Clean(line), "Text"));
            }
        }
        return lines;
    }

    private static string Clean(string s) =>
        LinkPattern().Replace(s, "$1").Replace("**", "").Replace("__", "").Replace("`", "").Trim();
}
