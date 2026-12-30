using System;
using System.Collections.Generic;
using System.Linq;
using ClosedXML.Excel;
using Win11DesktopApp.Models;

namespace Win11DesktopApp.Services
{
    /// <summary>The «Classic» salary report in Excel. The server draws it for a phone with this very code.</summary>
    public sealed class SalaryClassicExcelExportService
    {
        private readonly int _year;
        private readonly int _month;
        private readonly IReadOnlyList<FirmExpense> _expenses;
        private readonly SalaryPdfExportLabels _labels;
        private readonly SalaryReportStatOptions _stats;
        private readonly string _money;
        private readonly string _wholeMoney;

        private SalaryClassicExcelExportService(
            int year, int month, IReadOnlyList<FirmExpense> expenses, SalaryPdfExportLabels labels, string currencySymbol, SalaryReportStatOptions stats)
        {
            _year = year;
            _month = month;
            _expenses = expenses;
            _labels = labels;
            _stats = stats;
            var symbol = currencySymbol.Replace("\"", "\"\"");
            _money = $"#,##0.00 \"{symbol}\"";
            _wholeMoney = $"#,##0 \"{symbol}\"";
        }

        public static void GenerateToFile(
            string outputPath,
            string sheetName,
            int year,
            int month,
            List<SalaryEntry> entries,
            List<CustomSalaryField> fields,
            IReadOnlyList<FirmExpense> expenses,
            SalaryPdfExportLabels labels,
            string? currencySymbol,
            SalaryExportColumnSelection columns,
            SalaryReportStatOptions stats,
            int fontStep = SalaryExportFontScale.DefaultStep)
            => new SalaryClassicExcelExportService(year, month, expenses, labels, currencySymbol ?? "Kč", stats)
                .Write(outputPath, sheetName, entries, fields, columns, fontStep);

        private void Write(
            string outputPath, string sheetName, List<SalaryEntry> exportEntries, List<CustomSalaryField> fields,
            SalaryExportColumnSelection columns, int fontStep)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet(sheetName);
            int totalCols = columns.CountVisible(fields);
            var accentBlue = XLColor.FromHtml("#4472C4");
            var tableFont = SalaryExportFontScale.ExcelTable(fontStep);
            var firmFont = SalaryExportFontScale.ExcelFirm(fontStep);
            var smallFont = SalaryExportFontScale.ExcelSmall(fontStep);

            ws.Style.Font.FontSize = tableFont;

            int row = WriteTitle(ws, totalCols);
            int headerRow = row;
            row = WriteHeader(ws, row, fields, columns, totalCols, accentBlue, tableFont);
            row = WriteDataRows(ws, row, exportEntries, fields, columns, totalCols, accentBlue, firmFont, smallFont);
            row = WriteTotals(ws, row, exportEntries, fields, columns, totalCols, accentBlue);

            var dataRange = ws.Range(headerRow, 1, row - 1, totalCols);
            dataRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
            dataRange.Style.Border.OutsideBorderColor = accentBlue;
            dataRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
            dataRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#B0B0B0");

            int statsAnchorRow = row + 1;
            row = WriteExpenses(ws, row, accentBlue, out statsAnchorRow);
            row = WriteGrandTotal(ws, row, exportEntries);
            row = WriteFirmSummary(ws, row, exportEntries, accentBlue);
            WriteStats(ws, exportEntries, fields, statsAnchorRow);

            ws.Columns().AdjustToContents();
            if (ws.Column(1).Width < 6) ws.Column(1).Width = 6;
            var nameCol = columns.IsVisible(SalaryExportColumnKeys.Firm) ? 2 : 1;
            ws.Column(nameCol).Width = Math.Max(ws.Column(nameCol).Width, 28);
            for (int c = 1; c <= totalCols; c++)
                if (c != nameCol && ws.Column(c).Width < 14) ws.Column(c).Width = 14;

            ws.SheetView.FreezeRows(headerRow);
            wb.SaveAs(outputPath);
        }

        private int WriteTitle(IXLWorksheet ws, int totalCols)
        {
            var titleRange = ws.Range(1, 1, 2, totalCols);
            titleRange.Merge();
            ws.Cell(1, 1).Value = $"{_month}.{_year}";
            ws.Cell(1, 1).Style.Font.Bold = true;
            ws.Cell(1, 1).Style.Font.FontSize = 24;
            ws.Cell(1, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Cell(1, 1).Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            titleRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
            titleRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#2F5496");
            titleRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#D9E2F3");
            ws.Row(1).Height = 22;
            ws.Row(2).Height = 22;
            return 3;
        }

        private int WriteHeader(
            IXLWorksheet ws,
            int row,
            List<CustomSalaryField> fields,
            SalaryExportColumnSelection columns,
            int totalCols,
            XLColor accentBlue,
            double tableFont)
        {
            var headerCols = new List<string>();
            if (columns.IsVisible(SalaryExportColumnKeys.Firm))
                headerCols.Add(_labels.ColFirm);
            headerCols.Add(_labels.ColName);
            if (columns.IsVisible(SalaryExportColumnKeys.Hours))
                headerCols.Add(_labels.ColHours);
            if (columns.IsVisible(SalaryExportColumnKeys.Rate))
                headerCols.Add(_labels.ColRate);
            if (columns.IsVisible(SalaryExportColumnKeys.Gross))
                headerCols.Add(_labels.ColGross);
            if (columns.IsVisible(SalaryExportColumnKeys.Advance))
                headerCols.Add(_labels.ColAdvance);
            foreach (var f in fields)
            {
                string prefix = f.Operation switch
                {
                    FieldOperation.Add => "+", FieldOperation.Subtract => "−",
                    FieldOperation.Multiply => "×", FieldOperation.Divide => "÷", _ => ""
                };
                headerCols.Add($"{prefix}{f.Name}");
            }
            if (columns.IsVisible(SalaryExportColumnKeys.Net))
                headerCols.Add(_labels.ColNet);
            if (columns.IsVisible(SalaryExportColumnKeys.Note))
                headerCols.Add(_labels.ColNote);
            if (columns.IsVisible(SalaryExportColumnKeys.Paid))
                headerCols.Add(_labels.ColPaid);

            for (int c = 0; c < headerCols.Count; c++)
            {
                var cell = ws.Cell(row, c + 1);
                cell.Value = headerCols[c];
                cell.Style.Font.Bold = true;
                cell.Style.Font.FontSize = tableFont;
                cell.Style.Fill.BackgroundColor = accentBlue;
                cell.Style.Font.FontColor = XLColor.White;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                cell.Style.Border.BottomBorder = XLBorderStyleValues.Medium;
                cell.Style.Border.BottomBorderColor = XLColor.FromHtml("#2F5496");
            }
            ws.Row(row).Height = Math.Max(24, tableFont + 11);
            return row + 1;
        }

        private int WriteDataRows(IXLWorksheet ws, int row, List<SalaryEntry> exportEntries,
            List<CustomSalaryField> fields, SalaryExportColumnSelection columns, int totalCols, XLColor accentBlue,
            double firmFont, double smallFont)
        {
            var lightBlue = XLColor.FromHtml("#D9E2F3");
            var lightGreen = XLColor.FromHtml("#E2EFDA");
            var firmGroups = exportEntries.GroupBy(e => e.FirmName).OrderBy(g => g.Key, SalaryExportOrder.Plain);
            bool isAlternate = false;

            foreach (var group in firmGroups)
            {
                var firmHeaderRange = ws.Range(row, 1, row, totalCols);
                firmHeaderRange.Merge();
                ws.Cell(row, 1).Value = group.Key;
                ws.Cell(row, 1).Style.Font.Bold = true;
                ws.Cell(row, 1).Style.Font.FontSize = firmFont;
                ws.Cell(row, 1).Style.Fill.BackgroundColor = lightBlue;
                ws.Cell(row, 1).Style.Font.FontColor = XLColor.FromHtml("#2F5496");
                ws.Cell(row, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                ws.Cell(row, 1).Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                firmHeaderRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
                firmHeaderRange.Style.Border.OutsideBorderColor = accentBlue;
                ws.Row(row).Height = Math.Max(26, firmFont + 11);
                row++;
                isAlternate = false;

                foreach (var entry in group.OrderBy(e => e.FullName, SalaryExportOrder.Plain))
                {
                    int col = 1;
                    var altColor = isAlternate ? XLColor.FromHtml("#F7F9FC") : XLColor.White;

                    if (columns.IsVisible(SalaryExportColumnKeys.Firm))
                    {
                        ws.Cell(row, col).Value = entry.FirmName;
                        ws.Cell(row, col).Style.Font.FontColor = XLColor.FromHtml("#2F5496");
                        ws.Cell(row, col).Style.Font.FontSize = smallFont;
                        col++;
                    }

                    ws.Cell(row, col).Value = entry.DisplayName;
                    ws.Cell(row, col).Style.Font.Bold = true;
                    if (entry.GrossSalary > 0)
                        ws.Cell(row, col).Style.Fill.BackgroundColor = lightGreen;
                    col++;

                    if (columns.IsVisible(SalaryExportColumnKeys.Hours))
                    {
                        ws.Cell(row, col).Value = entry.HoursWorked;
                        ws.Cell(row, col).Style.NumberFormat.Format = "#,##0.0";
                        ws.Cell(row, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        ws.Cell(row, col).Style.Font.Bold = true;
                        col++;
                    }

                    if (columns.IsVisible(SalaryExportColumnKeys.Rate))
                    {
                        ws.Cell(row, col).Value = entry.HourlyRate;
                        ws.Cell(row, col).Style.NumberFormat.Format = "#,##0";
                        ws.Cell(row, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        ws.Cell(row, col).Style.Font.Bold = true;
                        col++;
                    }

                    if (columns.IsVisible(SalaryExportColumnKeys.Gross))
                    {
                        ws.Cell(row, col).Value = entry.GrossSalary;
                        ws.Cell(row, col).Style.NumberFormat.Format = "#,##0.00";
                        ws.Cell(row, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        ws.Cell(row, col).Style.Font.Bold = true;
                        col++;
                    }

                    if (columns.IsVisible(SalaryExportColumnKeys.Advance))
                    {
                        ws.Cell(row, col).Value = entry.Advance;
                        ws.Cell(row, col).Style.NumberFormat.Format = "#,##0.00";
                        ws.Cell(row, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        ws.Cell(row, col).Style.Font.Bold = true;
                        if (entry.Advance > 0)
                            ws.Cell(row, col).Style.Font.FontColor = XLColor.FromHtml("#C62828");
                        col++;
                    }

                    foreach (var f in fields)
                    {
                        var val = entry.CustomValues.TryGetValue(f.Id, out var v) ? v : 0;
                        ws.Cell(row, col).Value = val;
                        ws.Cell(row, col).Style.NumberFormat.Format = "#,##0.00";
                        ws.Cell(row, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        ws.Cell(row, col).Style.Font.Bold = true;
                        col++;
                    }

                    if (columns.IsVisible(SalaryExportColumnKeys.Net))
                    {
                        ws.Cell(row, col).Value = entry.NetSalary;
                        ws.Cell(row, col).Style.NumberFormat.Format = "#,##0.00";
                        ws.Cell(row, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        ws.Cell(row, col).Style.Font.Bold = true;
                        ws.Cell(row, col).Style.Font.FontColor = XLColor.FromHtml("#1565C0");
                        col++;
                    }

                    if (columns.IsVisible(SalaryExportColumnKeys.Note))
                    {
                        ws.Cell(row, col).Value = entry.Note;
                        ws.Cell(row, col).Style.Font.FontColor = XLColor.FromHtml("#888888");
                        ws.Cell(row, col).Style.Font.Bold = true;
                        ws.Cell(row, col).Style.Font.Italic = true;
                        col++;
                    }

                    if (columns.IsVisible(SalaryExportColumnKeys.Paid))
                    {
                        ws.Cell(row, col).Value = entry.IsPaid ? "✓" : "";
                        ws.Cell(row, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        if (entry.IsPaid)
                        {
                            ws.Cell(row, col).Style.Font.FontColor = XLColor.FromHtml("#2E7D32");
                            ws.Cell(row, col).Style.Font.Bold = true;
                        }
                    }

                    var rowBg = entry.IsPaid ? XLColor.FromHtml("#E8F5E9") : altColor;
                    for (int bc = 1; bc <= totalCols; bc++)
                    {
                        if (entry.IsPaid || ws.Cell(row, bc).Style.Fill.BackgroundColor == XLColor.NoColor)
                            ws.Cell(row, bc).Style.Fill.BackgroundColor = rowBg;
                    }

                    row++;
                    isAlternate = !isAlternate;
                }
            }
            return row;
        }

        private int WriteTotals(
            IXLWorksheet ws,
            int row,
            List<SalaryEntry> exportEntries,
            List<CustomSalaryField> fields,
            SalaryExportColumnSelection columns,
            int totalCols,
            XLColor accentBlue)
        {
            var expTotalHours = exportEntries.Sum(e => e.HoursWorked);
            var expTotalGross = exportEntries.Sum(e => e.GrossSalary);
            var expTotalNet = exportEntries.SumPayable();
            int totalsRow = row;

            var totalsYellow = XLColor.FromHtml("#FFF9C4");
            for (int bc = 1; bc <= totalCols; bc++)
                ws.Cell(totalsRow, bc).Style.Fill.BackgroundColor = totalsYellow;
            var totalsRange = ws.Range(totalsRow, 1, totalsRow, totalCols);
            totalsRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
            totalsRange.Style.Border.OutsideBorderColor = accentBlue;
            ws.Row(totalsRow).Style.Font.Bold = true;
            ws.Row(totalsRow).Height = 24;

            int col = 1;
            if (columns.IsVisible(SalaryExportColumnKeys.Firm))
                col++;
            col++; // name

            if (columns.IsVisible(SalaryExportColumnKeys.Hours))
            {
                ws.Cell(totalsRow, col).Value = expTotalHours;
                ws.Cell(totalsRow, col).Style.NumberFormat.Format = "#,##0.0";
                ws.Cell(totalsRow, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                col++;
            }

            if (columns.IsVisible(SalaryExportColumnKeys.Rate))
                col++;

            if (columns.IsVisible(SalaryExportColumnKeys.Gross))
            {
                ws.Cell(totalsRow, col).Value = expTotalGross;
                ws.Cell(totalsRow, col).Style.NumberFormat.Format = _money;
                ws.Cell(totalsRow, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                col++;
            }

            if (columns.IsVisible(SalaryExportColumnKeys.Advance))
            {
                var expTotalAdvance = exportEntries.Sum(e => e.Advance);
                ws.Cell(totalsRow, col).Value = expTotalAdvance;
                ws.Cell(totalsRow, col).Style.NumberFormat.Format = "#,##0.00";
                ws.Cell(totalsRow, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                if (expTotalAdvance > 0)
                    ws.Cell(totalsRow, col).Style.Font.FontColor = XLColor.FromHtml("#C62828");
                col++;
            }

            foreach (var field in fields)
            {
                var fieldTotal = exportEntries.Sum(e => e.CustomValues.TryGetValue(field.Id, out var v) ? v : 0);
                ws.Cell(totalsRow, col).Value = fieldTotal;
                ws.Cell(totalsRow, col).Style.NumberFormat.Format = "#,##0.00";
                ws.Cell(totalsRow, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                col++;
            }

            if (columns.IsVisible(SalaryExportColumnKeys.Net))
            {
                ws.Cell(totalsRow, col).Value = expTotalNet;
                ws.Cell(totalsRow, col).Style.NumberFormat.Format = _money;
                ws.Cell(totalsRow, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                ws.Cell(totalsRow, col).Style.Font.FontColor = XLColor.FromHtml("#1565C0");
            }

            return totalsRow + 1;
        }

        private int WriteExpenses(IXLWorksheet ws, int row, XLColor accentBlue, out int statsAnchorRow)
        {
            var lightOrange = XLColor.FromHtml("#FFF2CC");
            var warmOrange = XLColor.FromHtml("#F4B183");
            var thinBorder = XLBorderStyleValues.Thin;
            statsAnchorRow = row + 1;

            if (_expenses.Count == 0) return row;

            row += 1;
            statsAnchorRow = row;
            int expHeaderRow = row;

            var lExpenses = _labels.FirmExpenses;
            var expTitleRange = ws.Range(row, 1, row, 4);
            expTitleRange.Merge();
            ws.Cell(row, 1).Value = lExpenses;
            ws.Cell(row, 1).Style.Font.Bold = true;
            ws.Cell(row, 1).Style.Font.FontSize = 14;
            ws.Cell(row, 1).Style.Font.FontColor = XLColor.FromHtml("#E65100");
            expTitleRange.Style.Fill.BackgroundColor = lightOrange;
            expTitleRange.Style.Border.BottomBorder = thinBorder;
            expTitleRange.Style.Border.BottomBorderColor = warmOrange;
            ws.Row(row).Height = 24;
            row++;

            foreach (var expense in _expenses)
            {
                ws.Cell(row, 1).Value = expense.FirmName;
                ws.Cell(row, 1).Style.Font.FontColor = XLColor.FromHtml("#2F5496");
                ws.Cell(row, 1).Style.Font.FontSize = 12;
                ws.Cell(row, 2).Value = expense.Name;
                ws.Cell(row, 2).Style.Font.FontColor = XLColor.FromHtml("#4E342E");
                ws.Cell(row, 3).Value = expense.Amount;
                ws.Cell(row, 3).Style.NumberFormat.Format = _wholeMoney;
                ws.Cell(row, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                ws.Cell(row, 3).Style.Font.FontColor = XLColor.FromHtml("#E65100");
                for (int bc = 1; bc <= 4; bc++)
                {
                    ws.Cell(row, bc).Style.Border.BottomBorder = XLBorderStyleValues.Hair;
                    ws.Cell(row, bc).Style.Border.BottomBorderColor = XLColor.FromHtml("#E0D0C0");
                }
                row++;
            }

            var lExpTotal = _labels.ExpenseTotal;
            ws.Cell(row, 2).Value = lExpTotal;
            ws.Cell(row, 2).Style.Font.Bold = true;
            ws.Cell(row, 2).Style.Font.FontColor = XLColor.FromHtml("#BF360C");
            ws.Cell(row, 3).Value = _expenses.Sum(e => e.Amount);
            ws.Cell(row, 3).Style.NumberFormat.Format = _wholeMoney;
            ws.Cell(row, 3).Style.Font.Bold = true;
            ws.Cell(row, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Cell(row, 3).Style.Font.FontColor = XLColor.FromHtml("#BF360C");
            var expTotalRange = ws.Range(row, 1, row, 4);
            expTotalRange.Style.Fill.BackgroundColor = lightOrange;
            expTotalRange.Style.Border.TopBorder = thinBorder;
            expTotalRange.Style.Border.TopBorderColor = warmOrange;
            expTotalRange.Style.Border.BottomBorder = thinBorder;
            expTotalRange.Style.Border.BottomBorderColor = warmOrange;
            row++;

            var expFullRange = ws.Range(expHeaderRow, 1, row - 1, 4);
            expFullRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
            expFullRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#E65100");

            return row;
        }

        private int WriteGrandTotal(IXLWorksheet ws, int row, List<SalaryEntry> exportEntries)
        {
            row += 1;
            var gold = XLColor.FromHtml("#FFD966");
            var lGrandTotal = _labels.GrandTotal;
            var expensesTotal = _expenses.Sum(e => e.Amount);
            var expTotalNet = exportEntries.SumPayable();
            var grandTotalValue = expTotalNet + expensesTotal;

            var gtRange = ws.Range(row, 1, row, 4);
            ws.Cell(row, 1).Value = lGrandTotal;
            ws.Cell(row, 1).Style.Font.Bold = true;
            ws.Cell(row, 1).Style.Font.FontSize = 15;
            ws.Cell(row, 1).Style.Font.FontColor = XLColor.FromHtml("#3E2723");
            ws.Cell(row, 2).Value = grandTotalValue;
            ws.Cell(row, 2).Style.NumberFormat.Format = _money;
            ws.Cell(row, 2).Style.Font.Bold = true;
            ws.Cell(row, 2).Style.Font.FontSize = 15;
            ws.Cell(row, 2).Style.Font.FontColor = XLColor.FromHtml("#3E2723");
            ws.Cell(row, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            gtRange.Style.Fill.BackgroundColor = gold;
            gtRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
            gtRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#F9A825");
            ws.Row(row).Height = 28;
            return row + 1;
        }

        private int WriteFirmSummary(IXLWorksheet ws, int row, List<SalaryEntry> exportEntries, XLColor accentBlue)
        {
            row += 1;
            var colHours = _labels.ColHours;
            int firmTableHeaderRow = row;

            var firmHeaderCell = ws.Range(row, 2, row, 3);
            firmHeaderCell.Merge();
            firmHeaderCell.Value = _labels.ColFirm;
            ws.Cell(row, 4).Value = _labels.ColAmount;
            ws.Cell(row, 5).Value = colHours;
            var firmHeaderRange2 = ws.Range(row, 2, row, 5);
            firmHeaderRange2.Style.Font.Bold = true;
            firmHeaderRange2.Style.Font.FontSize = 13;
            firmHeaderRange2.Style.Fill.BackgroundColor = accentBlue;
            firmHeaderRange2.Style.Font.FontColor = XLColor.White;
            firmHeaderRange2.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            firmHeaderRange2.Style.Border.BottomBorder = XLBorderStyleValues.Medium;
            firmHeaderRange2.Style.Border.BottomBorderColor = XLColor.FromHtml("#2F5496");
            row++;

            var expFirmSummaries = exportEntries
                .GroupBy(e => e.FirmName)
                .OrderByDescending(g => g.Sum(e => e.GrossSalary));
            bool firmAlt = false;

            foreach (var g in expFirmSummaries)
            {
                var firmAltColor = firmAlt ? XLColor.FromHtml("#F7F9FC") : XLColor.White;
                var firmNameCell = ws.Range(row, 2, row, 3);
                firmNameCell.Merge();
                firmNameCell.Value = g.Key;
                firmNameCell.Style.Font.FontColor = XLColor.FromHtml("#2F5496");
                firmNameCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                firmNameCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

                ws.Cell(row, 4).Value = g.SumPayable();
                ws.Cell(row, 4).Style.NumberFormat.Format = _wholeMoney;
                ws.Cell(row, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                ws.Cell(row, 5).Value = g.Sum(e => e.HoursWorked);
                ws.Cell(row, 5).Style.NumberFormat.Format = "#,##0.0";
                ws.Cell(row, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                for (int bc = 2; bc <= 5; bc++)
                {
                    ws.Cell(row, bc).Style.Fill.BackgroundColor = firmAltColor;
                    ws.Cell(row, bc).Style.Border.BottomBorder = XLBorderStyleValues.Hair;
                    ws.Cell(row, bc).Style.Border.BottomBorderColor = XLColor.FromHtml("#D0D0D0");
                }
                row++;
                firmAlt = !firmAlt;
            }

            var firmTableRange = ws.Range(firmTableHeaderRow, 2, row - 1, 5);
            firmTableRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
            firmTableRange.Style.Border.OutsideBorderColor = accentBlue;

            var firmNameBlock = ws.Range(firmTableHeaderRow, 2, row - 1, 3);
            firmNameBlock.Style.Border.RightBorder = XLBorderStyleValues.Medium;
            firmNameBlock.Style.Border.RightBorderColor = accentBlue;

            var amountBlock = ws.Range(firmTableHeaderRow, 4, row - 1, 4);
            amountBlock.Style.Border.RightBorder = XLBorderStyleValues.Medium;
            amountBlock.Style.Border.RightBorderColor = accentBlue;
            return row;
        }

        private void WriteStats(IXLWorksheet ws, List<SalaryEntry> exportEntries,
            List<CustomSalaryField> fields, int statsAnchorRow)
        {
            var anyStats = _stats.Paid || _stats.Remaining || _stats.Advances || _stats.CustomAdd || _stats.CustomSub;
            if (!anyStats) return;

            var sPaid = exportEntries.Where(e => e.IsPaid).SumPayable();
            var sRemaining = exportEntries.Where(e => !e.IsPaid).SumPayable();
            var sAdvances = exportEntries.Sum(e => e.Advance);
            decimal sAdd = 0, sSub = 0;
            foreach (var entry in exportEntries)
            {
                if (entry.FieldDefinitions == null) continue;
                foreach (var f in entry.FieldDefinitions)
                {
                    if (!entry.CustomValues.TryGetValue(f.Id, out var val) || val == 0) continue;
                    if (f.Operation == FieldOperation.Add) sAdd += val;
                    else if (f.Operation == FieldOperation.Subtract) sSub += val;
                }
            }

            int sCol1 = 6, sCol2 = 7;
            int sRow = statsAnchorRow;

            var statItems = new List<(string label, decimal value, string bgColor, string borderColor)>();
            if (_stats.Paid) statItems.Add((_labels.StatPaid, sPaid, "#E8F5E9", "#4CAF50"));
            if (_stats.Remaining) statItems.Add((_labels.StatRemaining, sRemaining, "#FBE9E7", "#E53935"));
            if (_stats.Advances) statItems.Add((_labels.StatAdvances, sAdvances, "#FFF3E0", "#FB8C00"));
            if (_stats.CustomAdd) statItems.Add((_labels.StatCustomAdd, sAdd, "#E3F2FD", "#42A5F5"));
            if (_stats.CustomSub) statItems.Add((_labels.StatCustomSub, sSub, "#F3E5F5", "#AB47BC"));

            foreach (var (label, value, bgColor, borderColor) in statItems)
            {
                var labelCell = ws.Cell(sRow, sCol1);
                labelCell.Value = label;
                labelCell.Style.Font.Bold = true;
                labelCell.Style.Font.FontSize = 12;
                labelCell.Style.Font.FontColor = XLColor.FromHtml(borderColor);
                labelCell.Style.Fill.BackgroundColor = XLColor.FromHtml(bgColor);
                labelCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

                var valCell = ws.Cell(sRow, sCol2);
                valCell.Value = value;
                valCell.Style.NumberFormat.Format = _wholeMoney;
                valCell.Style.Font.Bold = true;
                valCell.Style.Font.FontSize = 13;
                valCell.Style.Font.FontColor = XLColor.FromHtml(borderColor);
                valCell.Style.Fill.BackgroundColor = XLColor.FromHtml(bgColor);
                valCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                valCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

                var statRowRange = ws.Range(sRow, sCol1, sRow, sCol2);
                statRowRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
                statRowRange.Style.Border.OutsideBorderColor = XLColor.FromHtml(borderColor);
                sRow++;
            }

            ws.Column(sCol1).Width = 24;
            ws.Column(sCol2).Width = 18;
        }
    }
}
