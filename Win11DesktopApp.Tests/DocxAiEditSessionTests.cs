using System.IO;
using System.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Win11DesktopApp.Services;
using Xunit;

namespace Win11DesktopApp.Tests
{
    /// <summary>
    /// The AI assistant of the Word editor may change the look of a template, put tags in and add new content,
    /// but never lose or change a word, a tag or a picture. These tests check the rules on real Word files.
    /// </summary>
    public class DocxAiEditSessionTests
    {
        private static readonly string[] Catalog = { "EMPLOYEE_FullName", "EMPLOYEE_BirthDate", "COMPANY_Name" };

        // P1 title, P2 subtitle, P3 empty, P4..P6 "label: value", P7 picture, P8 empty, P9 clause
        private static byte[] Contract()
        {
            using var stream = new MemoryStream();
            using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
            {
                var main = document.AddMainDocumentPart();
                main.Document = new Document(new Body(
                    P("PRACOVNÍ SMLOUVA"),
                    P("s dočasným přidělením k výkonu práce"),
                    P(""),
                    P("jméno a příjmení: ............"),
                    new Paragraph(new Run(new Text("Datum narození: ") { Space = SpaceProcessingModeValues.Preserve }), new Run(new RunProperties(new Bold()), new Text("${EMPLOYEE_BirthDate}"))),
                    P("Bydliště: Plzeň, Velenická 524/95"),
                    new Paragraph(new Run(new Drawing())),
                    P(""),
                    P("Zaměstnavatel se zavazuje zajistit zaměstnanci práci, mzda 144,- Kč/hod."),
                    new SectionProperties(new PageSize { Width = 11906, Height = 16838 }, new PageMargin { Top = 1134, Bottom = 1134, Left = 1134U, Right = 1134U })));
            }
            return stream.ToArray();
        }

        private static Paragraph P(string text) => new(new Run(new RunProperties(new RunFonts { Ascii = "Arial" }, new FontSize { Val = "21" }), new Text(text) { Space = SpaceProcessingModeValues.Preserve }));

        private static string[] Texts(byte[] docx)
        {
            using var stream = new MemoryStream(docx);
            using var document = WordprocessingDocument.Open(stream, false);
            return document.MainDocumentPart!.Document!.Body!.Descendants<Paragraph>().Select(p => string.Concat(p.Descendants<Text>().Select(t => t.Text))).ToArray();
        }

        private static T With<T>(byte[] docx, System.Func<Body, T> read)
        {
            using var stream = new MemoryStream(docx);
            using var document = WordprocessingDocument.Open(stream, false);
            return read(document.MainDocumentPart!.Document!.Body!);
        }

        private static bool Ok(object result) => (bool)result.GetType().GetProperty("ok")!.GetValue(result)!;
        private static string Error(object result) => (string)result.GetType().GetProperty("error")!.GetValue(result)!;

        [Fact]
        public void TheAiReadsNumberedParagraphs_WithTheirLook_AndThePicture()
        {
            var session = new DocxAiEditSession(Contract(), Catalog);
            var text = session.Describe();
            Assert.Contains("P1 [10.5pt, Arial]: PRACOVNÍ SMLOUVA", text);
            Assert.Contains("P3 [10.5pt, Arial]: (empty)", text);
            Assert.Contains("P7 [PICTURE]", text);
            Assert.Contains("Pictures/stamps: 1", text);
        }

        [Fact]
        public void Formatting_ChangesTheLook_ButNotOneLetter()
        {
            var before = Contract();
            var session = new DocxAiEditSession(before, Catalog);
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolFormatParagraphs, "{\"ids\":[1],\"align\":\"center\",\"bold\":true,\"font_size_pt\":16,\"border_bottom\":true}")));
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolFormatParagraphs, "{\"from\":4,\"to\":9,\"align\":\"justify\",\"space_after_pt\":6,\"font\":\"Calibri\",\"line_spacing\":1.15}")));
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolSetPageMargins, "{\"left_cm\":2.5,\"right_cm\":1.5}")));

            var result = session.Apply();
            Assert.True(result.Ok, result.Problem);
            Assert.Equal(Texts(before), Texts(result.Docx!));
            Assert.True(With(result.Docx!, b => b.Elements<Paragraph>().First().ParagraphProperties!.Justification!.Val!.Value == JustificationValues.Center));
            Assert.True(With(result.Docx!, b => b.Elements<Paragraph>().First().Descendants<Run>().All(r => r.RunProperties!.FontSize!.Val == "32")));
            Assert.Equal(1418U, With(result.Docx!, b => b.Descendants<PageMargin>().First().Left!.Value));
            Assert.Equal(1, With(result.Docx!, b => b.Descendants<Drawing>().Count()));
        }

        [Fact]
        public void Formatting_RefusesNonsense()
        {
            var session = new DocxAiEditSession(Contract(), Catalog);
            Assert.False(Ok(session.Execute(DocxAiEditSession.ToolFormatParagraphs, "{\"ids\":[1]}")));
            Assert.False(Ok(session.Execute(DocxAiEditSession.ToolFormatParagraphs, "{\"ids\":[99],\"bold\":true}")));
            Assert.False(Ok(session.Execute(DocxAiEditSession.ToolFormatParagraphs, "{\"ids\":[1],\"align\":\"diagonal\"}")));
            Assert.False(Ok(session.Execute(DocxAiEditSession.ToolFormatParagraphs, "{\"ids\":[1],\"font_size_pt\":200}")));
            Assert.Contains("black and white", Error(session.Execute(DocxAiEditSession.ToolFormatParagraphs, "{\"ids\":[1],\"color\":\"1F3864\"}")));
            Assert.True(Ok(new DocxAiEditSession(Contract(), Catalog).Execute(DocxAiEditSession.ToolFormatParagraphs, "{\"ids\":[1],\"black_text\":true}")));
            Assert.Equal(0, session.PendingEdits);
        }

        [Fact]
        public void ATag_ReplacesOnlyTheNamedPlaceholder_AndOnlyFromTheCatalog()
        {
            var session = new DocxAiEditSession(Contract(), Catalog);
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolInsertTag, "{\"id\":4,\"find\":\"............\",\"tag\":\"${EMPLOYEE_FullName}\"}")));
            Assert.Contains("not in the catalog", Error(session.Execute(DocxAiEditSession.ToolInsertTag, "{\"id\":6,\"find\":\"Plzeň\",\"tag\":\"EMPLOYEE_MadeUp\"}")));
            Assert.Contains("does not contain", Error(session.Execute(DocxAiEditSession.ToolInsertTag, "{\"id\":6,\"find\":\"Praha\",\"tag\":\"COMPANY_Name\"}")));
            Assert.Contains("does not contain", Error(session.Execute(DocxAiEditSession.ToolInsertTag, "{\"id\":5,\"find\":\"EMPLOYEE_BirthDate\",\"tag\":\"COMPANY_Name\"}")));

            var result = session.Apply();
            Assert.True(result.Ok, result.Problem);
            var texts = Texts(result.Docx!);
            Assert.Equal("jméno a příjmení: ${EMPLOYEE_FullName}", texts[3]);
            Assert.Equal(Texts(Contract()).Where((_, i) => i != 3), texts.Where((_, i) => i != 3));
        }

        [Fact]
        public void ATableAlreadyInTheDocument_LosesItsLines_AndGetsEqualColumns_TextStays()
        {
            var first = new DocxAiEditSession(Contract(), Catalog);
            Assert.True(Ok(first.Execute(DocxAiEditSession.ToolParagraphsToTable, "{\"ids\":[4,5,6],\"first_column_percent\":30}")));
            var withTable = first.Apply().Docx!;

            var session = new DocxAiEditSession(withTable, Catalog);
            Assert.Contains("TABLE 1: 3 row(s) x 2 column(s), with lines", session.Describe());
            Assert.Contains("no table 2", Error(session.Execute(DocxAiEditSession.ToolFormatTable, "{\"table\":2,\"borders\":\"none\"}")));
            Assert.Contains("2 columns", Error(session.Execute(DocxAiEditSession.ToolFormatTable, "{\"table\":1,\"column_percents\":[100]}")));
            Assert.Contains("black and white", Error(session.Execute(DocxAiEditSession.ToolFormatTable, "{\"table\":1,\"shading\":\"EEEEEE\"}")));
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolFormatTable, "{\"table\":1,\"borders\":\"none\",\"equal_columns\":true,\"vertical_align\":\"bottom\",\"cell_padding_pt\":3}")));
            Assert.Contains("already", Error(session.Execute(DocxAiEditSession.ToolFormatTable, "{\"table\":1,\"align\":\"center\"}")));

            var result = session.Apply();
            Assert.True(result.Ok, result.Problem);
            Assert.Contains("TABLE 1: 3 row(s) x 2 column(s), no lines", new DocxAiEditSession(result.Docx!, Catalog).Describe());
            var widths = With(result.Docx!, b => b.Descendants<GridColumn>().Select(c => int.Parse(c.Width!.Value!)).ToArray());
            Assert.True(Math.Abs(widths[0] - widths[1]) <= 1);
            Assert.Equal(string.Concat(Texts(withTable)), string.Concat(Texts(result.Docx!)));
        }

        [Fact]
        public void SeveralTagsInOneParagraph_AndTagsInEmptyPlaces_KeepEveryOtherLetter()
        {
            var first = new DocxAiEditSession(Contract(), Catalog);
            Assert.True(Ok(first.Execute(DocxAiEditSession.ToolInsertBlocks, "{\"position\":\"end\",\"blocks\":[{\"kind\":\"paragraph\",\"text\":\"společnost Firma s.r.o., IČO: 21432562, se sídlem Plzeň 1\"},{\"kind\":\"table\",\"rows\":[[\"státní občanství:\",\"\"]]}]}")));
            var doc = first.Apply().Docx!;

            var session = new DocxAiEditSession(doc, Catalog);
            var map = session.Describe();
            var line = map.Split('\n').First(l => l.Contains("21432562"));
            var id = int.Parse(line[1..line.IndexOfAny(new[] { ' ', ':' })]);
            var cell = map.Split('\n').Last(l => l.Contains("(empty)") && l.Contains("[table 1"));
            var cellId = int.Parse(cell[1..cell.IndexOf(' ')]);

            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolInsertTag, $"{{\"id\":{id},\"find\":\"Firma s.r.o.\",\"tag\":\"COMPANY_Name\"}}")));
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolInsertTag, $"{{\"id\":{id},\"find\":\"21432562\",\"tag\":\"EMPLOYEE_BirthDate\"}}")));
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolInsertTag, $"{{\"id\":{id},\"find\":\"Plzeň 1\",\"tag\":\"EMPLOYEE_FullName\"}}")));
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolInsertTag, $"{{\"id\":{cellId},\"find\":\"\",\"tag\":\"EMPLOYEE_FullName\"}}")));
            Assert.Contains("already has", Error(session.Execute(DocxAiEditSession.ToolInsertTag, $"{{\"id\":{cellId},\"find\":\"\",\"tag\":\"EMPLOYEE_FullName\"}}")));

            var result = session.Apply();
            Assert.True(result.Ok, result.Problem);
            var texts = Texts(result.Docx!);
            Assert.Contains("společnost ${COMPANY_Name}, IČO: ${EMPLOYEE_BirthDate}, se sídlem ${EMPLOYEE_FullName}", texts);
            Assert.Contains("${EMPLOYEE_FullName}", texts);
        }

        [Fact]
        public void TwoTagsAddedAtTheEndOfOneLine_StayInTheOrderAsked()
        {
            var session = new DocxAiEditSession(Contract(), Catalog);
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolInsertTag, "{\"id\":6,\"find\":\"\",\"tag\":\"EMPLOYEE_BirthDate\"}")));
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolInsertTag, "{\"id\":6,\"find\":\"\",\"tag\":\"EMPLOYEE_FullName\"}")));
            var result = session.Apply();
            Assert.True(result.Ok, result.Problem);
            Assert.Contains("Bydliště: Plzeň, Velenická 524/95 ${EMPLOYEE_BirthDate} ${EMPLOYEE_FullName}", Texts(result.Docx!));
        }

        [Fact]
        public void TagsGoRightAfterTheirLabels_InAParagraphWithLineBreaks()
        {
            byte[] doc;
            using (var stream = new MemoryStream())
            {
                using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
                {
                    var main = document.AddMainDocumentPart();
                    main.Document = new Document(new Body(new Paragraph(new Run(
                        new Text("jméno, příjmení:"), new Break(), new Text("Datum a místo narození:"), new Break(), new Text("Bydliště:")))));
                }
                doc = stream.ToArray();
            }

            var catalog = new[] { "EMPLOYEE_FullName", "EMPLOYEE_BirthDate", "EMPLOYEE_PassportCity", "EMPLOYEE_Address", "EMPLOYEE_Passport" };
            var session = new DocxAiEditSession(doc, catalog);
            Assert.Contains("jméno, příjmení:⏎Datum a místo narození:⏎Bydliště:", session.Describe());
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolInsertTag, "{\"id\":1,\"after\":\"jméno, příjmení:\",\"tag\":\"EMPLOYEE_FullName\"}")));
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolInsertTag, "{\"id\":1,\"after\":\"Datum a místo narození:⏎\",\"tag\":\"EMPLOYEE_BirthDate\"}")));
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolInsertTag, "{\"id\":1,\"after\":\"Datum a místo narození:\",\"tag\":\"EMPLOYEE_PassportCity\"}")));
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolInsertTag, "{\"id\":1,\"tag\":\"EMPLOYEE_Address\"}")));
            Assert.Contains("does not contain", Error(session.Execute(DocxAiEditSession.ToolInsertTag, "{\"id\":1,\"after\":\"Pas:\",\"tag\":\"EMPLOYEE_Passport\"}")));

            var result = session.Apply();
            Assert.True(result.Ok, result.Problem);
            Assert.Empty(session.SkippedChanges);
            var lines = With(result.Docx!, b => string.Concat(b.Descendants().Select(e => e is Text x ? x.Text : e is Break ? "|" : "")));
            Assert.Equal("jméno, příjmení: ${EMPLOYEE_FullName}|Datum a místo narození: ${EMPLOYEE_BirthDate} ${EMPLOYEE_PassportCity}|Bydliště: ${EMPLOYEE_Address}", lines);
        }

        [Fact]
        public void OneBadChange_DoesNotThrowAwayTheGoodOnes()
        {
            var session = new DocxAiEditSession(Contract(), Catalog);
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolFormatParagraphs, "{\"ids\":[1],\"bold\":true}")));
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolInsertTag, "{\"id\":4,\"find\":\"............\",\"tag\":\"EMPLOYEE_FullName\"}")));
            var result = session.Apply();
            Assert.True(result.Ok, result.Problem);
            Assert.Empty(session.SkippedChanges);
            Assert.Equal(2, session.Changes.Count);
        }

        [Fact]
        public void LabelValueLines_BecomeATable_WithTheSameTextAndTags()
        {
            var before = Contract();
            var session = new DocxAiEditSession(before, Catalog);
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolParagraphsToTable, "{\"ids\":[4,5,6],\"first_column_percent\":40,\"bold_second_column\":true}")));

            var result = session.Apply();
            Assert.True(result.Ok, result.Problem);
            var table = With(result.Docx!, b => b.Elements<Table>().Single().Elements<TableRow>()
                .Select(r => r.Elements<TableCell>().Select(c => string.Concat(c.Descendants<Text>().Select(t => t.Text))).ToArray()).ToArray());
            Assert.Equal(new[] { "jméno a příjmení:", "............" }, table[0]);
            Assert.Equal(new[] { "Datum narození:", "${EMPLOYEE_BirthDate}" }, table[1]);
            Assert.Equal(new[] { "Bydliště:", "Plzeň, Velenická 524/95" }, table[2]);
            Assert.Equal(string.Concat(Texts(before)).Replace(" ", ""), string.Concat(Texts(result.Docx!)).Replace(" ", ""));
        }

        [Fact]
        public void ATable_CannotTakeAPicture_OrSkipALine()
        {
            var session = new DocxAiEditSession(Contract(), Catalog);
            Assert.Contains("picture", Error(session.Execute(DocxAiEditSession.ToolParagraphsToTable, "{\"ids\":[6,7]}")));
            Assert.Contains("follow each other", Error(session.Execute(DocxAiEditSession.ToolParagraphsToTable, "{\"ids\":[4,6]}")));
        }

        [Fact]
        public void OnlyEmptyLinesCanBeRemoved_AndNeverAPicture()
        {
            var before = Contract();
            var session = new DocxAiEditSession(before, Catalog);
            Assert.Contains("not empty", Error(session.Execute(DocxAiEditSession.ToolRemoveEmptyParagraphs, "{\"ids\":[9]}")));
            Assert.Contains("picture", Error(session.Execute(DocxAiEditSession.ToolRemoveEmptyParagraphs, "{\"ids\":[7]}")));
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolRemoveEmptyParagraphs, "{\"ids\":[3,8]}")));

            var result = session.Apply();
            Assert.True(result.Ok, result.Problem);
            Assert.Equal(Texts(before).Where(t => t.Length > 0), Texts(result.Docx!).Where(t => t.Length > 0));
            Assert.Equal(7, Texts(result.Docx!).Length);
            Assert.Equal(1, With(result.Docx!, b => b.Descendants<Drawing>().Count()));
        }

        [Fact]
        public void NewContent_FromAFile_IsAdded_AndTheOldTextStays()
        {
            var before = Contract();
            var session = new DocxAiEditSession(before, Catalog);
            var json = "{\"position\":\"after\",\"after_id\":9,\"blocks\":[" +
                "{\"kind\":\"paragraph\",\"text\":\"Pracovní a mzdové podmínky\",\"bold\":true,\"align\":\"center\"}," +
                "{\"kind\":\"table\",\"rows\":[[\"Základní hrubá mzda\",\"144,- Kč/hod\"],[\"Stravování\",\"55 % z ceny oběda 105,- Kč\"]],\"bold_first_column\":true}]}";
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolInsertBlocks, json)));
            Assert.True(session.HasNewContent);
            Assert.Contains("144,- Kč/hod", session.NewContentText);

            var result = session.Apply();
            Assert.True(result.Ok, result.Problem);
            var texts = Texts(result.Docx!);
            Assert.Equal(Texts(before), texts.Take(9));
            Assert.Contains("144,- Kč/hod", texts);
            Assert.Contains("Pracovní a mzdové podmínky", texts);
            Assert.Equal(1, With(result.Docx!, b => b.Elements<Table>().Count()));
        }

        [Fact]
        public void NewContent_CannotInventATag()
        {
            var session = new DocxAiEditSession(Contract(), Catalog);
            Assert.Contains("not in the catalog", Error(session.Execute(DocxAiEditSession.ToolInsertBlocks,
                "{\"position\":\"end\",\"blocks\":[{\"text\":\"Mzda: ${EMPLOYEE_Salary}\"}]}")));
        }

        [Fact]
        public void NewContent_AfterARowTurnedIntoATable_GoesAfterTheTable()
        {
            var session = new DocxAiEditSession(Contract(), Catalog);
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolParagraphsToTable, "{\"ids\":[4,5,6]}")));
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolInsertBlocks, "{\"position\":\"after\",\"after_id\":5,\"blocks\":[{\"text\":\"Nový řádek\"}]}")));
            var result = session.Apply();
            Assert.True(result.Ok, result.Problem);
            Assert.True(With(result.Docx!, b => b.Elements<Table>().Single().NextSibling<Paragraph>() is { } p && p.InnerText == "Nový řádek"));
        }

        [Fact]
        public void ConflictingEdits_AreRefused()
        {
            var session = new DocxAiEditSession(Contract(), Catalog);
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolParagraphsToTable, "{\"ids\":[4,5]}")));
            Assert.False(Ok(session.Execute(DocxAiEditSession.ToolParagraphsToTable, "{\"ids\":[5,6]}")));
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolInsertTag, "{\"id\":4,\"find\":\"............\",\"tag\":\"EMPLOYEE_FullName\"}")));
            Assert.False(Ok(session.Execute(DocxAiEditSession.ToolInsertTag, "{\"id\":4,\"find\":\"......\",\"tag\":\"COMPANY_Name\"}")));
        }

        [Fact]
        public void TheOriginalIsNeverTouched_AndUnknownToolsDoNothing()
        {
            var before = Contract();
            var copy = before.ToArray();
            var session = new DocxAiEditSession(before, Catalog);
            Assert.False(Ok(session.Execute("rewrite_text", "{\"id\":9,\"text\":\"mzda 159 Kč\"}")));
            Assert.False(session.Apply().Ok);
            Assert.True(Ok(session.Execute(DocxAiEditSession.ToolFormatParagraphs, "{\"ids\":[9],\"italic\":true}")));
            Assert.True(session.Apply().Ok);
            Assert.Equal(copy, before);
            Assert.Equal(copy, session.Snapshot);
        }

        [Fact]
        public void AnAttachedWordFile_IsReadAsText()
        {
            var text = DocxAiEditSession.ReadWordText(Contract());
            Assert.Contains("PRACOVNÍ SMLOUVA", text);
            Assert.Contains("${EMPLOYEE_BirthDate}", text);
        }
    }
}
