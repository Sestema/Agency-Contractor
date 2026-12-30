using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;
using Docnet.Core;
using Docnet.Core.Models;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Xunit;

namespace Win11DesktopApp.Tests
{
    /// <summary>
    /// QuestPDF sometimes loses the text map of a PDF when another one is made at the same moment: the page looks right,
    /// but its text cannot be read. So these tests do not run together with others.
    /// </summary>
    [CollectionDefinition("SalaryPdfText", DisableParallelization = true)]
    public sealed class SalaryPdfTextCollection { }

    [Collection("SalaryPdfText")]
    public class SalaryExportStyleTests : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "salary-style-" + Guid.NewGuid().ToString("N"));

        internal static readonly List<CustomSalaryField> Fields = new()
        {
            new() { Id = "extra", Name = "Doplatek", Operation = FieldOperation.Add, Order = 1 },
            new() { Id = "housing", Name = "Ubytování", Operation = FieldOperation.Subtract, Order = 2 },
            new() { Id = "bonus", Name = "Bonus", Operation = FieldOperation.Add, Order = 3 }
        };

        internal static readonly List<FirmExpense> Expenses = new()
        {
            new() { FirmName = "Alfa s.r.o.", Name = "Ubytovna", Amount = 12000 },
            new() { FirmName = "Beta a.s.", Name = "Doprava", Amount = 8000 }
        };

        internal static readonly SalaryReportStatOptions AllStats = new(true, true, true, true, true);

        public SalaryExportStyleTests()
        {
            QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
            Directory.CreateDirectory(_folder);
        }

        public void Dispose() => Directory.Delete(_folder, true);

        public static IEnumerable<object[]> NewStyles()
            => SalaryExportStyles.All.Where(s => !s.IsClassic).Select(s => new object[] { s.Key });

        internal static SalaryEntry Person(
            string firm, string name, decimal hours, decimal rate, decimal advance, decimal extra, decimal housing, bool paid, string note = "")
        {
            var entry = new SalaryEntry
            {
                FirmName = firm, FullName = name, HoursWorked = hours, HourlyRate = rate, Advance = advance,
                Status = paid ? "paid" : "pending", Note = note, FieldDefinitions = Fields,
                CustomValues = new Dictionary<string, decimal> { ["extra"] = extra, ["housing"] = housing, ["bonus"] = 0 }
            };
            entry.RecalcNet();
            return entry;
        }

        private static List<SalaryEntry> People() => new()
        {
            Person("Beta a.s.", "Horák Ivan", 222, 130, 0, 3000, 0, true, "Doplatek 3000"),
            Person("Alfa s.r.o.", "Novák Petr", 225, 165, 0, 0, 3000, true),
            Person("Alfa s.r.o.", "Malá Eva", 125.5m, 165, 2000, 1500, 0, false),
            // In the minus: the row keeps it, the totals count 0.
            Person("Beta a.s.", "Dluh Jan", 39, 150, 0, 0, 7000, false)
        };

        private static SalaryStyledReport Report(SalaryExportColumnSelection? columns = null)
            => SalaryStyledReport.Build(2026, 10, People(), Fields, Expenses, columns, new SalaryPdfExportLabels(), "Kč", AllStats);

        [Theory]
        [MemberData(nameof(NewStyles))]
        public void Pdf_IsMadeForAFirmWithOnePerson(string key)
        {
            var path = Path.Combine(_folder, "one.pdf");
            foreach (var people in new[] { People().Take(1).ToList(), People().Skip(2).ToList() }) // alone, and in the first of two firms
            {
                var report = SalaryStyledReport.Build(2026, 10, people, Fields, Expenses, null, new SalaryPdfExportLabels(), "Kč", AllStats);
                SalaryStyledPdfExportService.GenerateToFile(path, report, SalaryExportStyles.Get(key));
                var text = PdfText(path);
                Assert.All(people, one => Assert.Contains(Squeeze(one.FirmName), text));
            }
        }

        private static string PdfText(string path) => string.Concat(PdfPages(path));

        private static List<string> PdfPages(string path)
        {
            using var pdf = DocLib.Instance.GetDocReader(path, new PageDimensions(1));
            var pages = new List<string>();
            for (var p = 0; p < pdf.GetPageCount(); p++)
            {
                using var page = pdf.GetPageReader(p);
                pages.Add(Squeeze(page.GetText()));
            }
            return pages;
        }

        private static string Squeeze(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

        private static string Money(decimal value) => Squeeze(value.ToString("N2", CultureInfo.CurrentCulture));

        /// <summary>The new styles drop ",00" from whole sums.</summary>
        private static string Amount(decimal value)
            => Squeeze(value.ToString(value == decimal.Truncate(value) ? "N0" : "N2", CultureInfo.CurrentCulture));

        [Theory]
        [MemberData(nameof(NewStyles))]
        public void Excel_KeepsTheSameSums_InEveryStyle(string key)
        {
            var path = Path.Combine(_folder, key + ".xlsx");
            SalaryStyledExcelExportService.GenerateToFile(path, "10", Report(), SalaryExportStyles.Get(key));

            using var wb = new XLWorkbook(path);
            var ws = wb.Worksheet(1);
            var headers = ws.Row(4).CellsUsed().ToDictionary(c => c.GetString(), c => c.Address.ColumnNumber);
            var total = ws.Column(1).CellsUsed().Single(c => c.GetString() == "Total").Address.RowNumber;
            decimal Total(string column) => ws.Cell(total, headers[column]).GetValue<decimal>();

            Assert.Equal(611.5m, Total("Hours"));
            Assert.Equal(People().Sum(e => e.GrossSalary), Total("Gross"));
            Assert.Equal(2000m, Total("Advance"));
            Assert.Equal(4500m, Total("+Doplatek"));
            Assert.Equal(10000m, Total("−Ubytování"));
            Assert.Equal(People().SumPayable(), Total("Net Pay"));

            var debtor = ws.Column(2).CellsUsed().Single(c => c.GetString() == "Dluh Jan").Address.RowNumber;
            Assert.Equal(-1150m, ws.Cell(debtor, headers["Net Pay"]).GetValue<decimal>());
            // The dash is only the look: the cell keeps a real zero.
            Assert.Equal(0m, ws.Cell(debtor, headers["Advance"]).GetValue<decimal>());

            // The summary: the label, then its number further right in the same row.
            decimal Stat(string label)
            {
                var cell = ws.CellsUsed().Single(c => c.GetString() == label && c.Address.RowNumber > total);
                return ws.Row(cell.Address.RowNumber).CellsUsed()
                    .First(c => c.Address.ColumnNumber > cell.Address.ColumnNumber && c.DataType == XLDataType.Number).GetValue<decimal>();
            }
            Assert.Equal(People().SumPayable() + 20000m, Stat("Grand Total"));
            Assert.Equal(People().Where(e => e.IsPaid).SumPayable(), Stat("Paid"));
            Assert.Equal(People().Where(e => !e.IsPaid).SumPayable(), Stat("Remaining"));
            Assert.Equal(4500m, Stat("Surcharges"));
            Assert.Equal(10000m, Stat("Deductions"));
        }

        [Theory]
        [MemberData(nameof(NewStyles))]
        public void Pdf_ShowsTheSameTotals_AsTheStandardPdf(string key)
        {
            var styled = Path.Combine(_folder, key + ".pdf");
            var classic = Path.Combine(_folder, key + "-classic.pdf");
            SalaryStyledPdfExportService.GenerateToFile(styled, Report(), SalaryExportStyles.Get(key));
            SalaryPdfExportService.GenerateToFile(classic, 2026, 10, People(), Fields, Expenses, new SalaryPdfExportLabels(), "Kč");

            var styledText = PdfText(styled);
            var classicText = PdfText(classic);
            foreach (var value in new[]
                     {
                         People().Sum(e => e.GrossSalary), People().SumPayable(), People().SumPayable() + 20000m, 4500m, 10000m, -1150m
                     })
            {
                Assert.Contains(Money(value), classicText);
                Assert.Contains(Amount(value), styledText);
                if (value == decimal.Truncate(value))
                    Assert.DoesNotContain(Money(value), styledText);
            }
        }

        [Theory]
        [MemberData(nameof(NewStyles))]
        public void Pdf_KeepsASmallFirmOnOnePage(string key)
        {
            var sizes = new[] { 2, 7, 1, 6, 8, 17, 14, 15, 6, 3, 32, 5, 11, 9, 4 };
            var people = sizes.SelectMany((size, f) => Enumerable.Range(0, size)
                .Select(i => Person($"Firma{f:00}", $"F{f:00}P{i:00}", 100, 150, 0, 0, 0, true))).ToList();
            var report = SalaryStyledReport.Build(2026, 10, people, Fields, Expenses, null, new SalaryPdfExportLabels(), "Kč", AllStats);

            foreach (var fontStep in new[] { 1, 3, 5 })
            {
                var path = Path.Combine(_folder, $"{key}-{fontStep}.pdf");
                SalaryStyledPdfExportService.GenerateToFile(path, report, SalaryExportStyles.Get(key), fontStep);
                var pages = PdfPages(path);

                for (var f = 0; f < sizes.Length; f++)
                {
                    var used = Enumerable.Range(0, sizes[f]).Select(i => pages.FindIndex(page => page.Contains($"F{f:00}P{i:00}"))).ToList();
                    Assert.DoesNotContain(-1, used);
                    Assert.Equal(used[0], pages.FindIndex(page => page.Contains($"Firma{f:00}")));
                    if (sizes[f] <= 15)
                        Assert.Single(used.Distinct());
                }
            }
        }

        [Fact]
        public void Pdf_SmallFirmTallerThanAPage_IsSplitAndNotLost()
        {
            var note = string.Join(" ", Enumerable.Repeat("dlouhá poznámka", 60));
            var people = Enumerable.Range(0, 12).Select(i => Person("Firma", $"F00P{i:00}", 100, 150, 0, 0, 0, true, note)).ToList();
            var report = SalaryStyledReport.Build(2026, 10, people, Fields, Expenses, null, new SalaryPdfExportLabels(), "Kč", AllStats);
            var path = Path.Combine(_folder, "long.pdf");
            SalaryStyledPdfExportService.GenerateToFile(path, report, SalaryExportStyles.Get("print"), 5);

            var pages = PdfPages(path);
            Assert.True(pages.Count > 1);
            Assert.All(people, person => Assert.Contains(pages, page => page.Contains(person.FullName)));
        }

        [Theory]
        [MemberData(nameof(NewStyles))]
        public void Pdf_LongNamesAndNotes_FitWithEveryFontSize(string key)
        {
            // The name and the note columns follow their text, but they never squeeze the numbers out of the page.
            var fields = Enumerable.Range(0, 6).Select(i => new CustomSalaryField
                { Id = $"x{i}", Name = $"Velmi dlouhý název {i}", Operation = FieldOperation.Add, Order = i }).ToList();
            var people = Enumerable.Range(0, 6).Select(i => Person("Firma", $"Hontsariuk-Svarychevska Valentyna Oleksandrivna {i}",
                204.5m, 145, 0, 0, 0, i % 2 == 0, "Za ubytování 3000 Kč + Doplatek k ubytování 4000 Kč (77=770) " + new string('x', 40))).ToList();
            var report = SalaryStyledReport.Build(2026, 10, people, fields, Expenses, null, new SalaryPdfExportLabels(), "Kč", AllStats);
            for (var step = SalaryExportFontScale.MinStep; step <= SalaryExportFontScale.MaxStep; step++)
            {
                var path = Path.Combine(_folder, $"{key}-wide-{step}.pdf");
                SalaryStyledPdfExportService.GenerateToFile(path, report, SalaryExportStyles.Get(key), step);
                Assert.Contains(PdfPages(path), page => page.Contains("Valentyna"));
            }
        }

        [Theory]
        [MemberData(nameof(NewStyles))]
        public void Excel_ColoursTheWholeRowOfAPaidPerson(string key)
        {
            var path = Path.Combine(_folder, key + "-paid.xlsx");
            var style = SalaryExportStyles.Get(key);
            SalaryStyledExcelExportService.GenerateToFile(path, "10", Report(), style);

            using var wb = new XLWorkbook(path);
            var ws = wb.Worksheet(1);
            foreach (var person in People())
            {
                var row = ws.Column(2).CellsUsed().Single(c => c.GetString() == person.DisplayName).Address.RowNumber;
                var last = Report().Columns.Count - 1; // the status cell has its own colour in one style
                var painted = Enumerable.Range(1, last).Count(c => ws.Cell(row, c).Style.Fill.BackgroundColor.Equals(XLColor.FromHtml(style.PaidRowBack)));
                Assert.Equal(person.IsPaid ? last : 0, painted);
            }
            Assert.DoesNotContain(style.PaidRowBack, new[] { "#FFFFFF", style.BandBack, style.BlockBack, style.NetBack });
        }

        [Theory]
        [MemberData(nameof(NewStyles))]
        public void HiddenColumns_AreMissing_AndTheFileIsStillCreated(string key)
        {
            var hidden = new SalaryExportColumnSelection(new[]
            {
                SalaryExportColumnKeys.Hours, SalaryExportColumnKeys.Rate, SalaryExportColumnKeys.Gross, SalaryExportColumnKeys.Advance,
                SalaryExportColumnKeys.Net, SalaryExportColumnKeys.Note, SalaryExportColumnKeys.Paid,
                SalaryExportColumnKeys.Custom("extra"), SalaryExportColumnKeys.Custom("housing"), SalaryExportColumnKeys.Custom("bonus")
            });
            var report = Report(hidden);
            Assert.Equal(new[] { SalaryReportColumnKind.Number, SalaryReportColumnKind.Name }, report.Columns.Select(c => c.Kind));

            SalaryStyledExcelExportService.GenerateToFile(Path.Combine(_folder, "h.xlsx"), "10", report, SalaryExportStyles.Get(key), 5);
            SalaryStyledPdfExportService.GenerateToFile(Path.Combine(_folder, "h.pdf"), report, SalaryExportStyles.Get(key), 5);
            Assert.True(new FileInfo(Path.Combine(_folder, "h.pdf")).Length > 1000);
        }

        [Theory]
        [MemberData(nameof(NewStyles))]
        public void People_AreNumberedFromOne_InEveryFirm(string key)
        {
            var path = Path.Combine(_folder, "numbers.xlsx");
            SalaryStyledExcelExportService.GenerateToFile(path, "10", Report(), SalaryExportStyles.Get(key));

            using var wb = new XLWorkbook(path);
            var ws = wb.Worksheet(1);
            int Number(string name) => ws.Cell(ws.Column(2).CellsUsed().Single(c => c.GetString() == name).Address.RowNumber, 1).GetValue<int>();
            Assert.Equal(new[] { 1, 2 }, new[] { Number("Malá Eva"), Number("Novák Petr") });
            Assert.Equal(new[] { 1, 2 }, new[] { Number("Dluh Jan"), Number("Horák Ivan") });
            Assert.Contains(ws.CellsUsed(), c => c.GetString() == "Alfa s.r.o." && c.IsMerged() && c.Address.RowNumber == 5);
            Assert.Contains("4 people", ws.Cell(2, 1).GetString());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("from-the-future")]
        public void UnknownStyle_MeansTheStandardLook(string? key) => Assert.True(SalaryExportStyles.Get(key).IsClassic);

        [Fact]
        public void ClassicExcel_HasEverybody_TheExpensesAndTheGrandTotal()
        {
            var entries = Report().Entries.ToList();
            var path = Path.Combine(_folder, "classic.xlsx");
            SalaryClassicExcelExportService.GenerateToFile(
                path, "10", 2026, 10, entries, Fields, Expenses, new SalaryPdfExportLabels(), "Kč", SalaryExportColumnSelection.All, AllStats);

            using var wb = new XLWorkbook(path);
            var ws = wb.Worksheet("10");
            Assert.Equal("10.2026", ws.Cell(1, 1).GetString());
            var names = ws.Column(2).CellsUsed().Select(c => c.GetString()).ToList();
            Assert.All(entries, e => Assert.Contains(e.DisplayName, names));
            var row = ws.Column(1).CellsUsed().Single(c => c.GetString() == "Grand Total").Address.RowNumber;
            Assert.Equal(entries.SumPayable() + 20000m, ws.Cell(row, 2).GetValue<decimal>());
            Assert.Equal("#,##0.00 \"Kč\"", ws.Cell(row, 2).Style.NumberFormat.Format);
        }

        [Fact]
        public void Standard_IsTheDefault()
            => Assert.Equal(SalaryExportStyles.ClassicKey, new AppSettingsService.AppSettings().SalaryExportStyle);
    }
}
