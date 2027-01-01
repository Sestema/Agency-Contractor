using System.Linq;
using Win11DesktopApp.Services;
using Xunit;

namespace Win11DesktopApp.Tests;

public class ReleaseNotesTextTests
{
    private const string Four = """
        <!-- lang:uk -->
        # Agency Contractor 0.2.35 — новий значок

        **Оновіть усі комп’ютери.** Далі `текст`.

        ## Головний екран
        - Пігулка з [номером](https://example.com) версії.

        <!-- lang:cs -->
        # Agency Contractor 0.2.35 — nová ikona
        - Tlačítko s číslem.

        <!-- lang:en -->
        - A button with the number.
        """;

    [Theory]
    [InlineData("uk", "Новий значок")]
    [InlineData("cs", "Nová ikona")]
    [InlineData("EN", "A button with the number.")]
    [InlineData("ru", "Новий значок")] // not there: the Ukrainian one
    [InlineData(null, "Новий значок")]
    public void The_language_of_the_settings_is_chosen(string? language, string first)
    {
        var lines = ReleaseNotesText.Read(Four, language);

        Assert.Equal(first, lines[0].Parts.Single().Text);
        Assert.DoesNotContain(lines, line => line.Parts.Any(part => part.Text.Contains("lang:")));
    }

    [Fact]
    public void Headings_points_and_bold_words_are_read()
    {
        var lines = ReleaseNotesText.Read(Four.Replace("\n", "\r\n"), "uk");

        Assert.Equal([ReleaseNoteKind.Title, ReleaseNoteKind.Text, ReleaseNoteKind.Heading, ReleaseNoteKind.Bullet], lines.Select(line => line.Kind));
        Assert.Equal([new ReleaseNotePart("Оновіть усі комп’ютери.", true), new ReleaseNotePart(" Далі текст.", false)], lines[1].Parts);
        Assert.Equal("Пігулка з номером версії.", lines[3].Parts.Single().Text);
    }

    [Fact]
    public void An_older_release_without_marks_is_shown_whole()
    {
        var lines = ReleaseNotesText.Read("# Agency Contractor 0.2.33\n\n- Одне\n- Друге **без кінця", "cs");

        // The title held nothing besides the version.
        Assert.Equal(["Одне", "Друге без кінця"], lines.Select(line => string.Concat(line.Parts.Select(part => part.Text))));
        Assert.DoesNotContain(lines, line => line.Parts.Any(part => part.IsBold));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("<!-- lang:uk -->\n\n<!-- lang:cs -->")]
    public void Nothing_written_gives_no_lines(string? markdown) => Assert.Empty(ReleaseNotesText.Read(markdown, "uk"));
}
