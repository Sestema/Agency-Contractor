using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using Win11DesktopApp.Models;
using Kind = Win11DesktopApp.Services.SalaryReportColumnKind;

namespace Win11DesktopApp.Services
{
    /// <summary>Salary report in PDF in one of the new styles. «Classic» stays in SalaryPdfExportService.</summary>
    public static class SalaryStyledPdfExportService
    {
        private const string Text = "#1F2933";
        private const string ZeroText = "#A9B0B8";
        private const float SideMargin = 16f;
        private const float Thin = 0.75f;
        private const float Strong = 1.2f;

        /// <summary>A firm with at most this many people is moved to the next page whole instead of being split.</summary>
        private const int SmallFirm = 15;

        private enum Side { Left, Center, Right }

        public static void GenerateToFile(
            string outputPath, SalaryStyledReport report, SalaryExportStyle style, int fontStep = SalaryExportFontScale.DefaultStep)
        {
            var font = SalaryExportFontScale.PdfTable(fontStep);
            var firmFont = SalaryExportFontScale.PdfFirm(fontStep) + 1;

            Document.Create(container => container.Page(page =>
            {
                page.Size(PageSizes.A4.Landscape());
                page.MarginHorizontal(SideMargin);
                page.MarginVertical(16);
                page.DefaultTextStyle(s => s.FontFamily("Segoe UI").FontSize(font).FontColor(Text));

                page.Content().Column(content =>
                {
                    Framed(content.Item().PaddingBottom(6), style).Background(style.BandBack).PaddingVertical(6).Column(title =>
                    {
                        title.Item().AlignCenter().Text(report.Title).FontSize(18).Bold().FontColor(style.TitleText);
                        title.Item().AlignCenter().Text(report.Subtitle).FontSize(font + 1).FontColor(style.BandText);
                    });
                    Framed(content.Item(), style).Decoration(main => DrawMain(main, report, style, font, firmFont));
                    DrawEnding(content, report, style, font);
                });

                page.Footer().AlignCenter().Text(text =>
                {
                    text.DefaultTextStyle(s => s.FontSize(7).FontColor(style.MutedText));
                    text.CurrentPageNumber();
                    text.Span(" / ");
                    text.TotalPages();
                });
            })).GeneratePdf(outputPath);
        }

        private static void DrawMain(DecorationDescriptor main, SalaryStyledReport report, SalaryExportStyle style, float font, float firmFont)
        {
            var columns = report.Columns;
            var weights = columns.Select(c => c.Weight).ToArray();

            main.Before().Table(table =>
            {
                Widths(table, weights);
                foreach (var column in columns)
                    Write(StrongBox(ColumnLine(table.Cell(), style), style.HeaderBack, style.HeaderText, style), column.Title, style.HeaderText, font,
                        SideOf(column.Kind), bold: true, vertical: 4);
            });

            main.Content().Column(content =>
            {
                foreach (var firm in report.Firms)
                {
                    var count = firm.Entries.Count;

                    void Rows(TableDescriptor table, int from, int to)
                    {
                        for (var i = from; i < to; i++)
                        {
                            foreach (var column in columns)
                                WriteCell(table, column, firm.Entries[i], i + 1, report, style, firm.Entries[i].IsPaid ? style.PaidRowBack : "#FFFFFF", font);
                        }
                    }

                    // One block is not split between pages. If it is taller than a whole page (very long notes), it is split as usual.
                    void Block(int from, int to) => content.Item().PreventPageBreak().Table(table => Part(table, from, to));

                    void Part(TableDescriptor table, int from, int to)
                    {
                        Widths(table, weights);
                        if (from == 0) DrawBand(table, firm, report, style, firmFont);
                        Rows(table, from, to);
                    }

                    if (count <= SmallFirm)
                    {
                        Block(0, count);
                        continue;
                    }

                    // A large firm may be split, but its name is never alone at the bottom of a page.
                    Block(0, 2);
                    content.Item().Table(table => Part(table, 2, count));
                }

                content.Item().Table(table =>
                {
                    Widths(table, weights);
                    DrawTotals(span => StrongBox(ColumnLine(table.Cell().ColumnSpan(span), style), style.TotalBack, style.TotalText, style),
                        report, report.Entries, report.Labels.Total, style.TotalText, font, withSymbol: true);
                });
            });
        }

        private static void DrawBand(TableDescriptor table, SalaryReportFirm firm, SalaryStyledReport report, SalaryExportStyle style, float firmFont)
        {
            var cell = table.Cell().ColumnSpan((uint)report.Columns.Count);
            var band = style.Framed
                ? cell.Background(style.BandBack).BorderHorizontal(Thin).BorderColor(style.BandText)
                : Lined(cell, style.BandBack, style.StrongLines ? style.BandText : style.Line).PaddingTop(style.StrongLines ? 5 : 0);
            Write(band, firm.Name, style.BandText, firmFont, Side.Center, bold: true, vertical: 3);
        }

        private static void WriteCell(
            TableDescriptor table, SalaryReportColumn column, SalaryEntry entry, int number, SalaryStyledReport report,
            SalaryExportStyle style, string back, float font)
        {
            var side = SideOf(column.Kind);
            IContainer Cell(string color) => Row(table.Cell(), color, style, number == 1 ? style.BandText : style.Line);

            switch (column.Kind)
            {
                case Kind.Number:
                    Write(Cell(back), number.ToString(CultureInfo.CurrentCulture), style.MutedText, font, side);
                    break;
                case Kind.Name:
                    Write(Cell(back), entry.DisplayName, Text, font, side, bold: true);
                    break;
                case Kind.Note:
                    Write(Cell(back), entry.Note ?? string.Empty, style.MutedText, font, side);
                    break;
                case Kind.Paid when style.StatusAsText:
                    Write(Cell(entry.IsPaid ? SalaryExportStyles.StatusPaidBack : SalaryExportStyles.StatusWaitingBack),
                        report.PaidMark(entry, style),
                        entry.IsPaid ? SalaryExportStyles.StatusPaidText : SalaryExportStyles.StatusWaitingText, font, side);
                    break;
                case Kind.Paid:
                    Write(Cell(back), report.PaidMark(entry, style), style.PaidText, font, side, bold: entry.IsPaid);
                    break;
                default:
                    var value = column.Value!(entry);
                    var isNet = column.Kind == Kind.Net;
                    var color = value == 0m ? ZeroText
                        : isNet ? style.NetText
                        : column.Kind == Kind.Advance ? style.AdvanceText : Text;
                    Write(Cell(isNet && style.NetBack.Length > 0 && !entry.IsPaid ? style.NetBack : back), Format(column.Kind, value), color, font, side, bold: isNet);
                    break;
            }
        }

        private static void DrawTotals(
            Func<uint, IContainer> cell, SalaryStyledReport report, IReadOnlyList<SalaryEntry> entries,
            string caption, string color, float font, bool withSymbol)
        {
            // The caption takes the number and the name columns.
            Write(cell(2), caption, color, font, Side.Left, bold: true, vertical: 4);
            foreach (var column in report.Columns.Skip(2))
            {
                var text = string.Empty;
                if (column.Total(entries) is { } total)
                    text = withSymbol && column.Kind == Kind.Net ? Currency(total, report.Symbol) : Format(column.Kind, total);
                Write(cell(1), text, color, font, SideOf(column.Kind), bold: true, vertical: 4);
            }
        }

        /// <summary>
        /// The summary at the end: the firms on the left, the totals beside them on the right,
        /// so each sum stands close to its name and the whole summary is often one page.
        /// </summary>
        private static void DrawEnding(ColumnDescriptor content, SalaryStyledReport report, SalaryExportStyle style, float font)
        {
            var labels = report.Labels;
            content.Item().PaddingTop(12).Row(row =>
            {
                row.RelativeItem(1.15f).Column(left => Framed(left.Item(), style).Table(table =>
                {
                    Widths(table, 3f, 1.6f, 1f);
                    table.Header(header =>
                    {
                        void Head(string text, Side side) =>
                            Write(StrongBox(ColumnLine(header.Cell(), style), style.HeaderBack, style.HeaderText, style), text, style.HeaderText, font, side, bold: true, vertical: 3);
                        Head(labels.ColFirm, Side.Left);
                        Head(labels.ColAmount, Side.Right);
                        Head(labels.ColHours, Side.Right);
                    });
                    IContainer Cell() => Row(table.Cell(), "#FFFFFF", style);
                    foreach (var firm in report.FirmsByGross)
                    {
                        Write(Cell(), firm.Name, Text, font, Side.Left);
                        Write(Cell(), Currency(firm.Payable, report.Symbol), Text, font, Side.Right, bold: true);
                        Write(Cell(), Format(Kind.Hours, firm.Hours), Text, font, Side.Right);
                    }
                }));

                row.ConstantItem(16);

                row.RelativeItem(1f).Column(right =>
                {
                    right.Spacing(10);
                    if (report.Stats.Count > 0)
                    {
                        Framed(right.Item(), style).Table(table =>
                        {
                            Widths(table, 2f, 1.2f);
                            IContainer Cell() => Lined(table.Cell(), style.BlockBack, style.Line);
                            foreach (var stat in report.Stats)
                            {
                                Write(Cell(), stat.Label, style.BlockText, font, Side.Left, vertical: 3);
                                Write(Cell(), Currency(stat.Value, report.Symbol), style.BlockText, font, Side.Right, bold: true, vertical: 3);
                            }
                        });
                    }

                    if (report.Expenses.Count > 0)
                    {
                        Framed(right.Item(), style).Table(table =>
                        {
                            Widths(table, 1.6f, 1.6f, 1.2f);
                            IContainer Head(uint span) => Lined(table.Cell().ColumnSpan(span), style.BlockBack, style.Line);
                            IContainer Cell() => Row(table.Cell(), "#FFFFFF", style);
                            Write(Head(3), labels.FirmExpenses, style.BlockText, font, Side.Left, bold: true, vertical: 3);
                            foreach (var expense in report.Expenses)
                            {
                                Write(Cell(), expense.FirmName, Text, font, Side.Left);
                                Write(Cell(), expense.Name, style.MutedText, font, Side.Left);
                                Write(Cell(), Currency(expense.Amount, report.Symbol), Text, font, Side.Right);
                            }
                            Write(Head(2), labels.ExpenseTotal, style.BlockText, font, Side.Left, bold: true, vertical: 3);
                            Write(Head(1), Currency(report.ExpensesTotal, report.Symbol), style.BlockText, font, Side.Right, bold: true, vertical: 3);
                        });
                    }

                    var total = Framed(right.Item(), style);
                    (style.StrongLines ? StrongBox(total, style.TotalBack, style.TotalText, style) : total.Background(style.TotalBack))
                        .PaddingVertical(5).PaddingHorizontal(4).Row(line =>
                        {
                            line.RelativeItem().Text(labels.GrandTotal).Bold().FontSize(font + 2).FontColor(style.TotalText);
                            line.AutoItem().Text(Currency(report.GrandTotal, report.Symbol)).Bold().FontSize(font + 2).FontColor(style.TotalText);
                        });
                });
            });
        }

        private static void Widths(TableDescriptor table, params float[] weights)
            => table.ColumnsDefinition(defs =>
            {
                foreach (var weight in weights) defs.RelativeColumn(weight);
            });

        /// <summary>
        /// A cell with a line at the bottom. The line stands a little above the edge: on the edge itself
        /// the background of the next row hides a part of it, and some lines look broken or disappear.
        /// </summary>
        private static IContainer Lined(IContainer cell, string back, string line)
            => cell.Background(back).PaddingBottom(Thin).BorderBottom(Thin).BorderColor(line);

        /// <summary>
        /// A cell of a plain row. In a framed style a white cell has no background, so it never hides the thin lines
        /// of its neighbours; a coloured one does hide them, and draws the lines above and on the left again.
        /// Padding(0) keeps two borders apart: borders that follow each other directly share one colour.
        /// </summary>
        private static IContainer Row(IContainer cell, string back, SalaryExportStyle style, string? lineAbove = null)
        {
            if (!style.Framed)
                return Lined(cell, back, style.Line);
            if (back == "#FFFFFF")
                return cell.BorderRight(Thin).BorderBottom(Thin).BorderColor(style.Line);
            return cell.Background(back).BorderVertical(Thin).BorderBottom(Thin).BorderColor(style.Line)
                .Padding(0).BorderTop(Thin).BorderColor(lineAbove ?? style.Line);
        }

        private static IContainer ColumnLine(IContainer cell, SalaryExportStyle style)
            => style.Framed ? cell.BorderRight(Thin).BorderColor(style.Line) : cell;

        /// <summary>A frame around the whole block. On a page break the frame closes on every page.</summary>
        private static IContainer Framed(IContainer box, SalaryExportStyle style)
            => style.Framed ? box.Border(Strong).BorderColor(style.BandText) : box;

        private static IContainer StrongBox(IContainer cell, string back, string line, SalaryExportStyle style)
            => style.StrongLines
                ? cell.Background(back).BorderTop(Strong).BorderBottom(Strong).BorderColor(line)
                : style.Framed
                    ? cell.Background(back).BorderVertical(Thin).BorderColor(style.Line)
                    : cell.Background(back);

        private static void Write(
            IContainer cell, string text, string color, float font, Side side, bool bold = false, float vertical = 2)
        {
            cell = cell.PaddingVertical(vertical).PaddingHorizontal(4).AlignMiddle();
            cell = side switch
            {
                Side.Right => cell.AlignRight(),
                Side.Center => cell.AlignCenter(),
                _ => cell.AlignLeft()
            };
            var span = cell.Text(text).FontSize(font).FontColor(color);
            if (bold) span.Bold();
        }

        private static Side SideOf(Kind kind) => kind switch
        {
            Kind.Name or Kind.Note => Side.Left,
            Kind.Number or Kind.Paid => Side.Center,
            _ => Side.Right
        };

        private static string Format(Kind kind, decimal value)
        {
            if (value == 0m) return "–";
            return kind switch
            {
                // 336 rather than 336,0; 119,5 stays as it is.
                Kind.Hours when value == decimal.Truncate(value) => value.ToString("N0", CultureInfo.CurrentCulture),
                Kind.Hours => value.ToString(
                    SalaryEntry.UseCustomHoursFormat ? "0.####################" : "N1", CultureInfo.CurrentCulture),
                _ => Amount(value)
            };
        }

        private static string Currency(decimal value, string symbol) => Amount(value) + " " + symbol;

        /// <summary>Haléře only when there are some: 50 400 rather than 50 400,00.</summary>
        private static string Amount(decimal value)
            => value.ToString(value == decimal.Truncate(value) ? "N0" : "N2", CultureInfo.CurrentCulture);
    }
}
