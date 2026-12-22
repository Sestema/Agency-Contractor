using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace Win11DesktopApp.Services
{
    /// <summary>
    /// Files that only one side has although nothing is known about them: left over from before the first transfer, or
    /// removed on the other side before it. Usually the old folder of a person who is somewhere else by now.
    /// </summary>
    public sealed class TransferLeftover
    {
        /// <summary>The folder that the other side does not have at all, or the path of a single file.</summary>
        public required string Path { get; init; }
        public required bool IsFolder { get; init; }
        /// <summary>True when the source of the transfer has it, false when the target does.</summary>
        public required bool InSource { get; init; }
        public required IReadOnlyList<TransferItem> Items { get; init; }
        /// <summary>Where the same person is on the other side; null when this is not a person or nobody knows.</summary>
        public string? MovedTo { get; init; }
        /// <summary>Files of a moved person that their new folder does not have.</summary>
        public int OnlyHere { get; init; }

        /// <summary>True: both sides get it. False: it goes away.</summary>
        public bool? Keep
        {
            get => Items[0].Keep;
            set
            {
                foreach (var item in Items)
                    item.Keep = value;
            }
        }

        internal bool Covers(string folder) =>
            IsFolder && (folder.Equals(Path, StringComparison.OrdinalIgnoreCase) || folder.StartsWith(Path + "/", StringComparison.OrdinalIgnoreCase));

        /// <param name="personOf">The id of the person whose card lies in this folder on the side with the leftover.</param>
        /// <param name="folderOf">Where the other side has this person.</param>
        internal static List<TransferLeftover> Find(TransferPlan plan, Func<bool, string, string?> personOf, Func<bool, string, string?> folderOf)
        {
            var groups = new List<TransferLeftover>();
            foreach (var group in plan.Leftovers.GroupBy(item => (InSource: item.Source != null, Place: PlaceOf(item))))
            {
                var (inSource, (path, isFolder)) = group.Key;
                var (here, there) = inSource ? (plan.Source, plan.Target) : (plan.Target, plan.Source);
                var items = group.ToList();
                string? movedTo = null;
                var onlyHere = 0;
                if (isFolder && here.ContainsKey($"f:{path}/employee.json") && personOf(inSource, path) is { Length: > 0 } person
                    && folderOf(inSource, person) is { } folder && there.ContainsKey($"f:{folder}/employee.json"))
                {
                    movedTo = folder;
                    var present = there.Where(side => side.Key.StartsWith($"f:{folder}/", StringComparison.OrdinalIgnoreCase)).Select(side => side.Value.Hash).ToHashSet();
                    onlyHere = items.Count(item => item.Label != path + "/employee.json" && !present.Contains((item.Source ?? item.Target)!.Hash));
                }
                groups.Add(new TransferLeftover { Path = path, IsFolder = isFolder, InSource = inSource, Items = items, MovedTo = movedTo, OnlyHere = onlyHere });
            }
            foreach (var group in groups.Where(group => group.MovedTo != null && group.OnlyHere == 0))
                group.Keep = false; // everything is in the new folder
            return [.. groups.OrderBy(group => group.Path, StringComparer.CurrentCultureIgnoreCase)];

            (string, bool) PlaceOf(TransferItem item)
            {
                var (here, there) = item.Source != null ? (plan.Source, plan.Target) : (plan.Target, plan.Source);
                var parts = item.Label.Split('/');
                var missing = Enumerable.Range(1, parts.Length - 1).Select(count => string.Join('/', parts.Take(count))).Where(folder => !there.ContainsKey("d:" + folder)).ToList();
                return missing.Count == 0 ? (item.Label, false)
                    : (missing.FirstOrDefault(folder => here.ContainsKey($"f:{folder}/employee.json")) ?? missing[0], true);
            }
        }
    }

    /// <summary>
    /// "Create the next month" writes a row for everybody. A row in which nobody has entered anything is not news: the
    /// other side shows exactly the same row when it opens this month.
    /// </summary>
    internal static class TransferSalary
    {
        private const string Prefix = "r:salary_entries:";

        /// <summary>Takes the untouched rows out of the comparison; returns what has to be taken for known because of them.</summary>
        /// <param name="defaultRate">The rate of a person without an earlier month: (is the row on the first side, person).</param>
        public static Dictionary<string, string> LeaveOut(Dictionary<string, TransferSide> first, Dictionary<string, TransferSide> second,
            IReadOnlyDictionary<string, string> known, Func<bool, string, decimal> defaultRate)
        {
            var settled = new Dictionary<string, string>();
            var (firstRows, secondRows) = (Index(first), Index(second));
            foreach (var key in first.Keys.Union(second.Keys, StringComparer.OrdinalIgnoreCase)
                .Where(key => key.StartsWith(Prefix, StringComparison.Ordinal) && !known.ContainsKey(key)).ToList())
            {
                var (here, there) = (first.GetValueOrDefault(key), second.GetValueOrDefault(key));
                if (here?.Hash == there?.Hash)
                    continue;
                var hereUntouched = here != null && IsUntouched(here, secondRows, person => defaultRate(true, person));
                var thereUntouched = there != null && IsUntouched(there, firstRows, person => defaultRate(false, person));
                if ((here == null || hereUntouched) && (there == null || thereUntouched))
                {
                    first.Remove(key);
                    second.Remove(key);
                }
                else if (here != null && there != null && (hereUntouched || thereUntouched))
                    settled[key] = (hereUntouched ? here : there).Hash; // the other one was filled in: no question about it
            }
            return settled;
        }

        private sealed record Rows(Dictionary<string, TransferRow> ByPerson, HashSet<(int, int)> Months);

        private static Rows Index(Dictionary<string, TransferSide> side)
        {
            var rows = side.Where(pair => pair.Key.StartsWith(Prefix, StringComparison.Ordinal)).Select(pair => pair.Value.Data).OfType<TransferRow>().ToList();
            var people = new Dictionary<string, TransferRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
                people[PersonKey(row, row.Month!.Value)] = row;
            return new Rows(people, [.. rows.Select(row => row.Month!.Value)]);
        }

        private static string PersonKey(TransferRow row, (int Year, int Month) month) =>
            $"{month.Year}-{month.Month}|{row.Text("firm_name")}|{(row.Text("employee_id") is { Length: > 0 } id ? id : row.Text("full_name"))}";

        private static bool IsUntouched(TransferSide side, Rows other, Func<string, decimal> defaultRate)
        {
            var row = (TransferRow)side.Data!;
            // The advance is counted again from the advances and debts each time the month is opened.
            if (Number(row, "hours_worked") != 0 || row.Text("status") is not ("" or "pending") || row.Text("color_tag").Length > 0 || HasOwnFields(row.Text("custom_values")))
                return false;

            var (year, month) = row.Month!.Value;
            var before = month == 1 ? (year - 1, 12) : (year, month - 1);
            if (!other.Months.Contains(before))
                return false; // the other side could not make this month on its own
            return other.ByPerson.TryGetValue(PersonKey(row, before), out var last)
                ? Number(row, "hourly_rate") == Number(last, "hourly_rate") && row.Text("note") == last.Text("note")
                : row.Text("note").Length == 0 && row.Text("employee_id") is { Length: > 0 } person && Number(row, "hourly_rate") == defaultRate(person);
        }

        private static decimal Number(TransferRow row, string column) =>
            decimal.TryParse(row.Text(column), NumberStyles.Number, CultureInfo.InvariantCulture, out var number) ? number : 0;

        private static bool HasOwnFields(string json)
        {
            if (json.Length == 0)
                return false;
            try
            {
                using var fields = JsonDocument.Parse(json);
                return fields.RootElement.ValueKind != JsonValueKind.Object
                    || fields.RootElement.EnumerateObject().Any(field => field.Value.ValueKind != JsonValueKind.Number || field.Value.GetDecimal() != 0);
            }
            catch (JsonException)
            {
                return true;
            }
        }
    }
}
