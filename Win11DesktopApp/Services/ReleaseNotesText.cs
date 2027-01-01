using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Win11DesktopApp.Services;

public enum ReleaseNoteKind { Title, Heading, Bullet, Text }

public sealed record ReleaseNotePart(string Text, bool IsBold);

public sealed record ReleaseNoteLine(ReleaseNoteKind Kind, IReadOnlyList<ReleaseNotePart> Parts);

/// <summary>
/// The description of a release. It comes inside the update itself, in all languages one after another,
/// each of them after its own mark: <c>&lt;!-- lang:uk --&gt;</c>.
/// </summary>
public static class ReleaseNotesText
{
    private const string MainLanguage = "uk";

    private static readonly Regex
        Mark = new(@"<!--\s*lang:\s*([A-Za-z]{2})\s*-->", RegexOptions.CultureInvariant),
        Comment = new(@"<!--.*?-->", RegexOptions.Singleline | RegexOptions.CultureInvariant),
        Link = new(@"\[([^\]]+)\]\([^)]*\)", RegexOptions.CultureInvariant),
        Rule = new(@"^(-{3,}|\*{3,}|_{3,})$", RegexOptions.CultureInvariant),
        // The window already shows the version.
        Product = new(@"^Agency Contractor\s+v?[\d.]+\s*(?:[—–:-]\s*)?", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>The part in this language, or the Ukrainian one, or the whole text when it has no marks (older releases).</summary>
    public static string Choose(string? markdown, string? language)
    {
        var text = markdown ?? string.Empty;
        var marks = Mark.Matches(text);
        if (marks.Count == 0)
            return text.Trim();

        var byLanguage = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < marks.Count; i++)
        {
            var start = marks[i].Index + marks[i].Length;
            var end = i + 1 < marks.Count ? marks[i + 1].Index : text.Length;
            var part = text[start..end].Trim();
            if (part.Length > 0)
                byLanguage.TryAdd(marks[i].Groups[1].Value, part);
        }

        return byLanguage.GetValueOrDefault(language ?? string.Empty)
               ?? byLanguage.GetValueOrDefault(MainLanguage)
               ?? byLanguage.Values.FirstOrDefault()
               ?? string.Empty;
    }

    public static IReadOnlyList<ReleaseNoteLine> Read(string? markdown, string? language)
    {
        var lines = new List<ReleaseNoteLine>();
        foreach (var raw in Comment.Replace(Choose(markdown, language), string.Empty).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || Rule.IsMatch(line))
                continue;

            var kind = ReleaseNoteKind.Text;
            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                kind = ReleaseNoteKind.Title;
                line = Product.Replace(line[2..].Trim(), string.Empty);
                if (line.Length > 0)
                    line = char.ToUpper(line[0]) + line[1..];
            }
            else if (line.StartsWith("##", StringComparison.Ordinal))
            {
                kind = ReleaseNoteKind.Heading;
                line = line.TrimStart('#').Trim();
            }
            else if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
            {
                kind = ReleaseNoteKind.Bullet;
                line = line[2..].Trim();
            }

            var parts = PartsOf(line);
            if (parts.Count > 0)
                lines.Add(new ReleaseNoteLine(kind, parts));
        }

        return lines;
    }

    private static IReadOnlyList<ReleaseNotePart> PartsOf(string line)
    {
        var pieces = Link.Replace(line, "$1").Replace("`", string.Empty).Split("**");
        // An odd number of ** means that the last one closes nothing.
        return pieces
            .Select((text, index) => new ReleaseNotePart(text, index % 2 == 1 && index < pieces.Length - 1))
            .Where(part => part.Text.Length > 0)
            .ToArray();
    }
}
