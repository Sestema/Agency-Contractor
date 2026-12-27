using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>Somebody who works in a firm, for a task about them.</summary>
    public sealed record TaskWorker(string Firm, string Id, string Name)
    {
        /// <summary>Firms: as the server calls them.</summary>
        internal static List<TaskWorker> Read(IReadOnlyList<string> firms, CompanyService companies, EmployeeService employees)
        {
            var workers = new List<TaskWorker>();
            foreach (var company in companies.Companies.ToList().Where(PolicyService.CanAccessCompany))
                if (firms.FirstOrDefault(name => TaskRules.SameFirm(name, company.Name)) is { } firm)
                    workers.AddRange(employees.GetEmployeesForFirm(company.Name).Where(person => person.UniqueId.Length > 0)
                        .Select(person => new TaskWorker(firm, person.UniqueId, $"{person.LastName} {person.FirstName}".Trim())));
            return workers;
        }
    }

    /// <summary>A round icon in "Кому". Id 0: everybody.</summary>
    public sealed class TaskMate(int id, string name, string icon) : ViewModelBase
    {
        public int Id => id;
        public string Name => name;
        public string Icon => icon;
        public bool IsAll => id == 0;

        private bool _isChosen, _isOpen = true;
        public bool IsChosen { get => _isChosen; set => SetProperty(ref _isChosen, value); }
        /// <summary>False for who does not see the firm of the task.</summary>
        public bool IsFree { get => _isOpen; set => SetProperty(ref _isOpen, value); }
    }

    /// <summary>For whom a task is: for everybody or for some. It is always for somebody.</summary>
    public sealed class TaskPeople : ViewModelBase
    {
        private readonly TaskBook _book;

        public TaskPeople(TaskBook book, string firm, bool forAll, IReadOnlyCollection<int> chosen)
        {
            _book = book;
            Mates = [new TaskMate(0, ServerWorkspace.Text("TkEverybody"), string.Empty), .. book.People.Select(person => new TaskMate(person.Id, TaskRow.NameOf(person), person.Icon))];
            foreach (var mate in Mates)
                mate.IsChosen = mate.IsAll ? forAll : !forAll && chosen.Contains(mate.Id);
            ToggleCommand = new RelayCommand(mate => Toggle((TaskMate)mate!));
            SetFirm(firm);
        }

        public IReadOnlyList<TaskMate> Mates { get; }
        public ICommand ToggleCommand { get; }
        public bool ForAll => Mates[0].IsChosen;
        public List<int> Chosen => ForAll ? [] : [.. Mates.Where(mate => mate.IsChosen).Select(mate => mate.Id)];

        /// <summary>"собі", "2 людям", "усім", or the name.</summary>
        public string Summary => ForAll ? ServerWorkspace.Text("TkToAll") : Chosen is [var only]
            ? only == _book.Me ? ServerWorkspace.Text("TkToMyself") : Mates.First(mate => mate.Id == only).Name
            : string.Format(ServerWorkspace.Text("TkToManyFmt"), Chosen.Count);

        /// <summary>Who does not see the firm cannot get the task.</summary>
        public void SetFirm(string firm)
        {
            foreach (var mate in Mates.Skip(1))
            {
                mate.IsFree = TaskRules.MayGet(_book.People.First(person => person.Id == mate.Id), firm);
                mate.IsChosen &= mate.IsFree;
            }
            KeepSomebody();
        }

        private void Toggle(TaskMate mate)
        {
            if (!mate.IsFree)
                return;
            if (mate.IsAll)
            {
                foreach (var one in Mates.Skip(1))
                    one.IsChosen = false;
                mate.IsChosen = !mate.IsChosen;
            }
            else
            {
                Mates[0].IsChosen = false;
                mate.IsChosen = !mate.IsChosen;
                if (!Mates.Any(one => one.IsChosen))
                    mate.IsChosen = true; // the last one stays
            }
            KeepSomebody();
        }

        private void KeepSomebody()
        {
            if (!Mates.Any(mate => mate.IsChosen))
                (Mates.FirstOrDefault(mate => mate.Id == _book.Me) ?? Mates[0]).IsChosen = true;
            OnPropertyChanged(nameof(Summary));
        }
    }

    /// <summary>A line of the list to choose from. Without a firm it is only a header.</summary>
    public sealed record TaskChoice(string Title, string Note = "", string Firm = "", string WorkerId = "")
    {
        public bool IsHeader => Firm.Length == 0;
        public bool IsWorker => WorkerId.Length > 0;
        public bool IsFirm => !IsHeader && !IsWorker;
        public bool HasNote => Note.Length > 0;
    }

    /// <summary>The window "Нове завдання": the text, then a firm and a person when wanted, then for whom.</summary>
    public sealed class NewTaskViewModel : ViewModelBase
    {
        private const int MostWorkers = 30;
        private readonly ServerTasksService _tasks;
        private readonly TaskBook _book;
        private readonly Action _close;
        private readonly Task<List<TaskWorker>> _reading;
        private List<TaskWorker>? _workers;
        // Made once, so that a second try after a lost answer does not add a second task.
        private string _id = Guid.NewGuid().ToString();
        private string _workerId = string.Empty;
        private bool _isSaving;

        internal NewTaskViewModel(ServerTasksService tasks, TaskBook book, string firm, Func<IReadOnlyList<string>, List<TaskWorker>> readWorkers, Action close)
        {
            (_tasks, _book, _close, _firm) = (tasks, book, close, firm);
            People = new TaskPeople(book, firm, false, [book.Me]);
            CloseCommand = new RelayCommand(_ => _close());
            AddCommand = new AsyncRelayCommand(_ => AddAsync(), _ => CanAdd);
            OpenFirmsCommand = new RelayCommand(_ => Open(false));
            OpenWorkersCommand = new RelayCommand(_ => Open(true));
            ChooseCommand = new RelayCommand(choice => Choose(choice as TaskChoice));
            RemoveFirmCommand = new RelayCommand(_ => SetFirm(string.Empty));
            RemoveWorkerCommand = new RelayCommand(_ => SetFirm(Firm));
            _reading = Task.Run(() => readWorkers(book.Firms));
            _ = WaitForWorkersAsync();
        }

        public ICommand CloseCommand { get; }
        public ICommand AddCommand { get; }
        public ICommand OpenFirmsCommand { get; }
        public ICommand OpenWorkersCommand { get; }
        public ICommand ChooseCommand { get; }
        public ICommand RemoveFirmCommand { get; }
        public ICommand RemoveWorkerCommand { get; }
        public TaskPeople People { get; }

        private string _text = string.Empty;
        public string Text
        {
            get => _text;
            set
            {
                if (!SetProperty(ref _text, value ?? string.Empty))
                    return;
                OnPropertyChanged(nameof(CanAdd));
                CommandManager.InvalidateRequerySuggested();
            }
        }

        public bool CanAdd => !_isSaving && Text.Trim().Length > 0;

        private string _firm;
        public string Firm => _firm;
        public bool HasFirm => Firm.Length > 0;
        public bool CanHaveFirm => _book.Firms.Count > 0;
        public string Worker { get; private set; } = string.Empty;
        public bool HasWorker => Worker.Length > 0;
        public bool CanAddWorker => HasFirm && !HasWorker;
        public string Problem { get; private set; } = string.Empty;

        // ---- The list of firms and people ----

        private bool _isWorkers;
        public ObservableCollection<TaskChoice> Choices { get; } = [];

        private bool _isChoicePanelOpen;
        public bool IsChoicePanelOpen { get => _isChoicePanelOpen; set => SetProperty(ref _isChoicePanelOpen, value); }

        private string _choiceSearch = string.Empty;
        public string ChoiceSearch { get => _choiceSearch; set { if (SetProperty(ref _choiceSearch, value ?? string.Empty)) ShowChoices(); } }
        public string ChoiceHint => ServerWorkspace.Text(_isWorkers ? "TkSurname" : "TkFirmOrSurname");
        public string ChoiceNote { get; private set; } = string.Empty;

        private void Open(bool workers)
        {
            (_isWorkers, _choiceSearch) = (workers, string.Empty);
            OnPropertyChanged(nameof(ChoiceSearch));
            OnPropertyChanged(nameof(ChoiceHint));
            ShowChoices();
            IsChoicePanelOpen = true;
        }

        private async Task WaitForWorkersAsync()
        {
            try
            {
                _workers = await _reading;
            }
            catch (Exception ex) // without the people a task can still be written
            {
                LoggingService.LogWarning("NewTaskViewModel.Workers", ex.GetType().Name);
                _workers = [];
            }
            ShowChoices();
        }

        private void ShowChoices()
        {
            var search = ChoiceSearch.Trim();
            var choices = _isWorkers ? WorkersOf(Firm, search) : search.Length == 0 ? AllFirms() : Found(search);
            Choices.Clear();
            foreach (var choice in choices)
                Choices.Add(choice);
            ChoiceNote = Choices.Count > 0 || _isWorkers && _workers == null ? string.Empty : ServerWorkspace.Text(_isWorkers && search.Length == 0 ? "TkNobodyThere" : "TkNothingFound");
            OnPropertyChanged(nameof(ChoiceNote));
        }

        private IEnumerable<TaskChoice> AllFirms()
        {
            var last = TaskRules.LastFirms(_book);
            // With a few firms the same ones twice only get in the way.
            if (last.Count > 0 && _book.Firms.Count > 6)
                foreach (var choice in last.Select(FirmOf).Prepend(new TaskChoice(ServerWorkspace.Text("TkLast"))))
                    yield return choice;
            yield return new TaskChoice(string.Format(ServerWorkspace.Text("TkAllFirmsFmt"), _book.Firms.Count));
            foreach (var firm in _book.Firms.Order(StringComparer.CurrentCultureIgnoreCase))
                yield return FirmOf(firm);
        }

        private IEnumerable<TaskChoice> Found(string search)
        {
            var firms = _book.Firms.Where(firm => TaskRules.Has(firm, search)).Order(StringComparer.CurrentCultureIgnoreCase).Select(FirmOf).ToList();
            var workers = (_workers ?? []).Where(worker => TaskRules.Begins(worker.Name, search)).OrderBy(worker => worker.Name, StringComparer.CurrentCultureIgnoreCase).Take(MostWorkers).ToList();
            return [.. firms.Count == 0 ? firms : firms.Prepend(new TaskChoice(ServerWorkspace.Text("TkFirms"))),
                .. workers.Count == 0 ? [] : workers.Select(worker => new TaskChoice(worker.Name, worker.Firm, worker.Firm, worker.Id)).Prepend(new TaskChoice(ServerWorkspace.Text("TkWorkers")))];
        }

        private IEnumerable<TaskChoice> WorkersOf(string firm, string search) => (_workers ?? [])
            .Where(worker => TaskRules.SameFirm(worker.Firm, firm) && TaskRules.Begins(worker.Name, search)).OrderBy(worker => worker.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(worker => new TaskChoice(worker.Name, string.Empty, worker.Firm, worker.Id));

        private static TaskChoice FirmOf(string firm) => new(firm, string.Empty, firm);

        private void Choose(TaskChoice? choice)
        {
            if (choice is not { IsHeader: false })
                return;
            IsChoicePanelOpen = false;
            SetFirm(choice.Firm, choice.WorkerId, choice.IsWorker ? choice.Title : string.Empty);
        }

        private void SetFirm(string firm, string workerId = "", string worker = "")
        {
            (_firm, _workerId, Worker) = (firm, workerId, worker);
            People.SetFirm(firm);
            foreach (var name in new[] { nameof(Firm), nameof(HasFirm), nameof(Worker), nameof(HasWorker), nameof(CanAddWorker) })
                OnPropertyChanged(name);
        }

        // ---- Saving ----

        internal async Task AddAsync()
        {
            if (!CanAdd)
                return;
            SetSaving(true, string.Empty);
            try
            {
                await _tasks.AddAsync(new NewTeamTask(_id, Text.Trim(), Firm, _workerId, People.ForAll, People.Chosen));
                _close();
            }
            catch (AgencyServerException ex)
            {
                // It was added the first time already, only the answer was lost, and the text is another one now.
                if (ex.MessageKey == "ServerErrorExists")
                    _id = Guid.NewGuid().ToString();
                SetSaving(false, ServerWorkspace.Text(ex.MessageKey switch
                {
                    "ServerErrorExists" => "TkExists",
                    "ServerErrorNotFound" => "TkFirmGone",
                    "ServerErrorNoSpace" => "TkTooMany",
                    "ServerErrorBadName" => "TkNotAdded",
                    _ => ex.MessageKey,
                }));
            }
        }

        private void SetSaving(bool isSaving, string problem)
        {
            (_isSaving, Problem) = (isSaving, problem);
            OnPropertyChanged(nameof(Problem));
            OnPropertyChanged(nameof(CanAdd));
            CommandManager.InvalidateRequerySuggested();
        }
    }
}
