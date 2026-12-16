using System;
using System.Collections.Generic;
using System.Linq;
using ClosedXML.Excel;
using Win11DesktopApp.Models;
using Kind = Win11DesktopApp.Services.SalaryReportColumnKind;

namespace Win11DesktopApp.Services
{
    /// <summary>Salary report in Excel in one of the new styles. «Classic» stays in SalaryViewModel.</summary>
    public static class SalaryStyledExcelExportService
    {
        // A zero is shown as a dash, but the cell keeps the real 0 for formulas.
        private const string Money = "#,##0.00;-#,##0.00;\"–\"";
        private const string Hours = "#,##0.0;-#,##0.0;\"–\"";
        private const string WholeRate = "#,##0;-#,##0;\"–\"";
        private const string Text = "#1F2933";
        private const string ZeroText = "#A9B0B8";
        private const double NoteWidth = 42;
        private const int StatLabelColumn = 7;
        private const int StatValueColumn = 9;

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

            SetColumnWidths(ws, report, headerRow, row);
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
            Put(ws.Cell(row, 1), report.FirmCaption(firm, style), style.BandText, bold: true, size: firmFont);
            var band = ws.Range(row, 1, row, columns.Count);
            band.Merge();
            band.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            band.Style.Fill.BackgroundColor = XLColor.FromHtml(style.BandBack);
            BottomLine(band, style.StrongLines ? style.BandText : style.Line);
            ws.Row(row).Height = firmFont + (style.StrongLines ? 18 : 12);
            if (style.StrongLines)
                band.Style.Alignment.Vertical = XLAlignmentVerticalValues.Bottom;
            row++;

            for (var i = 0; i < firm.Entries.Count; i++, row++)
            {
                var range = ws.Range(row, 1, row, columns.Count);
                range.Style.Fill.BackgroundColor = XLColor.FromHtml(i % 2 == 1 ? style.AltRowBack : "#FFFFFF");
                BottomLine(range, style.Line);
                var noteLines = 1;
                for (var c = 0; c < columns.Count; c++)
                {
                    WriteCell(ws.Cell(row, c + 1), columns[c], firm.Entries[i], i + 1, report, style);
                    if (columns[c].Kind == Kind.Note) noteLines = NoteLines(firm.Entries[i].Note, font);
                }
                ws.Row(row).Height = RowHeight(font, noteLines);
            }

            if (style.FirmTotalRow)
            {
                WriteTotals(ws, row, report, firm.Entries, report.Labels.FirmTotal, style.BlockText, withSymbol: false);
                ws.Range(row, 1, row, columns.Count).Style.Fill.BackgroundColor = XLColor.FromHtml(style.BlockBack);
                ws.Row(row).Height = RowHeight(font, 1);
                row++;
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
                    if (isNet && style.NetBack.Length > 0)
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml(style.NetBack);
                    break;
            }
            cell.Style.Alignment.Horizontal = Align(column.Kind);
            if (column.Kind == Kind.Note) cell.Style.Alignment.Indent = 1;
        }

        private static double RowHeight(double font, int lines) => lines * font * 1.35 + 5;

        // Excel does not grow a row by itself once its height is set, so the lines are counted with a reserve.
        private static int NoteLines(string? note, double font)
            => string.IsNullOrEmpty(note) ? 1 : Math.Min(note.Split('\n').Sum(line => line.Length / (int)(NoteWidth * 12 / font) + 1), 20);

        private static void WriteTotals(
            IXLWorksheet ws, int row, SalaryStyledReport report, IReadOnlyList<SalaryEntry> entries,
            string caption, string color, bool withSymbol)
        {
            Put(ws.Cell(row, 1), caption, color, bold: true);
            for (var c = 0; c < report.Columns.Count; c++)
            {
                var column = report.Columns[c];
                if (column.Total(entries) is not { } total) continue;
                var format = withSymbol && column.Kind == Kind.Net ? Currency(report.Symbol, true) : FormatOf(column.Kind, total);
                PutNumber(ws.Cell(row, c + 1), total, format, color, bold: true, mutedZero: false);
            }
        }

        private static void WriteEnding(IXLWorksheet ws, int row, SalaryStyledReport report, SalaryExportStyle style, double font)
        {
            var labels = report.Labels;
            var whole = Currency(report.Symbol, false);
            WriteStats(ws, row, report, style, whole);

            if (report.Expenses.Count > 0)
            {
                Label(ws, row, labels.FirmExpenses, style.BlockText, bold: true);
                Block(ws.Range(row, 1, row, 5), style);
                row++;
                foreach (var expense in report.Expenses)
                {
                    Label(ws, row, expense.FirmName, Text);
                    ws.Range(row, 3, row, 4).Merge();
                    Put(ws.Cell(row, 3), expense.Name, style.MutedText);
                    ws.Cell(row, 3).Style.Alignment.ShrinkToFit = true;
                    PutNumber(ws.Cell(row, 5), expense.Amount, whole, Text, bold: false);
                    BottomLine(ws.Range(row, 1, row, 5), style.Line);
                    row++;
                }
                Label(ws, row, labels.ExpenseTotal, style.BlockText, bold: true);
                PutNumber(ws.Cell(row, 5), report.ExpensesTotal, whole, style.BlockText, bold: true);
                Block(ws.Range(row, 1, row, 5), style);
                row += 2;
            }

            Label(ws, row, labels.GrandTotal, style.TotalText, bold: true, size: font + 2);
            ws.Range(row, 3, row, 5).Merge();
            PutNumber(ws.Cell(row, 3), report.GrandTotal, Currency(report.Symbol, true), style.TotalText, bold: true);
            ws.Cell(row, 3).Style.Font.FontSize = font + 2;
            PaintStrong(ws.Range(row, 1, row, 5), style.TotalBack, style.TotalText, style.StrongLines);
            ws.Row(row).Height = font + 15;
            row += 2;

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
                ws.Range(row, 3, row, 4).Merge();
                PutNumber(ws.Cell(row, 3), firm.Payable, whole, Text, bold: true);
                PutNumber(ws.Cell(row, 5), firm.Hours, Hours, Text, bold: false);
                BottomLine(ws.Range(row, 1, row, 5), style.Line);
                row++;
            }
        }

        private static void WriteStats(IXLWorksheet ws, int row, SalaryStyledReport report, SalaryExportStyle style, string format)
        {
            foreach (var stat in report.Stats)
            {
                ws.Range(row, StatLabelColumn, row, StatValueColumn - 1).Merge();
                Put(ws.Cell(row, StatLabelColumn), stat.Label, style.BlockText);
                PutNumber(ws.Cell(row, StatValueColumn), stat.Value, format, style.BlockText, bold: true, mutedZero: false);
                Block(ws.Range(row, StatLabelColumn, row, StatValueColumn), style);
                row++;
            }
        }

        private static void SetColumnWidths(IXLWorksheet ws, SalaryStyledReport report, int headerRow, int lastRow)
        {
            for (var c = 1; c <= Math.Max(report.Columns.Count, StatValueColumn); c++)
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
                    // This column also holds the firm names of the tables at the end.
                    var longest = report.Entries
                        .Select(e => e.DisplayName?.Length ?? 0)
                        .Concat(report.Firms.Select(f => f.Name.Length))
                        .DefaultIfEmpty(0).Max();
                    ws.Column(c).Width = Math.Clamp(longest * 1.2 + 3, 30, 55);
                }
                else if (kind == Kind.Note)
                {
                    ws.Column(c).Width = NoteWidth;
                }
                else
                {
                    ws.Column(c).AdjustToContents(headerRow + 1, lastRow);
                    ws.Column(c).Width = Math.Max(ws.Column(c).Width + 1.5, 14);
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
            Kind.Number or Kind.Paid => XLAlignmentHorizontalValues.Center,
            _ => XLAlignmentHorizontalValues.Right
        };

        private static string FormatOf(Kind kind, decimal value) => kind switch
        {
            Kind.Hours => Hours,
            Kind.Rate when value == decimal.Truncate(value) => WholeRate,
            _ => Money
        };

        private static string Currency(string symbol, bool decimals)
            => $"{(decimals ? "#,##0.00" : "#,##0")} \"{symbol.Replace("\"", "\"\"")}\"";
    }
}
