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
            // Out of the archive nobody is brought without a question.
            foreach (var group in groups.Where(group => group.MovedTo != null && group.OnlyHere == 0
                && (!TransferMove.IsArchive(group.Path) || TransferMove.IsArchive(group.MovedTo))))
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

    /// <param name="Folder">Inside the workspace.</param>
    internal sealed record TransferPerson(string Id, string Name, string Folder);

    /// <summary>
    /// A person who is in one folder on one side and in another folder on the other: archived, brought back or moved to
    /// another firm since the last transfer. All their files go together, so nobody is ever in two places.
    /// </summary>
    public sealed class TransferMove
    {
        public required string Name { get; init; }
        /// <summary>The folder of the person in the source of the transfer.</summary>
        public required string SourceFolder { get; init; }
        public required string TargetFolder { get; init; }
        public required IReadOnlyList<TransferItem> Items { get; init; }
        /// <summary>Both sides did something with this person, so the user has to choose one of them.</summary>
        public required bool IsAsked { get; init; }
        /// <summary>Without a question: the move was made in the source. Otherwise in the target, where it stays.</summary>
        public required bool IsMovedInSource { get; init; }
        public DateTime? SourceChangedUtc { get; init; }
        public DateTime? TargetChangedUtc { get; init; }

        /// <summary>The answer: the person as the source has them, or as the target does.</summary>
        public bool? TakeSource
        {
            get => Items[0].TakeSource;
            set
            {
                foreach (var item in Items)
                    item.TakeSource = value;
            }
        }

        internal static bool IsArchive(string folder) =>
            Helpers.FolderNames.AllArchiveFolderNames.Contains(folder.Split('/')[0], StringComparer.OrdinalIgnoreCase);

        internal static List<TransferMove> Find(TransferPlan plan, IEnumerable<TransferPerson> source, IEnumerable<TransferPerson> target, Func<TransferRow, string> folderIn)
        {
            var moves = new List<TransferMove>();
            var there = target.Where(person => person.Id.Length > 0).GroupBy(person => person.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            var used = new HashSet<TransferItem>();
            // Moving a person also writes the new folder into their salaries: such a row has to go with the person.
            var rows = plan.Items.Where(item => item.Kind == TransferKind.Record && DiffersOnlyInFolder(item))
                .ToLookup(item => (folderIn((TransferRow)item.Source!.Data!), folderIn((TransferRow)item.Target!.Data!)), Folders);
            foreach (var here in source.Where(person => person.Id.Length > 0))
            {
                if (!there.TryGetValue(here.Id, out var other) || here.Folder.Length == 0 || other.Folder.Length == 0 || here.Folder.Equals(other.Folder, StringComparison.OrdinalIgnoreCase))
                    continue;
                var (newCard, oldCard) = ($"f:{here.Folder}/employee.json", $"f:{other.Folder}/employee.json");
                if (!plan.Source.ContainsKey(newCard) || plan.Target.ContainsKey(newCard) || !plan.Target.ContainsKey(oldCard) || plan.Source.ContainsKey(oldCard))
                    continue; // not simply in another place

                var items = plan.Items.Where(item => IsIn(item, here.Folder) || IsIn(item, other.Folder)).Concat(rows[(here.Folder, other.Folder)]).ToList();
                if (items.Any(item => item.Change == TransferChange.Leftover || used.Contains(item)))
                    continue; // about leftovers the user is asked in another way
                used.UnionWith(items);
                var arrives = items.Any(item => item.Key.Equals(newCard, StringComparison.OrdinalIgnoreCase) && item.IsApplied);
                // Also one new document in the old folder is enough: it would stay there alone.
                var isMixed = items.Where(item => item.Kind == TransferKind.File).Select(item => item.IsApplied).Distinct().Count() > 1;
                moves.Add(new TransferMove
                {
                    Name = here.Name.Length > 0 ? here.Name : here.Folder.Split('/')[^1],
                    SourceFolder = here.Folder,
                    TargetFolder = other.Folder,
                    Items = items,
                    IsAsked = isMixed || items.Any(item => item.Change == TransferChange.Conflict),
                    IsMovedInSource = arrives,
                    SourceChangedUtc = NewestIn(plan.Source, here.Folder),
                    TargetChangedUtc = NewestIn(plan.Target, other.Folder),
                });
            }
            return [.. moves.OrderBy(move => move.Name, StringComparer.CurrentCultureIgnoreCase)];
        }

        private static readonly IEqualityComparer<(string, string)> Folders = EqualityComparer<(string, string)>.Create(
            (a, b) => a.Item1.Equals(b.Item1, StringComparison.OrdinalIgnoreCase) && a.Item2.Equals(b.Item2, StringComparison.OrdinalIgnoreCase),
            pair => HashCode.Combine(pair.Item1.ToUpperInvariant(), pair.Item2.ToUpperInvariant()));

        private static bool DiffersOnlyInFolder(TransferItem item)
        {
            if (item.Source?.Data is not TransferRow here || item.Target?.Data is not TransferRow there || !here.Values.ContainsKey("employee_folder")
                || TransferTable.Records.FirstOrDefault(table => item.Key.StartsWith($"r:{table.Name}:", StringComparison.Ordinal)) is not { } table)
                return false;
            return HashWithoutFolder(here) == HashWithoutFolder(there);

            string HashWithoutFolder(TransferRow row) =>
                table.HashOf(new TransferRow(row.Values.Where(pair => pair.Key != "employee_folder" && pair.Key != table.ChangedColumn).ToDictionary(), row.Month));
        }

        private static bool IsIn(TransferItem item, string folder) => item.Kind is TransferKind.File or TransferKind.Folder && IsIn(item.Label, folder);

        private static bool IsIn(string path, string folder) =>
            path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && (path.Length == folder.Length || path[folder.Length] == '/');

        private static DateTime? NewestIn(IReadOnlyDictionary<string, TransferSide> side, string folder) =>
            side.Values.Where(file => file.Kind == TransferKind.File && IsIn(file.Label, folder)).Max(file => file.ChangedUtc);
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
