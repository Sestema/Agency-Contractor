using System;
using System.Collections.Generic;
using System.Linq;
using Win11DesktopApp.Models;

namespace Win11DesktopApp.Services
{
    public enum SalaryReportColumnKind { Number, Name, Hours, Rate, Money, Advance, Net, Note, Paid }

    public sealed record SalaryReportColumn(
        SalaryReportColumnKind Kind, string Title, float Weight, Func<SalaryEntry, decimal>? Value = null)
    {
        /// <summary>The sum for the totals row; null when the column has no total (name, rate, note…).</summary>
        public decimal? Total(IEnumerable<SalaryEntry> entries) => Kind switch
        {
            SalaryReportColumnKind.Rate => null,
            SalaryReportColumnKind.Net => entries.SumPayable(),
            _ => Value == null ? null : entries.Sum(Value)
        };
    }

    public sealed record SalaryReportFirm(string Name, IReadOnlyList<SalaryEntry> Entries)
    {
        public decimal Payable => Entries.SumPayable();
        public decimal Hours => Entries.Sum(e => e.HoursWorked);
        public int PaidCount => Entries.Count(e => e.IsPaid);
    }

    public sealed record SalaryReportStat(string Label, decimal Value);

    /// <summary>Which optional figures the user switched on in Finance.</summary>
    public sealed record SalaryReportStatOptions(bool Paid, bool Remaining, bool Advances, bool CustomAdd, bool CustomSub);

    /// <summary>
    /// Everything the styled salary report shows. Excel and PDF both draw this object, so the numbers cannot differ.
    /// </summary>
    public sealed class SalaryStyledReport
    {
        public string Title { get; private init; } = string.Empty;
        public string Symbol { get; private init; } = "Kč";
        public SalaryPdfExportLabels Labels { get; private init; } = new();
        public IReadOnlyList<SalaryReportColumn> Columns { get; private init; } = Array.Empty<SalaryReportColumn>();
        public IReadOnlyList<SalaryEntry> Entries { get; private init; } = Array.Empty<SalaryEntry>();
        public IReadOnlyList<SalaryReportFirm> Firms { get; private init; } = Array.Empty<SalaryReportFirm>();
        /// <summary>The same firms, the largest gross first, for the table at the end.</summary>
        public IReadOnlyList<SalaryReportFirm> FirmsByGross { get; private init; } = Array.Empty<SalaryReportFirm>();
        public IReadOnlyList<FirmExpense> Expenses { get; private init; } = Array.Empty<FirmExpense>();
        public IReadOnlyList<SalaryReportStat> Stats { get; private init; } = Array.Empty<SalaryReportStat>();

        public decimal ExpensesTotal => Expenses.Sum(e => e.Amount);
        public decimal GrandTotal => Entries.SumPayable() + ExpensesTotal;
        public string Subtitle => $"{Labels.ColFirm}: {Firms.Count}   ·   {Entries.Count} {Labels.People}";

        public string FirmCaption(SalaryReportFirm firm, SalaryExportStyle style)
            => style.ShowFirmDetails
                ? $"{firm.Name} · {firm.Entries.Count} {Labels.People} · {string.Format(Labels.PaidOf, firm.PaidCount, firm.Entries.Count)}"
                : $"{firm.Name} · {firm.Entries.Count} {Labels.People}";

        public string PaidMark(SalaryEntry entry, SalaryExportStyle style)
        {
            if (style.StatusAsText) return entry.IsPaid ? Labels.StatusPaid : Labels.StatusWaiting;
            if (entry.IsPaid) return Labels.PaidYes;
            return style.UnpaidBox ? "☐" : string.Empty;
        }

        public static SalaryStyledReport Build(
            int year,
            int month,
            IEnumerable<SalaryEntry>? entries,
            IEnumerable<CustomSalaryField>? fields,
            IEnumerable<FirmExpense>? expenses,
            SalaryExportColumnSelection? columnSelection,
            SalaryPdfExportLabels labels,
            string? currencySymbol,
            SalaryReportStatOptions statOptions)
        {
            var firms = (entries ?? Enumerable.Empty<SalaryEntry>())
                .GroupBy(e => e.FirmName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase)
                .Select(g => new SalaryReportFirm(
                    g.Key, g.OrderBy(e => e.FullName, StringComparer.CurrentCultureIgnoreCase).ToList()))
                .ToList();
            var all = firms.SelectMany(f => f.Entries).ToList();

            return new SalaryStyledReport
            {
                Title = $"{labels.ReportTitle} {month}.{year}".Trim(),
                Symbol = string.IsNullOrWhiteSpace(currencySymbol) ? "Kč" : currencySymbol.Trim(),
                Labels = labels,
                Columns = BuildColumns(columnSelection ?? SalaryExportColumnSelection.All, fields, labels),
                Entries = all,
                Firms = firms,
                FirmsByGross = firms.OrderByDescending(f => f.Entries.Sum(e => e.GrossSalary)).ToList(),
                Expenses = (expenses ?? Enumerable.Empty<FirmExpense>())
                    .OrderBy(e => e.FirmName, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList(),
                Stats = BuildStats(all, statOptions, labels)
            };
        }

        private static List<SalaryReportColumn> BuildColumns(
            SalaryExportColumnSelection visible, IEnumerable<CustomSalaryField>? fields, SalaryPdfExportLabels labels)
        {
            var result = new List<SalaryReportColumn>
            {
                new(SalaryReportColumnKind.Number, labels.ColNumber, 0.45f),
                new(SalaryReportColumnKind.Name, labels.ColName, 2.6f)
            };
            if (visible.IsVisible(SalaryExportColumnKeys.Hours))
                result.Add(new(SalaryReportColumnKind.Hours, labels.ColHours, 1f, e => e.HoursWorked));
            if (visible.IsVisible(SalaryExportColumnKeys.Rate))
                result.Add(new(SalaryReportColumnKind.Rate, labels.ColRate, 0.9f, e => e.HourlyRate));
            if (visible.IsVisible(SalaryExportColumnKeys.Gross))
                result.Add(new(SalaryReportColumnKind.Money, labels.ColGross, 1.3f, e => e.GrossSalary));
            if (visible.IsVisible(SalaryExportColumnKeys.Advance))
                result.Add(new(SalaryReportColumnKind.Advance, labels.ColAdvance, 1.1f, e => e.Advance));

            foreach (var field in (fields ?? Enumerable.Empty<CustomSalaryField>())
                .Where(f => visible.IsVisible(SalaryExportColumnKeys.Custom(f.Id)))
                .OrderBy(f => f.Order)
                .ThenBy(f => f.Name))
            {
                var id = field.Id;
                var title = OperationSign(field.Operation) + field.Name;
                // Wide enough for the longest word, so that the PDF header does not break it.
                var weight = Math.Clamp(title.Split(' ').Max(word => word.Length) * 0.135f, 1f, 2f);
                result.Add(new(SalaryReportColumnKind.Money, title, weight,
                    e => e.CustomValues.TryGetValue(id, out var v) ? v : 0m));
            }

            if (visible.IsVisible(SalaryExportColumnKeys.Net))
                result.Add(new(SalaryReportColumnKind.Net, labels.ColNet, 1.5f, e => e.NetSalary));
            if (visible.IsVisible(SalaryExportColumnKeys.Note))
                result.Add(new(SalaryReportColumnKind.Note, labels.ColNote, 2f));
            if (visible.IsVisible(SalaryExportColumnKeys.Paid))
                result.Add(new(SalaryReportColumnKind.Paid, labels.ColPaid, 1.35f));
            return result;
        }

        private static List<SalaryReportStat> BuildStats(
            IReadOnlyList<SalaryEntry> entries, SalaryReportStatOptions options, SalaryPdfExportLabels labels)
        {
            decimal SumFields(FieldOperation operation) => entries.Sum(entry =>
                (entry.FieldDefinitions ?? Enumerable.Empty<CustomSalaryField>())
                    .Where(f => f.Operation == operation)
                    .Sum(f => entry.CustomValues.TryGetValue(f.Id, out var v) ? v : 0m));

            var stats = new List<SalaryReportStat>();
            if (options.Paid) stats.Add(new(labels.StatPaid, entries.Where(e => e.IsPaid).SumPayable()));
            if (options.Remaining) stats.Add(new(labels.StatRemaining, entries.Where(e => !e.IsPaid).SumPayable()));
            if (options.Advances) stats.Add(new(labels.StatAdvances, entries.Sum(e => e.Advance)));
            if (options.CustomAdd) stats.Add(new(labels.StatCustomAdd, SumFields(FieldOperation.Add)));
            if (options.CustomSub) stats.Add(new(labels.StatCustomSub, SumFields(FieldOperation.Subtract)));
            return stats;
        }

        private static string OperationSign(FieldOperation operation) => operation switch
        {
            FieldOperation.Add => "+",
            FieldOperation.Subtract => "−",
            FieldOperation.Multiply => "×",
            FieldOperation.Divide => "÷",
            _ => string.Empty
        };
    }
}
