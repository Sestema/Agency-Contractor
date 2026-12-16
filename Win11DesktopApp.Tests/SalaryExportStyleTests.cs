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

        private static string PdfText(string path)
        {
            using var pdf = DocLib.Instance.GetDocReader(path, new PageDimensions(1));
            var text = new StringBuilder();
            for (var p = 0; p < pdf.GetPageCount(); p++)
            {
                using var page = pdf.GetPageReader(p);
                text.Append(page.GetText());
            }
            return Squeeze(text.ToString());
        }

        private static string Squeeze(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

        private static string Money(decimal value) => Squeeze(value.ToString("N2", CultureInfo.CurrentCulture));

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

            var grand = ws.Column(1).CellsUsed().Single(c => c.GetString() == "Grand Total").Address.RowNumber;
            Assert.Equal(People().SumPayable() + 20000m, ws.Cell(grand, 3).GetValue<decimal>());

            decimal Stat(string label) => ws.Column(7).CellsUsed()
                .Where(c => c.GetString() == label && c.Address.RowNumber > total)
                .Select(c => ws.Cell(c.Address.RowNumber, 9).GetValue<decimal>()).Single();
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
                Assert.Contains(Money(value), styledText);
            }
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
            Assert.Contains(ws.CellsUsed(), c => c.GetString().StartsWith("Alfa s.r.o. · 2 people"));
            Assert.Contains("4 people", ws.Cell(2, 1).GetString());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("from-the-future")]
        public void UnknownStyle_MeansTheStandardLook(string? key) => Assert.True(SalaryExportStyles.Get(key).IsClassic);

        [Fact]
        public void Standard_IsTheDefault()
            => Assert.Equal(SalaryExportStyles.ClassicKey, new AppSettingsService.AppSettings().SalaryExportStyle);
    }
}
