using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Win11DesktopApp.Services
{
    /// <summary>Somebody who can get a task. Closed: the firms this person does not see. IsOwner: the main login, which has no name of its own.</summary>
    public sealed record TaskPerson(int Id, string Name, string Icon, List<string> Closed, bool IsOwner = false);

    /// <summary>Due: "2026-12-31", or empty: then it is for today until it is done. The times are in UTC. Names: of People, in the same order.</summary>
    public sealed record TeamTask(string Id, string Text, string Firm, string PersonId, string Person, string Due, bool IsImportant, bool ForAll, List<int> People, List<string> Names,
        int By, string ByName, DateTime At, DateTime? DoneAt, string DoneBy, bool CanDelete, List<TaskLine>? Talk = null, int Fresh = 0, List<TaskEdit>? Edits = null)
    {
        /// <summary>From the oldest.</summary>
        public List<TaskLine> Talk { get; init; } = Talk ?? [];
    }

    /// <summary>
    /// One line under a task. Kind: "say" is written by somebody, the others tell what was done: "due" (Text: the new day or empty), "for" (the names; empty: everybody), "done", "open", "important", "usual".
    /// </summary>
    /// <param name="N">When, in milliseconds since 1970; it is also the number of the line.</param>
    public sealed record TaskLine(long N, int By, string Name, string Kind, string Text, bool IsMine = false, bool CanDelete = false)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsSaid => Kind == "say";
        [System.Text.Json.Serialization.JsonIgnore]
        public DateTime At => DateTimeOffset.FromUnixTimeMilliseconds(N).UtcDateTime;
    }

    /// <summary>When the text of a task was corrected, and by whom.</summary>
    public sealed record TaskEdit(long N, int By, string Name);

    /// <summary>What this login may see of the tasks of the open folder. People: whoever asks is the first one.</summary>
    public sealed record TaskBook(int Me, bool SeesAll, List<string> Firms, List<TaskPerson> People, List<TeamTask> Tasks, bool CanSay = false, bool CanCorrect = false);

    /// <summary>Id: made with the first try, so that sending it again adds nothing.</summary>
    public sealed record NewTeamTask(string Id, string Text, string Firm, string PersonId, bool ForAll, IReadOnlyList<int> People);

    /// <summary>Only what is said is changed. TextWas: with Text, what stood there before; when it is another one now, the server says so.</summary>
    public sealed record TeamTaskChange(bool? Done = null, bool? Important = null, string? Due = null, bool? ForAll = null, IReadOnlyList<int>? People = null, string? Text = null, string? TextWas = null);

    public enum TaskFilter { Mine, Given, All }

    /// <summary>The days of the open tasks, and then the done ones.</summary>
    public enum TaskPart { Late, Today, Soon, Later, DoneToday, DoneBefore }

    /// <summary>The rules of the tasks, the same as on the phone (iPhoneApp/src/logic/tasks.ts).</summary>
    public static class TaskRules
    {
        private const string DayFormat = "yyyy-MM-dd";

        public static bool IsMine(TeamTask task, int me) => task.ForAll || task.People.Contains(me);

        /// <summary>Given by me to somebody else, also when I do it, too.</summary>
        public static bool IsGiven(TeamTask task, int me) => task.By == me && (task.ForAll || task.People.Any(id => id != me));

        /// <summary>Of a chosen firm: its tasks and the ones about no firm.</summary>
        public static IEnumerable<TeamTask> For(TaskBook book, TaskFilter filter, string firm = "") => book.Tasks.Where(task =>
            (filter == TaskFilter.All || (filter == TaskFilter.Mine ? IsMine(task, book.Me) : IsGiven(task, book.Me))) && (firm.Length == 0 || task.Firm.Length == 0 || SameFirm(task.Firm, firm)));

        public static bool SameFirm(string one, string other) => KeyOf(one) == KeyOf(other);

        private static string KeyOf(string firm) => firm.Replace('_', ' ').Trim().TrimEnd('.').ToLowerInvariant();

        public static string KeyOf(DateTime day) => day.ToString(DayFormat, CultureInfo.InvariantCulture);

        /// <summary>Null: without a day.</summary>
        public static DateTime? DayOf(string due) => DateTime.TryParseExact(due, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

        /// <summary>Never today.</summary>
        public static DateTime NextMonday(DateTime today) => today.Date.AddDays((8 - (int)today.DayOfWeek) % 7 is var days and > 0 ? days : 7);

        public static int DaysTo(TeamTask task, DateTime today) => DayOf(task.Due) is { } day ? (day - today.Date).Days : 0;

        public static TaskPart PartOf(TeamTask task, DateTime today) => task.DoneAt is { } done
            ? done.ToLocalTime().Date == today.Date ? TaskPart.DoneToday : TaskPart.DoneBefore
            : DaysTo(task, today) switch { < 0 => TaskPart.Late, 0 => TaskPart.Today, <= 7 => TaskPart.Soon, _ => TaskPart.Later };

        /// <summary>By days, the important ones first; of the done ones the last one first. Empty parts are left out.</summary>
        public static List<(TaskPart Part, List<TeamTask> Tasks)> Parts(IEnumerable<TeamTask> tasks, DateTime today) => [.. tasks
            .GroupBy(task => PartOf(task, today)).OrderBy(part => part.Key)
            .Select(part => (part.Key, part.Key >= TaskPart.DoneToday
                ? part.OrderByDescending(task => task.DoneAt).ToList()
                : part.OrderBy(task => DaysTo(task, today)).ThenByDescending(task => task.IsImportant).ThenBy(task => task.At).ToList()))];

        /// <summary>Everything that was with a task, from its first day. What was not written down is put in from the task itself.</summary>
        public static List<TaskLine> Feed(TeamTask task)
        {
            static long NumberOf(DateTime time) => new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
            List<TaskLine> feed = [new(NumberOf(task.At), task.By, task.ByName, "added", string.Empty), .. task.Talk, .. (task.Edits ?? []).Select(edit => new TaskLine(edit.N, edit.By, edit.Name, "text", string.Empty))];
            if (task.DoneAt is { } done && !task.Talk.Any(line => line.Kind == "done"))
                feed.Add(new(NumberOf(done), 0, task.DoneBy, "done", string.Empty));
            return [.. feed.OrderBy(line => line.N)];
        }

        /// <summary>For the badge on the home page: all I have not done yet, of all firms, as on the phone.</summary>
        public static int CountOpen(TaskBook? book) => book == null ? 0
            : For(book, TaskFilter.Mine).Count(task => task.DoneAt == null);

        /// <summary>Only who sees the firm can get a task about it.</summary>
        public static bool MayGet(TaskPerson person, string firm) => firm.Length == 0 || !person.Closed.Any(closed => SameFirm(closed, firm));

        /// <summary>The firms of the last tasks this login has given.</summary>
        public static List<string> LastFirms(TaskBook book, int most = 3) => [.. book.Tasks.Where(task => task.By == book.Me && task.Firm.Length > 0).OrderByDescending(task => task.At)
            .Select(task => book.Firms.FirstOrDefault(firm => SameFirm(firm, task.Firm))).OfType<string>().Distinct().Take(most)];

        /// <summary>Every word of the search begins a word of the name: "nov" finds Novák.</summary>
        public static bool Begins(string name, string search)
        {
            var words = Words(name);
            return Words(search).All(word => words.Any(part => part.StartsWith(word, StringComparison.Ordinal)));
        }

        /// <summary>Every word of the search is somewhere in the text.</summary>
        public static bool Has(string text, string search)
        {
            text = Fold(text);
            return Fold(search).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).All(word => text.Contains(word, StringComparison.Ordinal));
        }

        private static string[] Words(string text) => new string([.. Fold(text).Select(letter => char.IsLetterOrDigit(letter) ? letter : ' ')]).Split(' ', StringSplitOptions.RemoveEmptyEntries);

        private static string Fold(string text) => new string([.. text.Normalize(NormalizationForm.FormD).Where(letter => CharUnicodeInfo.GetUnicodeCategory(letter) != UnicodeCategory.NonSpacingMark)])
            .Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }

    /// <summary>
    /// The tasks of the open folder. They are only on the server: with a folder, and with an older server, there are none.
    /// Nothing is kept on this PC; <see cref="ServerNewsService"/> says when somebody has changed one.
    /// </summary>
    public sealed class ServerTasksService
    {
        private readonly SemaphoreSlim _gate = new(1);
        private readonly Func<AgencyServerClient?> _client;
        private AgencyServerClient? _bookOf;
        private string? _mark;
        private DateTime _day;

        public ServerTasksService() : this(() => ServerWorkspace.Current?.Client) { }

        internal ServerTasksService(Func<AgencyServerClient?> client) => _client = client;

        public static bool IsThere => ServerWorkspace.Current?.HasTasks == true;

        /// <summary>Null: not read yet.</summary>
        public TaskBook? Book { get; private set; }

        public int CountOpen => TaskRules.CountOpen(Book);

        /// <summary>Comes from any thread.</summary>
        public event Action? Changed;

        /// <summary>Somebody else has written something, and it was not there before. Comes from any thread.</summary>
        public event Action<TeamTask, TaskLine>? Said;

        // The last line of every task that is known already.
        private Dictionary<string, long>? _lastLines;

        /// <summary>The news of the server, every few seconds. Mark: another text after a change of any task; null: an older server.</summary>
        internal async Task NoticeAsync(string? mark, CancellationToken cancel = default)
        {
            if (mark == null)
                return;
            if (mark != _mark || !ReferenceEquals(_bookOf, _client()))
            {
                await LoadAsync(cancel).ConfigureAwait(false);
                _mark = mark; // only now: without an answer it is asked again next time
            }
            else if (_day != ServerWorkspace.Today)
                Tell(); // what was for tomorrow is for today now
        }

        public async Task LoadAsync(CancellationToken cancel = default)
        {
            // One after another, so that an older answer never replaces a newer one.
            await _gate.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                var client = Client;
                var book = await client.GetTasksAsync(cancel).ConfigureAwait(false);
                (Book, _bookOf, var isSame) = (book, client, ReferenceEquals(_bookOf, client));
                TellSaid(book, isSame);
            }
            finally
            {
                _gate.Release();
            }
            Tell();
        }

        public async Task AddAsync(NewTeamTask task)
        {
            await Client.AddTaskAsync(task).ConfigureAwait(false);
            await ReadAgainAsync().ConfigureAwait(false);
        }

        public async Task ChangeAsync(string id, TeamTaskChange change)
        {
            await Client.ChangeTaskAsync(id, change).ConfigureAwait(false);
            await ReadAgainAsync().ConfigureAwait(false);
        }

        /// <param name="wordId">Made with the first try, so that sending it again adds nothing.</param>
        public async Task SayAsync(string id, string wordId, string text)
        {
            await Client.SayInTaskAsync(id, wordId, text).ConfigureAwait(false);
            await ReadAgainAsync().ConfigureAwait(false);
        }

        public async Task UnsayAsync(string id, long number)
        {
            await Client.UnsayInTaskAsync(id, number).ConfigureAwait(false);
            await ReadAgainAsync().ConfigureAwait(false);
        }

        /// <summary>Everything in this task was read. Seen at once; when the server does not hear of it, the mark comes back later.</summary>
        public async Task ReadTalkAsync(TeamTask task)
        {
            if (task.Fresh == 0 || task.Talk.Count == 0 || Book is not { } book)
                return;
            Book = book with { Tasks = [.. book.Tasks.Select(one => one.Id == task.Id ? one with { Fresh = 0 } : one)] };
            Tell();
            try
            {
                await Client.TaskSeenAsync(task.Id, task.Talk[^1].N).ConfigureAwait(false);
            }
            catch (AgencyServerException)
            {
            }
        }

        // What was written while the program was closed has only the mark in the list.
        private void TellSaid(TaskBook book, bool isSame)
        {
            var known = isSame ? _lastLines : null;
            _lastLines = book.Tasks.ToDictionary(task => task.Id, task => task.Talk.Count == 0 ? 0 : task.Talk[^1].N);
            if (known == null || Said is not { } said)
                return;
            foreach (var task in book.Tasks)
                if (task.Fresh > 0 && known.TryGetValue(task.Id, out var last))
                    foreach (var line in task.Talk.Where(line => line.IsSaid && !line.IsMine && line.N > last))
                        said(task, line);
        }

        /// <summary>The key for <see cref="UndoAsync"/>; empty when it cannot be put back.</summary>
        public async Task<string> DeleteAsync(string id)
        {
            var key = await Client.DeleteTaskAsync(id).ConfigureAwait(false);
            await ReadAgainAsync().ConfigureAwait(false);
            return key;
        }

        public async Task UndoAsync(string key)
        {
            await Client.UndoTaskAsync(key).ConfigureAwait(false);
            await ReadAgainAsync().ConfigureAwait(false);
        }

        private AgencyServerClient Client => _client() ?? throw new AgencyServerException("ServerErrorNoConnection");

        // The change itself is saved already: it must not look like a failure when only the new list does not come. The news bring it.
        private async Task ReadAgainAsync()
        {
            try
            {
                await LoadAsync().ConfigureAwait(false);
            }
            catch (AgencyServerException)
            {
                _mark = null;
            }
        }

        private void Tell()
        {
            _day = ServerWorkspace.Today;
            Changed?.Invoke();
        }
    }
}
