using System;
using System.Collections.Generic;
using System.Linq;

namespace Win11DesktopApp.Models
{
    /// <summary>
    /// Totals of «to pay». A person in the minus gets nothing, so the debt counts as 0 and never lowers
    /// the money needed for the others. The person's own row and the debt carried over keep the real minus.
    /// </summary>
    public static class SalaryTotals
    {
        public static decimal Payable(decimal net) => Math.Max(0m, net);

        public static decimal SumPayable(this IEnumerable<SalaryEntry> entries) => entries.Sum(e => Payable(e.NetSalary));

        public static decimal SumSavedPayable(this IEnumerable<SalaryEntry> entries) => entries.Sum(e => Payable(e.SavedNetSalary));

        /// <summary>For months read from the database: the saved sum, or gross minus advance when nothing was saved yet.</summary>
        public static decimal StoredPayable(SalaryEntry entry)
            => Payable(entry.SavedNetSalary != 0m ? entry.SavedNetSalary : entry.GrossSalary - entry.Advance);
    }
}
