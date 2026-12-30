using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>The name of a day over its tasks.</summary>
    public sealed record TaskHeader(TaskPart Part, string Title, int Count, bool IsFolded)
    {
        public bool IsHeader => true;
        public bool IsLate => Part == TaskPart.Late;
        public bool CanFold => Part == TaskPart.DoneBefore;
    }

    /// <summary>One line of the talk about a task: something written, or what was done with the task.</summary>
    public sealed record TaskSaid(TaskLine Line, string Name, string Time, string Text, string Icon)
    {
        public bool IsEvent => !Line.IsSaid;
        public bool IsMine => Line.IsMine;
        public bool CanDelete => Line.CanDelete;
    }

    /// <summary>One task as the list and the card on the right show it. It never changes: after a change there is another one.</summary>
    public sealed class TaskRow
    {
        internal TaskRow(TeamTask task, TaskBook book, DateTime today)
        {
            Task = task;
            string Res(string key) => ServerWorkspace.Text(key);
            var part = TaskRules.PartOf(task, today);
            (IsDone, IsLate) = (task.DoneAt != null, part == TaskPart.Late);
            var names = task.People.Select((id, index) => book.People.FirstOrDefault(person => person.Id == id) is { } person ? NameOf(person) : task.Names.ElementAtOrDefault(index) ?? string.Empty).ToList();
            ForText = task.ForAll ? Res("TkEverybody") : string.Join(", ", names);
            var face = book.People.FirstOrDefault(person => person.Id == task.People.FirstOrDefault());
            (FaceIcon, FaceName, More) = task.ForAll ? (string.Empty, string.Empty, string.Empty)
                : (face?.Icon ?? string.Empty, names.FirstOrDefault() ?? string.Empty, names.Count > 1 ? $"+{names.Count - 1}" : string.Empty);
            var isOnlyMine = !task.ForAll && task.People.Count == 1 && task.People[0] == book.Me;
            Meta = string.Join("  ·  ", new[]
            {
                string.Join(", ", new[] { task.Person, task.Firm }.Where(text => text.Length > 0)),
                task.By == book.Me ? string.Empty : string.Format(Res("TkFromFmt"), task.ByName),
                isOnlyMine ? string.Empty : string.Format(Res("TkForFmt"), ForText),
                IsDone && task.DoneBy.Length > 0 ? string.Format(Res("TkDoneByShortFmt"), task.DoneBy) : string.Empty,
            }.Where(text => text.Length > 0));
            var day = TaskRules.DayOf(task.Due);
            Day = IsDone || day == null || day == today ? string.Empty : day == today.AddDays(1) ? Res("TkTomorrow") : DayText(day.Value, today);
            DateText = day == null ? Res(IsDone ? "TkWithoutDay" : "TkNoDay") : day == today ? Res("TkToday") : day == today.AddDays(1) ? $"{Res("TkTomorrow")}, {DayText(day.Value, today)}" : DayText(day.Value, today);
            CanSay = book.CanSay;
            CanCorrect = book.CanCorrect && task.CanDelete && !IsDone;
            Talk = [.. TaskRules.Feed(task).Select(line => new TaskSaid(line, line is { IsSaid: true, IsMine: true } ? Res("TkTalkYou") : line.Name, When(line.At, today),
                line.IsSaid ? line.Text : EventText(line, today), book.People.FirstOrDefault(person => person.Id == line.By)?.Icon ?? string.Empty))];
            var said = task.Talk.Where(line => line.IsSaid).ToList();
            TalkText = task.Fresh > 0 ? string.Format(Res(task.Fresh == 1 ? "TkTalkNewOneFmt" : task.Fresh < 5 ? "TkTalkNewFewFmt" : "TkTalkNewManyFmt"), task.Fresh) : said.Count > 0 ? said.Count.ToString(CultureInfo.InvariantCulture) : string.Empty;
            LastWord = said.Count == 0 ? string.Empty : $"{(said[^1].IsMine ? Res("TkTalkYou") : said[^1].Name.Split(' ')[0])}: {string.Join(' ', said[^1].Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))}";
            Stamp = JsonSerializer.Serialize(new { task, Meta, Day, DateText, Talk, TalkText, FaceIcon, FaceName, IsLate, CanSay, CanCorrect });
        }

        public TeamTask Task { get; }
        public bool IsHeader => false;
        public bool HasDay => Day.Length > 0;
        public bool HasMeta => Meta.Length > 0;
        public bool HasFirm => Task.Firm.Length > 0;
        public bool HasPerson => Task.Person.Length > 0;
        public string Text => Task.Text;
        public bool IsDone { get; }
        public bool IsLate { get; }
        public bool IsImportant => Task.IsImportant;
        public bool CanDelete => Task.CanDelete;
        /// <summary>Its text: whoever may delete it, while it is not done.</summary>
        public bool CanCorrect { get; }
        public bool IsForAll => Task.ForAll;
        public string FaceIcon { get; }
        public string FaceName { get; }
        /// <summary>"+2", when it is for several people.</summary>
        public string More { get; }
        public string Meta { get; }
        /// <summary>For the list, where the day is mostly said by the header already.</summary>
        public string Day { get; }
        public string DateText { get; }
        public string ForText { get; }
        public IReadOnlyList<TaskSaid> Talk { get; }
        /// <summary>"2 нові" while something is not read, otherwise how much was written; empty: nothing.</summary>
        public string TalkText { get; }
        public bool HasTalk => TalkText.Length > 0;
        public bool HasFresh => Task.Fresh > 0;
        public string LastWord { get; }
        public bool CanSay { get; }
        /// <summary>A done task is only read.</summary>
        public bool CanWrite => CanSay && !IsDone;
        public bool IsClosed => CanSay && IsDone;
        /// <summary>Another one when anything of it looks different.</summary>
        internal string Stamp { get; }

        internal static string NameOf(TaskPerson person) => person.Name.Length > 0 ? person.Name : ServerWorkspace.Text("SettingsUsersRoleOwner");

        private static string DayText(DateTime day, DateTime today) => day.ToString(day.Year == today.Year ? "dd.MM" : "dd.MM.yyyy", CultureInfo.InvariantCulture);

        private static string EventText(TaskLine line, DateTime today)
        {
            string Res(string key) => ServerWorkspace.Text(key);
            return line.Kind switch
            {
                "due" => TaskRules.DayOf(line.Text) is { } day ? string.Format(Res("TkTalkDueFmt"), DayText(day, today)) : Res("TkTalkNoDay"),
                "for" => string.Format(Res("TkTalkForFmt"), line.Text.Length > 0 ? line.Text : Res("TkToAll")),
                "done" => Res("TkDone"),
                "open" => Res("TkTalkOpen"),
                "text" => Res("TkTalkText"),
                "important" => Res("TkTalkImportant"),
                "usual" => Res("TkTalkUsual"),
                _ => Res("TkTalkAdded"),
            };
        }

        private static string When(DateTime time, DateTime today)
        {
            time = time.ToLocalTime();
            return (time.Date == today ? string.Empty : DayText(time, today) + " ") + time.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// The tasks of the own team (only with the server): a list by days, the card of the chosen one, a window for a new one and one to hand a task over.
    /// </summary>
    public sealed class TasksViewModel : ViewModelBase, ICleanable
    {
        private static readonly TimeSpan UndoTime = TimeSpan.FromSeconds(8);
        private readonly ServerTasksService _tasks;
        private readonly Func<IReadOnlyList<string>, List<TaskWorker>> _readWorkers;
        private readonly DispatcherTimer _undoTimer = new() { Interval = UndoTime };
        private readonly HashSet<string> _busy = [];
        private string _undoKey = string.Empty;
        private bool _isSyncing, _isDoneOpen;

        public TasksViewModel(ServerTasksService tasks, NavigationService navigation, CompanyService companies, EmployeeService employees)
            : this(tasks, firms => TaskWorker.Read(firms, companies, employees), () => navigation.NavigateTo<MainViewModel>()) { }

        internal TasksViewModel(ServerTasksService tasks, Func<IReadOnlyList<string>, List<TaskWorker>> readWorkers, Action goBack)
        {
            _tasks = tasks;
            _readWorkers = readWorkers;
            GoBackCommand = new RelayCommand(_ => goBack());
            FilterCommand = new RelayCommand(name => Filter = Enum.Parse<TaskFilter>((string)name!));
            ReloadCommand = new AsyncRelayCommand(_ => LoadAsync());
            FoldCommand = new RelayCommand(_ => { _isDoneOpen = !_isDoneOpen; Refresh(); });
            NewCommand = new RelayCommand(_ => OpenNew());
            DoneCommand = new AsyncRelayCommand(row => ChangeAsync(row, task => new TeamTaskChange(Done: task.DoneAt == null)));
            ImportantCommand = new AsyncRelayCommand(row => ChangeAsync(row, task => new TeamTaskChange(Important: !task.IsImportant)));
            TomorrowCommand = new AsyncRelayCommand(row => PutOffAsync(row, Today.AddDays(1)));
            MondayCommand = new AsyncRelayCommand(row => PutOffAsync(row, TaskRules.NextMonday(Today)));
            OtherDayCommand = new RelayCommand(row => { if (Of(row) is { } one) OpenDays(one); });
            NoDayCommand = new AsyncRelayCommand(row => { IsDayPanelOpen = false; return ChangeAsync(row, _ => new TeamTaskChange(Due: string.Empty)); });
            HandOverCommand = new RelayCommand(row => OpenHandOver(Of(row)));
            HandOverNowCommand = new AsyncRelayCommand(_ => HandOverAsync(), _ => HandOver != null);
            CloseHandOverCommand = new RelayCommand(_ => HandOver = null);
            CorrectCommand = new RelayCommand(row => OpenCorrection(Of(row)));
            CorrectNowCommand = new AsyncRelayCommand(_ => CorrectAsync());
            CloseCorrectionCommand = new RelayCommand(_ => Correction = null);
            CopyCommand = new RelayCommand(row => Copy(Of(row)));
            WhatsAppCommand = new RelayCommand(row => SendWhatsApp(Of(row)));
            DeleteCommand = new AsyncRelayCommand(row => DeleteAsync(Of(row)));
            SayCommand = new AsyncRelayCommand(_ => SayAsync());
            UnsayCommand = new AsyncRelayCommand(line => UnsayAsync(line as TaskSaid));
            CopyWordCommand = new RelayCommand(line => { if (line is TaskSaid said) Copy(said.Text); });
            UndoCommand = new AsyncRelayCommand(_ => UndoAsync());
            _undoTimer.Tick += (_, _) => HideUndo();
            _tasks.Changed += OnChanged;
            Refresh();
        }

        private static DateTime Today => ServerWorkspace.Today;

        public ICommand GoBackCommand { get; }
        public ICommand FilterCommand { get; }
        public ICommand ReloadCommand { get; }
        public ICommand FoldCommand { get; }
        public ICommand NewCommand { get; }
        public ICommand DoneCommand { get; }
        public ICommand ImportantCommand { get; }
        public ICommand TomorrowCommand { get; }
        public ICommand MondayCommand { get; }
        public ICommand OtherDayCommand { get; }
        public ICommand NoDayCommand { get; }
        public ICommand HandOverCommand { get; }
        public ICommand HandOverNowCommand { get; }
        public ICommand CloseHandOverCommand { get; }
        public ICommand CorrectCommand { get; }
        public ICommand CorrectNowCommand { get; }
        public ICommand CloseCorrectionCommand { get; }
        public ICommand CopyCommand { get; }
        public ICommand WhatsAppCommand { get; }
        public ICommand DeleteCommand { get; }
        public ICommand SayCommand { get; }
        public ICommand UnsayCommand { get; }
        public ICommand CopyWordCommand { get; }
        public ICommand UndoCommand { get; }

        // ---- The list ----

        /// <summary><see cref="TaskHeader"/> and <see cref="TaskRow"/>, one under another.</summary>
        public ObservableCollection<object> Items { get; } = [];

        /// <summary>The first one, empty, stands for all firms.</summary>
        public ObservableCollection<string> Firms { get; } = [string.Empty];

        private TaskFilter _filter;
        public TaskFilter Filter { get => _filter; set { if (SetProperty(ref _filter, value)) Refresh(); } }

        private string _search = string.Empty;
        public string Search { get => _search; set { if (SetProperty(ref _search, value ?? string.Empty)) Refresh(); } }

        private string _firm = string.Empty;
        public string Firm { get => _firm; set { if (!_isSyncing && SetProperty(ref _firm, value ?? string.Empty)) Refresh(); } }

        private TaskRow? _chosen;
        public TaskRow? Chosen
        {
            get => _chosen;
            set
            {
                var before = _chosen?.Task.Id;
                if (_isSyncing || !SetProperty(ref _chosen, value))
                    return;
                OnPropertyChanged(nameof(HasChosen));
                IsDayPanelOpen = false;
                if (before != value?.Task.Id)
                    OnPropertyChanged(nameof(Word));
                ReadTalk();
            }
        }
        public bool HasChosen => Chosen != null;

        /// <summary>What the list control has selected. A header is no task.</summary>
        public object? Selected { get => Chosen; set { if (value is TaskRow row) Chosen = row; } }

        public string DoneText { get; private set; } = string.Empty;
        public string Problem { get; private set; } = string.Empty;
        public bool HasProblem => Problem.Length > 0;
        public bool IsLoading => _tasks.Book == null && !HasProblem;
        public bool IsEmpty => _tasks.Book != null && Items.Count == 0;
        public bool HasItems => Items.Count > 0;
        public bool IsSearching => Search.Trim().Length > 0 || Firm.Length > 0;
        public string EmptyTitle => ServerWorkspace.Text(IsSearching ? "TkNothingFound" : "TkEmpty");
        public string EmptyText => IsSearching ? string.Empty : ServerWorkspace.Text(Filter == TaskFilter.Given ? "TkEmptyGiven" : "TkEmptyText");

        /// <summary>When the page is opened: what is there from before is shown meanwhile.</summary>
        public async Task LoadAsync()
        {
            SetProblem(string.Empty);
            try
            {
                await _tasks.LoadAsync();
            }
            catch (AgencyServerException ex)
            {
                if (_tasks.Book == null)
                    SetProblem(ServerWorkspace.Text(ex.MessageKey));
                else
                    Say(ex);
            }
        }

        private void SetProblem(string problem)
        {
            Problem = problem;
            Tell();
        }

        private void OnChanged()
        {
            if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
                dispatcher.BeginInvoke(Refresh);
            else
                Refresh();
        }

        internal void Refresh()
        {
            if (_tasks.Book is not { } book)
            {
                Tell();
                return;
            }
            SyncFirms(book);
            var (today, search) = (Today, Search.Trim());
            var mine = TaskRules.For(book, TaskFilter.Mine, Firm).Select(task => TaskRules.PartOf(task, today)).ToList();
            var (now, done) = (mine.Count(part => part is TaskPart.Late or TaskPart.Today), mine.Count(part => part == TaskPart.DoneToday));
            DoneText = now + done == 0 ? string.Empty : string.Format(ServerWorkspace.Text("TkDoneOfFmt"), done, now + done);

            var items = new List<object>();
            foreach (var (part, tasks) in TaskRules.Parts(TaskRules.For(book, Filter, Firm).Where(task => TaskRules.Has($"{task.Text} {task.Person} {task.Firm} {task.ByName} {string.Join(' ', task.Names)}", search)), today))
            {
                // What is looked for must not hide under a closed header.
                var isFolded = part == TaskPart.DoneBefore && !_isDoneOpen && search.Length == 0;
                items.Add(new TaskHeader(part, ServerWorkspace.Text("TkPart_" + part), tasks.Count, isFolded));
                if (!isFolded)
                    items.AddRange(tasks.Select(task => new TaskRow(task, book, today)));
            }
            var before = Chosen?.Task.Id;
            _isSyncing = true;
            Sync(Items, items);
            _isSyncing = false;
            var rows = Items.OfType<TaskRow>().ToList();
            Chosen = rows.FirstOrDefault(row => row.Task.Id == before) ?? rows.FirstOrDefault(row => !row.IsDone);
            OnPropertyChanged(nameof(Selected));
            Tell();
        }

        private void SyncFirms(TaskBook book)
        {
            var firms = book.Firms.Order(StringComparer.CurrentCultureIgnoreCase).Prepend(string.Empty).ToList();
            if (firms.SequenceEqual(Firms))
                return;
            _isSyncing = true;
            // Never emptied: the box would lose what is chosen in it.
            for (var i = Firms.Count - 1; i >= 0; i--)
                if (!firms.Contains(Firms[i]))
                    Firms.RemoveAt(i);
            for (var i = 0; i < firms.Count; i++)
                if (i == Firms.Count || Firms[i] != firms[i])
                {
                    Firms.Remove(firms[i]);
                    Firms.Insert(i, firms[i]);
                }
            _isSyncing = false;
            if (!firms.Contains(_firm))
                _firm = string.Empty;
            OnPropertyChanged(nameof(Firm));
        }

        /// <summary>Only what is different is touched, so that an open list neither blinks nor jumps.</summary>
        internal static void Sync(ObservableCollection<object> shown, IReadOnlyList<object> wanted)
        {
            static object KeyOf(object item) => item is TaskRow row ? row.Task.Id : ((TaskHeader)item).Part;
            static bool IsSame(object one, object other) => one is TaskRow row && other is TaskRow another ? row.Stamp == another.Stamp : one.Equals(other);
            var keys = wanted.Select(KeyOf).ToHashSet();
            for (var i = shown.Count - 1; i >= 0; i--)
                if (!keys.Contains(KeyOf(shown[i])))
                    shown.RemoveAt(i);
            for (var i = 0; i < wanted.Count; i++)
            {
                var place = i;
                while (place < shown.Count && !KeyOf(shown[place]).Equals(KeyOf(wanted[i])))
                    place++;
                if (place == shown.Count)
                    shown.Insert(i, wanted[i]);
                else if (place != i)
                    shown.Move(place, i);
                if (!IsSame(shown[i], wanted[i]))
                    shown[i] = wanted[i];
            }
        }

        private void Tell()
        {
            foreach (var name in new[] { nameof(DoneText), nameof(Problem), nameof(HasProblem), nameof(IsLoading), nameof(IsEmpty), nameof(HasItems), nameof(EmptyTitle), nameof(EmptyText) })
                OnPropertyChanged(name);
        }

        // ---- What is done with a task ----

        // From the menu and the list it comes as a parameter; from the card on the right it is the chosen one.
        private TaskRow? Of(object? row) => row as TaskRow ?? Chosen;

        // A little later: a menu that is just closing would close the calendar, too.
        private void OpenDays(TaskRow row)
        {
            Chosen = row;
            _undoTimer.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { IsDayPanelOpen = true; });
        }

        private bool _isDayPanelOpen;
        public bool IsDayPanelOpen
        {
            get => _isDayPanelOpen;
            set
            {
                if (!SetProperty(ref _isDayPanelOpen, value) || !value)
                    return;
                _day = Chosen is { } row ? TaskRules.DayOf(row.Task.Due) : null;
                OnPropertyChanged(nameof(Day));
                OnPropertyChanged(nameof(FirstDay));
            }
        }

        /// <summary>The month the calendar opens with.</summary>
        public DateTime FirstDay => _day ?? Today;

        private DateTime? _day;
        /// <summary>The day chosen in the calendar.</summary>
        public DateTime? Day
        {
            get => _day;
            set
            {
                if (!SetProperty(ref _day, value) || value is not { } day || !IsDayPanelOpen)
                    return;
                IsDayPanelOpen = false;
                _ = PutOffAsync(Chosen, day);
            }
        }

        private Task PutOffAsync(object? row, DateTime day) => ChangeAsync(row, _ => new TeamTaskChange(Due: TaskRules.KeyOf(day)));

        private async Task ChangeAsync(object? row, Func<TeamTask, TeamTaskChange> change)
        {
            if (Of(row) is not { } one || !MayWrite() || !_busy.Add(one.Task.Id))
                return;
            try
            {
                await _tasks.ChangeAsync(one.Task.Id, change(one.Task));
            }
            catch (AgencyServerException ex)
            {
                await SayGoneAsync(ex);
            }
            finally
            {
                _busy.Remove(one.Task.Id);
            }
        }

        private async Task DeleteAsync(TaskRow? row)
        {
            if (row is not { CanDelete: true } || !MayWrite() || !_busy.Add(row.Task.Id))
                return;
            try
            {
                _undoKey = await _tasks.DeleteAsync(row.Task.Id);
                HasUndo = _undoKey.Length > 0;
                _undoTimer.Stop();
                _undoTimer.Start();
            }
            catch (AgencyServerException ex)
            {
                await SayGoneAsync(ex);
            }
            finally
            {
                _busy.Remove(row.Task.Id);
            }
        }

        private bool _hasUndo;
        /// <summary>For a few seconds after a task was deleted.</summary>
        public bool HasUndo { get => _hasUndo; private set => SetProperty(ref _hasUndo, value); }

        private void HideUndo()
        {
            _undoTimer.Stop();
            HasUndo = false;
        }

        private async Task UndoAsync()
        {
            HideUndo();
            try
            {
                await _tasks.UndoAsync(_undoKey);
            }
            catch (AgencyServerException ex)
            {
                Say(ex);
            }
        }

        // ---- What is said about the chosen task ----

        // What is being written stays with its task while another one is looked at. Id: made with the first try.
        private readonly Dictionary<string, (string Id, string Text)> _words = [];

        public string Word
        {
            get => Chosen is { } row && _words.TryGetValue(row.Task.Id, out var word) ? word.Text : string.Empty;
            set
            {
                if (Chosen is not { } row || value == Word)
                    return;
                if (string.IsNullOrEmpty(value))
                    _words.Remove(row.Task.Id);
                else
                    _words[row.Task.Id] = (Guid.NewGuid().ToString(), value);
                OnPropertyChanged();
            }
        }

        private bool _isWatched;
        /// <summary>The page is in front of somebody: only then something counts as read.</summary>
        public bool IsWatched
        {
            get => _isWatched;
            set
            {
                if (SetProperty(ref _isWatched, value))
                    ReadTalk();
            }
        }

        private void ReadTalk()
        {
            if (IsWatched && Chosen is { HasFresh: true } row)
                _undoTimer.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { _ = _tasks.ReadTalkAsync(row.Task); }); // the list is just being put together
        }

        private async Task SayAsync()
        {
            if (Chosen is not { CanWrite: true } row || !_words.TryGetValue(row.Task.Id, out var word) || word.Text.Trim() is not { Length: > 0 } text || !MayWrite() || !_busy.Add(row.Task.Id))
                return;
            try
            {
                await _tasks.SayAsync(row.Task.Id, word.Id, text);
                // Something else may have been written while it was on its way.
                if (_words.TryGetValue(row.Task.Id, out var now) && now.Id == word.Id)
                    _words.Remove(row.Task.Id);
                OnPropertyChanged(nameof(Word));
            }
            catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorChanged")
            {
                ToastService.Instance.Warning(ServerWorkspace.Text("TkTalkClosed"));
                await LoadAsync();
            }
            catch (AgencyServerException ex)
            {
                await SayGoneAsync(ex);
            }
            finally
            {
                _busy.Remove(row.Task.Id);
            }
        }

        private async Task UnsayAsync(TaskSaid? said)
        {
            if (said is not { CanDelete: true } || Chosen is not { } row || !MayWrite() || !_busy.Add(row.Task.Id))
                return;
            try
            {
                await _tasks.UnsayAsync(row.Task.Id, said.Line.N);
            }
            catch (AgencyServerException ex)
            {
                await SayGoneAsync(ex);
            }
            finally
            {
                _busy.Remove(row.Task.Id);
            }
        }

        private static bool MayWrite() => PolicyService.EnsureWriteAllowed(ServerWorkspace.Text("BtnTasks"));

        private static void Say(AgencyServerException ex) => ToastService.Instance.Warning(ServerWorkspace.Text(ex.MessageKey));

        private async Task SayGoneAsync(AgencyServerException ex)
        {
            if (ex.MessageKey != "ServerErrorNotFound")
            {
                Say(ex);
                return;
            }
            ToastService.Instance.Warning(ServerWorkspace.Text("TkGone"));
            await LoadAsync();
        }

        internal static string TextOf(TaskRow row) => string.Join('\n', new[] { row.Text, string.Join(", ", new[] { row.Task.Person, row.Task.Firm }.Where(text => text.Length > 0)), row.Task.Due.Length > 0 ? row.DateText : string.Empty }.Where(line => line.Length > 0));

        private static void Copy(TaskRow? row)
        {
            if (row != null)
                Copy(TextOf(row));
        }

        private static void Copy(string text)
        {
            try
            {
                Clipboard.SetDataObject(text, true);
                ToastService.Instance.Success(ServerWorkspace.Text("TkCopied"));
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                ToastService.Instance.Warning(ServerWorkspace.Text("ErrorsNotCopied")); // another program holds the clipboard
            }
        }

        // Only opens WhatsApp with the text; the person chooses there whom to send it and presses the button.
        private static void SendWhatsApp(TaskRow? row)
        {
            if (row == null)
                return;
            try
            {
                using (Process.Start(new ProcessStartInfo("https://wa.me/?text=" + Uri.EscapeDataString(TextOf(row))) { UseShellExecute = true })) { }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                LoggingService.LogWarning("TasksViewModel.SendWhatsApp", ex.Message);
            }
        }

        // ---- To somebody else ----

        private TaskPeople? _handOver;
        private TaskRow? _handedOver;
        public TaskPeople? HandOver
        {
            get => _handOver;
            private set
            {
                if (SetProperty(ref _handOver, value))
                    OnPropertyChanged(nameof(IsHandOverOpen));
            }
        }
        public bool IsHandOverOpen => HandOver != null;

        private void OpenHandOver(TaskRow? row)
        {
            if (row == null || _tasks.Book is not { } book)
                return;
            _handedOver = row;
            HandOver = new TaskPeople(book, row.Task.Firm, row.Task.ForAll, row.Task.People);
        }

        private async Task HandOverAsync()
        {
            if (HandOver is not { } people || _handedOver is not { } row)
                return;
            HandOver = null;
            await ChangeAsync(row, _ => new TeamTaskChange(ForAll: people.ForAll, People: people.Chosen));
        }

        // ---- A mistake in the text ----

        private (string Id, string Was) _corrected;
        private string? _correction;
        /// <summary>The text while it is being corrected; null: the window is closed.</summary>
        public string? Correction
        {
            get => _correction;
            set
            {
                if (!SetProperty(ref _correction, value))
                    return;
                CorrectionProblem = string.Empty;
                OnPropertyChanged(nameof(IsCorrecting));
                OnPropertyChanged(nameof(CanSaveCorrection));
            }
        }
        public bool IsCorrecting => Correction != null;
        public bool CanSaveCorrection => Correction?.Trim() is { Length: > 0 } text && text != _corrected.Was;

        private string _correctionProblem = string.Empty;
        public string CorrectionProblem { get => _correctionProblem; private set { if (SetProperty(ref _correctionProblem, value)) OnPropertyChanged(nameof(HasCorrectionProblem)); } }
        public bool HasCorrectionProblem => CorrectionProblem.Length > 0;

        private void OpenCorrection(TaskRow? row)
        {
            if (row is not { CanCorrect: true } || !MayWrite())
                return;
            _corrected = (row.Task.Id, row.Text);
            Correction = row.Text;
        }

        // The window stays open until the server has the text, so that nothing written is lost.
        private async Task CorrectAsync()
        {
            var (id, was) = _corrected;
            if (!CanSaveCorrection || Correction is not { } written || !_busy.Add(id))
                return;
            try
            {
                await _tasks.ChangeAsync(id, new TeamTaskChange(Text: written.Trim(), TextWas: was));
                if (_corrected.Id == id && Correction == written)
                    Correction = null;
            }
            catch (AgencyServerException ex)
            {
                if (ex.MessageKey is "ServerErrorChanged" or "ServerErrorNotFound")
                    await LoadAsync();
                if (_corrected.Id != id || Correction == null)
                    return;
                var now = _tasks.Book?.Tasks.FirstOrDefault(task => task.Id == id);
                CorrectionProblem = ex.MessageKey == "ServerErrorNotFound" ? ServerWorkspace.Text("TkGone")
                    : ex.MessageKey != "ServerErrorChanged" ? ServerWorkspace.Text(ex.MessageKey)
                    : now is not { DoneAt: null } ? ServerWorkspace.Text("TkCorrectClosed") : string.Format(ServerWorkspace.Text("TkCorrectChangedFmt"), now.Text);
                if (now != null && ex.MessageKey == "ServerErrorChanged")
                    _corrected = (id, now.Text); // whoever saves once more has seen it
            }
            finally
            {
                _busy.Remove(id);
            }
        }

        // ---- A new one ----

        private NewTaskViewModel? _new;
        public NewTaskViewModel? New
        {
            get => _new;
            private set
            {
                if (SetProperty(ref _new, value))
                    OnPropertyChanged(nameof(IsNewOpen));
            }
        }
        public bool IsNewOpen => New != null;

        private void OpenNew()
        {
            if (_tasks.Book is { } book && MayWrite())
                New = new NewTaskViewModel(_tasks, book, Firm, _readWorkers, () => New = null);
        }

        public void Cleanup()
        {
            _tasks.Changed -= OnChanged;
            _undoTimer.Stop();
        }
    }
}
