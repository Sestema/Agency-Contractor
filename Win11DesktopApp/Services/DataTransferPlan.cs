using System;
using System.Collections.Generic;
using System.Linq;

namespace Win11DesktopApp.Services
{
    public enum TransferKind { File, Folder, Firm, Record }

    public enum TransferChange
    {
        New,
        Changed,
        Deleted,
        /// <summary>Different on both sides, and nobody can say which one is right: the user chooses.</summary>
        Conflict,
        /// <summary>Only the other side has it or has changed it. Nothing is done.</summary>
        Stays,
        /// <summary>A file of one side, and nobody knows whether it is new or was removed on the other: the user chooses.</summary>
        Leftover,
    }

    /// <summary>One thing as it is on one side. <see cref="Hash"/> is equal on both sides when the content is equal.</summary>
    public sealed record TransferSide(TransferKind Kind, string Hash, string Label, DateTime? ChangedUtc, object? Data = null);

    public sealed class TransferItem
    {
        public required string Key { get; init; }
        public required TransferChange Change { get; init; }
        public TransferSide? Source { get; init; }
        public TransferSide? Target { get; init; }

        /// <summary>
        /// The answer of the user to a conflict; null until there is one. Also for everything of a person about whom
        /// the user was asked: then it decides whatever <see cref="Change"/> says.
        /// </summary>
        public bool? TakeSource { get; set; }

        /// <summary>The answer of the user to a leftover: true when both sides should have it, false to remove it.</summary>
        public bool? Keep { get; set; }

        public TransferKind Kind => (Source ?? Target!).Kind;
        public string Label => (Source ?? Target!).Label;
        public bool IsApplied => TakeSource == true
            || (TakeSource == null && Change is (TransferChange.New or TransferChange.Changed or TransferChange.Deleted))
            || (Change == TransferChange.Leftover && Keep == (Source != null));

        /// <summary>The only thing a transfer ever changes in its source.</summary>
        public bool IsRemovedFromSource => Change == TransferChange.Leftover && Keep == false && Source != null;
    }

    /// <summary>
    /// What has to be done to bring the changes of one side to the other. <c>known</c> is how both sides were after the
    /// last transfer. Only with it can "new here" be told from "deleted there".
    /// </summary>
    public sealed class TransferPlan
    {
        public required IReadOnlyDictionary<string, TransferSide> Source { get; init; }
        public required IReadOnlyDictionary<string, TransferSide> Target { get; init; }
        public required IReadOnlyList<TransferItem> Items { get; init; }
        /// <summary>False for the first transfer between this folder and this server.</summary>
        public bool HasHistory { get; init; }

        public IEnumerable<TransferItem> Conflicts => Items.Where(item => item.Change == TransferChange.Conflict);
        public IEnumerable<TransferItem> Applied => Items.Where(item => item.IsApplied);
        public IEnumerable<TransferItem> Leftovers => Items.Where(item => item.Change == TransferChange.Leftover);
        /// <summary>The leftovers by folder, as the user is asked about them.</summary>
        public IReadOnlyList<TransferLeftover> LeftoverGroups { get; internal set; } = [];
        /// <summary>People who are in another folder on the other side, for instance in the archive.</summary>
        public IReadOnlyList<TransferMove> Moves { get; internal set; } = [];
        public bool IsDecided => Conflicts.All(item => item.TakeSource != null) && Leftovers.All(item => item.Keep != null)
            && Moves.All(move => !move.IsAsked || move.TakeSource != null);

        public int Count(TransferChange change, bool files) =>
            Items.Count(item => item.Change == change && item.Kind != TransferKind.Folder && item.Kind == TransferKind.File == files);

        public static TransferPlan Make(
            IReadOnlyDictionary<string, TransferSide> source,
            IReadOnlyDictionary<string, TransferSide> target,
            IReadOnlyDictionary<string, string> known,
            Func<string, bool>? isLeftover = null)
        {
            var items = new List<TransferItem>();
            foreach (var key in source.Keys.Union(target.Keys, StringComparer.OrdinalIgnoreCase))
            {
                var (here, there) = (source.GetValueOrDefault(key), target.GetValueOrDefault(key));
                if (Decide(here?.Hash, there?.Hash, known.GetValueOrDefault(key)) is { } change)
                    items.Add(new TransferItem { Key = key, Change = AsksAboutLeftover(change) ? TransferChange.Leftover : change, Source = here, Target = there });

                // In the first transfer everything of the source is wanted, but what only the target has needs an answer.
                bool AsksAboutLeftover(TransferChange found) =>
                    (here ?? there)!.Kind == TransferKind.File && (here == null || there == null) && !known.ContainsKey(key)
                    && ((known.Count == 0 && found == TransferChange.Stays) || isLeftover?.Invoke(key) == true);
            }
            return new TransferPlan
            {
                Source = source,
                Target = target,
                Items = [.. items.OrderBy(item => item.Kind).ThenBy(item => item.Label, StringComparer.CurrentCultureIgnoreCase).ThenBy(item => item.Key, StringComparer.OrdinalIgnoreCase)],
                HasHistory = known.Count > 0,
            };
        }

        /// <summary>In <c>known</c>: only one side has it, and that is right so.</summary>
        internal const string Unasked = "";

        /// <summary>Null: nothing to do, both sides are equal.</summary>
        internal static TransferChange? Decide(string? source, string? target, string? known)
        {
            if (source == target)
                return null;
            if (known == Unasked)
                known = null;
            if (source == known)
                return TransferChange.Stays; // the change was made on the other side
            if (target == known) // also when both are missing: it is new
                return target == null ? TransferChange.New : source == null ? TransferChange.Deleted : TransferChange.Changed;
            return TransferChange.Conflict;
        }

        /// <summary>
        /// How things are after the transfer. An answer "keep the other one" is remembered as well: the refused
        /// version is then the known one, and the kept one is simply newer.
        /// </summary>
        public static Dictionary<string, string> Remember(TransferPlan done, TransferPlan after, IReadOnlyDictionary<string, string> known)
        {
            var next = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var different = after.Items.Select(item => item.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, side) in after.Source)
                if (!different.Contains(key))
                    next[key] = side.Hash;
            foreach (var key in different)
                if (known.TryGetValue(key, out var hash))
                    next[key] = hash;
            foreach (var item in after.Items.Where(item => item.Kind == TransferKind.File && (item.Source == null || item.Target == null)))
                next.TryAdd(item.Key, Unasked);
            foreach (var item in done.Items.Where(item => item.TakeSource == false && different.Contains(item.Key)))
            {
                if (item.Source != null)
                    next[item.Key] = item.Source.Hash;
                else
                    next[item.Key] = Unasked;
            }
            return next;
        }
    }
}
