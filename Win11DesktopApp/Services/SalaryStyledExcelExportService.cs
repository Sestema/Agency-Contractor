using System;
using System.Collections.Generic;
using System.Linq;
using ClosedXML.Excel;
using Win11DesktopApp.Models;
using Kind = Win11DesktopApp.Services.SalaryReportColumnKind;

namespace Win11DesktopApp.Services
{
    /// <summary>Salary report in Excel in one of the new styles. «Classic» is SalaryClassicExcelExportService.</summary>
    public static class SalaryStyledExcelExportService
    {
        // A zero is shown as a dash, but the cell keeps the real 0 for formulas.
        // Money shows its haléře only when it has them: 50 400 rather than 50 400,00.
        private const string WholeMoney = "#,##0;-#,##0;\"–\"";
        private const string Money = "#,##0.00;-#,##0.00;\"–\"";
        private const string Hours = "#,##0.0;-#,##0.0;\"–\"";
        private const string WholeHours = "#,##0;-#,##0;\"–\"";
        private const string Text = "#1F2933";
        private const string ZeroText = "#A9B0B8";
        // A note stays on one line up to about 75 characters; only a longer one wraps.
        private const double NoteWidth = 80;
        // The totals of the summary stand on the right: label in G–I, value in J.
        private const int SummaryFirst = 7;
        private const int SummaryValue = 10;

        public static void GenerateToFile(
            string outputPath, string sheetName, SalaryStyledReport report, SalaryExportStyle style,
            int fontStep = SalaryExportFontScale.DefaultStep)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet(sheetName);
            var font = SalaryExportFontScale.ExcelTable(fontStep);
            var firmFont = SalaryExportFontScale.ExcelFirm(fontStep);
            var count = report.Columns.Count;

            ws.ShowGridLines = false;
            ws.Style.Font.FontSize = font;
            ws.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

            Put(ws.Cell(1, 1), report.Title, style.TitleText, bold: true, size: firmFont + 6);
            Put(ws.Cell(2, 1), report.Subtitle, style.BandText, size: font);
            ws.Row(1).Height = firmFont + 22;
            ws.Row(2).Height = RowHeight(font, 1) + 4;
            for (var r = 1; r <= 2; r++)
            {
                var title = ws.Range(r, 1, r, count);
                title.Style.Fill.BackgroundColor = XLColor.FromHtml(style.BandBack);
                title.Merge();
                title.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            }
            Frame(ws.Range(1, 1, 2, count), style);
            ws.Row(3).Height = 8;

            const int headerRow = 4;
            for (var c = 0; c < count; c++)
            {
                var cell = ws.Cell(headerRow, c + 1);
                Put(cell, report.Columns[c].Title, style.HeaderText, bold: true);
                cell.Style.Alignment.Horizontal = Align(report.Columns[c].Kind);
                cell.Style.Alignment.WrapText = true;
                if (report.Columns[c].Kind == Kind.Note) cell.Style.Alignment.Indent = 1;
            }
            PaintStrong(ws.Range(headerRow, 1, headerRow, count), style.HeaderBack, style.HeaderText, style.StrongLines);
            ws.Row(headerRow).Height = RowHeight(font, report.Columns.Any(c => c.Title.Length > 13) ? 2 : 1) + 4;

            var row = headerRow + 1;
            foreach (var firm in report.Firms)
                row = WriteFirm(ws, row, firm, report, style, font, firmFont);

            WriteTotals(ws, row, report, report.Entries, report.Labels.Total, style.TotalText, withSymbol: true);
            PaintStrong(ws.Range(row, 1, row, count), style.TotalBack, style.TotalText, style.StrongLines);
            ws.Row(row).Height = font + 13;
            if (style.Framed)
            {
                ColumnLines(ws.Range(headerRow, 1, headerRow, count), style);
                ColumnLines(ws.Range(row, 2, row, count), style);
                Frame(ws.Range(headerRow, 1, row, count), style);
            }

            SetColumnWidths(ws, report, style, font, headerRow, row);
            WriteEnding(ws, row + 2, report, style, font);

            ws.SheetView.FreezeRows(headerRow);
            ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
            ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
            ws.PageSetup.FitToPages(1, 0);
            ws.PageSetup.SetRowsToRepeatAtTop(headerRow, headerRow);
            ws.PageSetup.Margins.SetLeft(0.3).SetRight(0.3).SetTop(0.4).SetBottom(0.4);
            wb.SaveAs(outputPath);
        }

        private static int WriteFirm(
            IXLWorksheet ws, int row, SalaryReportFirm firm, SalaryStyledReport report, SalaryExportStyle style, double font, double firmFont)
        {
            var columns = report.Columns;
            Put(ws.Cell(row, 1), firm.Name, style.BandText, bold: true, size: firmFont);
            var band = ws.Range(row, 1, row, columns.Count);
            band.Merge();
            band.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            band.Style.Fill.BackgroundColor = XLColor.FromHtml(style.BandBack);
            BottomLine(band, style.StrongLines ? style.BandText : style.Line);
            if (style.Framed)
            {
                // The line above belongs to both rows; under the header the strong header line stays.
                if (firm != report.Firms[0])
                {
                    BottomLine(ws.Range(row - 1, 1, row - 1, columns.Count), style.BandText);
                    band.Style.Border.TopBorder = XLBorderStyleValues.Thin;
                    band.Style.Border.TopBorderColor = XLColor.FromHtml(style.BandText);
                }
            }
            var airAbove = style.StrongLines && !style.Framed;
            ws.Row(row).Height = firmFont + (airAbove ? 18 : 12);
            if (airAbove)
                band.Style.Alignment.Vertical = XLAlignmentVerticalValues.Bottom;
            row++;

            for (var i = 0; i < firm.Entries.Count; i++, row++)
            {
                var range = ws.Range(row, 1, row, columns.Count);
                range.Style.Fill.BackgroundColor = XLColor.FromHtml(firm.Entries[i].IsPaid ? style.PaidRowBack : "#FFFFFF");
                BottomLine(range, style.Line);
                var noteLines = 1;
                for (var c = 0; c < columns.Count; c++)
                {
                    WriteCell(ws.Cell(row, c + 1), columns[c], firm.Entries[i], i + 1, report, style);
                    if (columns[c].Kind == Kind.Note) noteLines = NoteLines(firm.Entries[i].Note, font, NoteColumnWidth(report, font));
                }
                if (style.Framed) ColumnLines(range, style);
                ws.Row(row).Height = RowHeight(font, noteLines);
            }

            return row;
        }

        private static void WriteCell(
            IXLCell cell, SalaryReportColumn column, SalaryEntry entry, int number, SalaryStyledReport report, SalaryExportStyle style)
        {
            switch (column.Kind)
            {
                case Kind.Number:
                    Put(cell, string.Empty, style.MutedText);
                    cell.Value = number;
                    break;
                case Kind.Name:
                    Put(cell, entry.DisplayName, Text, bold: true);
                    break;
                case Kind.Note:
                    Put(cell, entry.Note ?? string.Empty, style.MutedText);
                    cell.Style.Alignment.WrapText = true;
                    break;
                case Kind.Paid when style.StatusAsText:
                    Put(cell, report.PaidMark(entry, style),
                        entry.IsPaid ? SalaryExportStyles.StatusPaidText : SalaryExportStyles.StatusWaitingText);
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml(
                        entry.IsPaid ? SalaryExportStyles.StatusPaidBack : SalaryExportStyles.StatusWaitingBack);
                    break;
                case Kind.Paid:
                    Put(cell, report.PaidMark(entry, style), style.PaidText, bold: entry.IsPaid);
                    break;
                default:
                    var isNet = column.Kind == Kind.Net;
                    var value = column.Value!(entry);
                    PutNumber(cell, value, FormatOf(column.Kind, value),
                        isNet ? style.NetText : column.Kind == Kind.Advance ? style.AdvanceText : Text, isNet);
                    if (isNet && style.NetBack.Length > 0 && !entry.IsPaid)
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml(style.NetBack);
                    break;
            }
            cell.Style.Alignment.Horizontal = Align(column.Kind);
            if (column.Kind == Kind.Note) cell.Style.Alignment.Indent = 1;
        }

        private static double RowHeight(double font, int lines) => lines * font * 1.35 + 5;

        // Excel does not grow a row by itself once its height is set, so the lines are counted with a reserve.
        private static int NoteLines(string? note, double font, double width)
            => string.IsNullOrEmpty(note) ? 1 : Math.Min(note.Split('\n').Sum(line => line.Length / Math.Max((int)(width * 12 / font) - 2, 1) + 1), 20);

        // Excel measures a column in characters of an 11 pt font.
        private static double Chars(int length, double font, double factor) => length * factor * font / 11 + 3;

        /// <summary>As wide as the longest name, not wider.</summary>
        private static double NameColumnWidth(SalaryStyledReport report, double font)
        {
            var longest = report.Entries.Select(e => e.DisplayName?.Length ?? 0).DefaultIfEmpty(0).Max();
            return Math.Clamp(Chars(longest, font, 1.15), 16, 45);
        }

        /// <summary>As wide as the longest line of a note, but not wider than <see cref="NoteWidth"/>: a longer note wraps.</summary>
        private static double NoteColumnWidth(SalaryStyledReport report, double font)
        {
            var longest = report.Entries
                .SelectMany(e => (e.Note ?? string.Empty).Split('\n'))
                .Select(line => line.Trim().Length)
                .Append(report.Labels.ColNote.Length)
                .Max();
            return Math.Clamp(Chars(longest, font, 1.05), 12, NoteWidth);
        }

        private static void WriteTotals(
            IXLWorksheet ws, int row, SalaryStyledReport report, IReadOnlyList<SalaryEntry> entries,
            string caption, string color, bool withSymbol)
        {
            Put(ws.Cell(row, 1), caption, color, bold: true);
            for (var c = 0; c < report.Columns.Count; c++)
            {
                var column = report.Columns[c];
                if (column.Total(entries) is not { } total) continue;
                var format = withSymbol && column.Kind == Kind.Net ? Currency(report.Symbol, total) : FormatOf(column.Kind, total);
                PutNumber(ws.Cell(row, c + 1), total, format, color, bold: true, mutedZero: false);
                ws.Cell(row, c + 1).Style.Alignment.Horizontal = Align(column.Kind);
            }
        }

        /// <summary>
        /// The summary at the end, like in the PDF: the firms on the left (columns A–E),
        /// the totals beside them on the right (columns G–J).
        /// </summary>
        private static void WriteEnding(IXLWorksheet ws, int row, SalaryStyledReport report, SalaryExportStyle style, double font)
        {
            var labels = report.Labels;
            var top = row;
            var tall = new HashSet<int>();

            // Left: the firms.
            Label(ws, row, labels.ColFirm, style.HeaderText, bold: true);
            ws.Range(row, 3, row, 4).Merge();
            Put(ws.Cell(row, 3), labels.ColAmount, style.HeaderText, bold: true);
            Put(ws.Cell(row, 5), labels.ColHours, style.HeaderText, bold: true);
            ws.Range(row, 3, row, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
            PaintStrong(ws.Range(row, 1, row, 5), style.HeaderBack, style.HeaderText, style.StrongLines);
            row++;
            foreach (var firm in report.FirmsByGross)
            {
                Label(ws, row, firm.Name, Text);
                // The name column fits the people, so a longer firm name goes on two lines.
                if (Chars(firm.Name.Length, font, 1.05) > ws.Column(1).Width + ws.Column(2).Width)
                {
                    ws.Cell(row, 1).Style.Alignment.ShrinkToFit = false;
                    ws.Cell(row, 1).Style.Alignment.WrapText = true;
                    tall.Add(row);
                }
                ws.Range(row, 3, row, 4).Merge();
                PutNumber(ws.Cell(row, 3), firm.Payable, Currency(report.Symbol, firm.Payable), Text, bold: true);
                PutNumber(ws.Cell(row, 5), firm.Hours, FormatOf(Kind.Hours, firm.Hours), Text, bold: false);
                BottomLine(ws.Range(row, 1, row, 5), style.Line);
                row++;
            }
            if (style.Framed)
            {
                ColumnLines(ws.Range(top, 2, row - 1, 2), style);
                ColumnLines(ws.Range(top, 4, row - 1, 4), style);
            }
            Frame(ws.Range(top, 1, row - 1, 5), style);
            Pad(ws.Range(top, 1, row - 1, 5));
            var bottom = row - 1;

            // Right: the totals.
            row = top;
            if (report.Stats.Count > 0)
            {
                var first = row;
                foreach (var stat in report.Stats)
                {
                    SideLabel(ws, row, SummaryFirst, SummaryValue - 1, stat.Label, style.BlockText);
                    PutNumber(ws.Cell(row, SummaryValue), stat.Value, Currency(report.Symbol, stat.Value), style.BlockText, bold: true, mutedZero: false);
                    Block(ws.Range(row, SummaryFirst, row, SummaryValue), style);
                    row++;
                }
                Frame(ws.Range(first, SummaryFirst, row - 1, SummaryValue), style);
                Pad(ws.Range(first, SummaryFirst, row - 1, SummaryValue));
                row++;
            }

            if (report.Expenses.Count > 0)
            {
                var first = row;
                SideLabel(ws, row, SummaryFirst, SummaryValue, labels.FirmExpenses, style.BlockText, bold: true);
                Block(ws.Range(row, SummaryFirst, row, SummaryValue), style);
                row++;
                foreach (var expense in report.Expenses)
                {
                    SideLabel(ws, row, SummaryFirst, SummaryFirst + 1, expense.FirmName, Text);
                    Put(ws.Cell(row, SummaryValue - 1), expense.Name, style.MutedText);
                    ws.Cell(row, SummaryValue - 1).Style.Alignment.ShrinkToFit = true;
                    PutNumber(ws.Cell(row, SummaryValue), expense.Amount, Currency(report.Symbol, expense.Amount), Text, bold: false);
                    BottomLine(ws.Range(row, SummaryFirst, row, SummaryValue), style.Line);
                    row++;
                }
                SideLabel(ws, row, SummaryFirst, SummaryValue - 1, labels.ExpenseTotal, style.BlockText, bold: true);
                PutNumber(ws.Cell(row, SummaryValue), report.ExpensesTotal, Currency(report.Symbol, report.ExpensesTotal), style.BlockText, bold: true);
                Block(ws.Range(row, SummaryFirst, row, SummaryValue), style);
                Frame(ws.Range(first, SummaryFirst, row, SummaryValue), style);
                Pad(ws.Range(first, SummaryFirst, row, SummaryValue));
                row += 2;
            }

            SideLabel(ws, row, SummaryFirst, SummaryValue - 1, labels.GrandTotal, style.TotalText, bold: true, size: font + 2);
            PutNumber(ws.Cell(row, SummaryValue), report.GrandTotal, Currency(report.Symbol, report.GrandTotal), style.TotalText, bold: true);
            ws.Cell(row, SummaryValue).Style.Font.FontSize = font + 2;
            PaintStrong(ws.Range(row, SummaryFirst, row, SummaryValue), style.TotalBack, style.TotalText, style.StrongLines);
            Frame(ws.Range(row, SummaryFirst, row, SummaryValue), style);
            Pad(ws.Range(row, SummaryFirst, row, SummaryValue));
            var grandRow = row;

            // The same row height as the people above, so the summary does not look squeezed.
            for (var r = top; r <= Math.Max(bottom, grandRow); r++)
                ws.Row(r).Height = RowHeight(font, 1) + 3;
            ws.Row(grandRow).Height = font + 15;
            foreach (var r in tall) ws.Row(r).Height = RowHeight(font, 2) + 3;
        }

        private static void SideLabel(IXLWorksheet ws, int row, int from, int to, string text, string color, bool bold = false, double? size = null)
        {
            if (to > from) ws.Range(row, from, row, to).Merge();
            Put(ws.Cell(row, from), text, color, bold, size);
            ws.Cell(row, from).Style.Alignment.ShrinkToFit = true;
        }

        /// <summary>The text of the summary steps back from the frame instead of touching it.</summary>
        private static void Pad(IXLRange range)
        {
            foreach (var cell in range.Cells())
            {
                var horizontal = cell.Style.Alignment.Horizontal;
                if (horizontal is not (XLAlignmentHorizontalValues.Right or XLAlignmentHorizontalValues.Center))
                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                if (horizontal != XLAlignmentHorizontalValues.Center) cell.Style.Alignment.Indent = 1;
                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            }
        }

        private static void SetColumnWidths(IXLWorksheet ws, SalaryStyledReport report, SalaryExportStyle style, double font, int headerRow, int lastRow)
        {
            for (var c = 1; c <= Math.Max(report.Columns.Count, SummaryValue); c++)
            {
                if (c > report.Columns.Count)
                {
                    ws.Column(c).Width = 15;
                    continue;
                }
                var kind = report.Columns[c - 1].Kind;
                if (kind == Kind.Number)
                {
                    ws.Column(c).Width = 6;
                }
                else if (kind == Kind.Name)
                {
                    // A long firm name in the summary at the end wraps instead (see WriteEnding).
                    ws.Column(c).Width = NameColumnWidth(report, font);
                }
                else if (kind == Kind.Note)
                {
                    ws.Column(c).Width = NoteColumnWidth(report, font);
                }
                else
                {
                    ws.Column(c).AdjustToContents(headerRow + 1, lastRow);
                    ws.Column(c).Width = Math.Max(ws.Column(c).Width + (style.Framed ? 3.5 : 1.5), 14);
                }
            }
        }

        /// <summary>The left text of the tables at the end: the number column alone is too narrow for it.</summary>
        private static void Label(IXLWorksheet ws, int row, string text, string color, bool bold = false, double? size = null)
        {
            ws.Range(row, 1, row, 2).Merge();
            Put(ws.Cell(row, 1), text, color, bold, size);
            ws.Cell(row, 1).Style.Alignment.ShrinkToFit = true;
        }

        private static void Put(IXLCell cell, string text, string color, bool bold = false, double? size = null)
        {
            cell.Value = text;
            cell.Style.Font.FontColor = XLColor.FromHtml(color);
            cell.Style.Font.Bold = bold;
            if (size != null) cell.Style.Font.FontSize = size.Value;
        }

        private static void PutNumber(IXLCell cell, decimal value, string format, string color, bool bold, bool mutedZero = true)
        {
            cell.Value = value;
            cell.Style.NumberFormat.Format = format;
            cell.Style.Font.FontColor = XLColor.FromHtml(value == 0m && mutedZero ? ZeroText : color);
            cell.Style.Font.Bold = bold;
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
        }

        private static void PaintStrong(IXLRange range, string back, string line, bool strongLines)
        {
            range.Style.Fill.BackgroundColor = XLColor.FromHtml(back);
            if (!strongLines) return;
            range.Style.Border.TopBorder = XLBorderStyleValues.Medium;
            range.Style.Border.TopBorderColor = XLColor.FromHtml(line);
            range.Style.Border.BottomBorder = XLBorderStyleValues.Medium;
            range.Style.Border.BottomBorderColor = XLColor.FromHtml(line);
        }

        private static void Frame(IXLRange range, SalaryExportStyle style)
        {
            if (!style.Framed) return;
            range.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
            range.Style.Border.OutsideBorderColor = XLColor.FromHtml(style.BandText);
        }

        /// <summary>Light lines between the columns: a line on the right of every cell, and the text steps back from it.</summary>
        private static void ColumnLines(IXLRange range, SalaryExportStyle style)
        {
            range.Style.Border.RightBorder = XLBorderStyleValues.Thin;
            range.Style.Border.RightBorderColor = XLColor.FromHtml(style.Line);
            foreach (var cell in range.Cells())
            {
                if (cell.Style.Alignment.Horizontal is XLAlignmentHorizontalValues.Left or XLAlignmentHorizontalValues.Right)
                    cell.Style.Alignment.Indent = 1;
            }
        }

        private static void Block(IXLRange range, SalaryExportStyle style)
        {
            range.Style.Fill.BackgroundColor = XLColor.FromHtml(style.BlockBack);
            BottomLine(range, style.Line);
        }

        private static void BottomLine(IXLRange range, string color)
        {
            range.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
            range.Style.Border.BottomBorderColor = XLColor.FromHtml(color);
        }

        private static XLAlignmentHorizontalValues Align(Kind kind) => kind switch
        {
            Kind.Name or Kind.Note => XLAlignmentHorizontalValues.Left,
            // The numbers stand in the middle of their column.
            _ => XLAlignmentHorizontalValues.Center
        };

        private static string FormatOf(Kind kind, decimal value) => kind switch
        {
            Kind.Hours => HasHalere(value) ? Hours : WholeHours,
            _ => HasHalere(value) ? Money : WholeMoney
        };

        private static string Currency(string symbol, decimal value)
            => $"{(HasHalere(value) ? "#,##0.00" : "#,##0")} \"{symbol.Replace("\"", "\"\"")}\"";

        private static bool HasHalere(decimal value) => value != decimal.Truncate(value);
    }
}
