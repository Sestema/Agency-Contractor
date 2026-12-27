using System;
using System.Collections.Generic;
using System.Linq;
using Win11DesktopApp.Models;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>What differs between the finance rows on the screen and the ones just read from the server.</summary>
    internal sealed class SalaryRowChanges
    {
        public List<(SalaryEntry Shown, SalaryEntry Fresh)> Changed { get; } = new();
        /// <summary>New rows, each with the fresh row that stands right before it (null for the first).</summary>
        public List<(SalaryEntry Fresh, string? AfterKey)> Added { get; } = new();
        public List<SalaryEntry> Removed { get; } = new();

        public bool IsEmpty => Changed.Count == 0 && Added.Count == 0 && Removed.Count == 0;

        /// <summary>Null when one key stands for two rows: then it is not clear which one to change.</summary>
        public static SalaryRowChanges? Compare(IReadOnlyList<SalaryEntry> shown, IReadOnlyList<SalaryEntry> fresh, Func<SalaryEntry, string> keyOf)
        {
            var shownByKey = new Dictionary<string, SalaryEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in shown)
            {
                if (!shownByKey.TryAdd(keyOf(entry), entry))
                    return null;
            }

            var result = new SalaryRowChanges();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? before = null;
            foreach (var entry in fresh)
            {
                var key = keyOf(entry);
                if (!seen.Add(key))
                    return null;

                if (!shownByKey.TryGetValue(key, out var current))
                    result.Added.Add((entry, before));
                else if (!IsSame(current, entry))
                    result.Changed.Add((current, entry));
                before = key;
            }

            result.Removed.AddRange(shown.Where(entry => !seen.Contains(keyOf(entry))));
            return result;
        }

        public static bool IsSame(SalaryEntry a, SalaryEntry b)
            => LooksSame(a, b)
               && a.SavedNetSalary == b.SavedNetSalary
               && Text(a.UpdatedAt, b.UpdatedAt)
               && Text(a.EmployeeId, b.EmployeeId)
               && Text(a.EmployeeFolder, b.EmployeeFolder);

        /// <summary>True when a person would see no difference, so there is nothing to point at.</summary>
        public static bool LooksSame(SalaryEntry a, SalaryEntry b)
            => a.HoursWorked == b.HoursWorked
               && a.HourlyRate == b.HourlyRate
               && a.Advance == b.Advance
               && a.NetSalary == b.NetSalary
               && a.IsFinished == b.IsFinished
               && Text(a.FullName, b.FullName)
               && Text(a.Status, b.Status)
               && Text(a.Note, b.Note)
               && Text(a.ColorTag, b.ColorTag)
               && SameValues(a.CustomValues, b.CustomValues);

        /// <summary>The added columns: a change of them changes the whole table, not a row.</summary>
        public static bool SameColumns(IReadOnlyList<CustomSalaryField> a, IReadOnlyList<CustomSalaryField> b)
            => a.Count == b.Count && a.Zip(b).All(pair =>
                pair.First.Id == pair.Second.Id
                && pair.First.Name == pair.Second.Name
                && pair.First.Operation == pair.Second.Operation
                && pair.First.FirmName == pair.Second.FirmName
                && pair.First.Order == pair.Second.Order
                && pair.First.IsQrTransfer == pair.Second.IsQrTransfer
                && pair.First.QrMessageText == pair.Second.QrMessageText);

        /// <summary>Ids of the expenses that are new or have another name, sum or firm. Null when nothing at all differs.</summary>
        public static HashSet<string>? CompareExpenses(IReadOnlyList<FirmExpense> shown, IReadOnlyList<FirmExpense> fresh)
        {
            var byId = shown.ToDictionary(expense => expense.Id);
            var changed = fresh
                .Where(expense => !byId.TryGetValue(expense.Id, out var old)
                                  || old.Name != expense.Name || old.Amount != expense.Amount || old.FirmName != expense.FirmName)
                .Select(expense => expense.Id)
                .ToHashSet();
            return changed.Count == 0 && fresh.Count == shown.Count ? null : changed;
        }

        private static bool Text(string? a, string? b) => string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.Ordinal);

        private static bool SameValues(Dictionary<string, decimal>? a, Dictionary<string, decimal>? b)
        {
            a ??= new();
            b ??= new();
            return a.All(pair => b.GetValueOrDefault(pair.Key) == pair.Value) && b.All(pair => a.GetValueOrDefault(pair.Key) == pair.Value);
        }
    }
}
