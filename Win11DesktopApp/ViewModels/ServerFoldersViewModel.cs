using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    public sealed record ServerFolderLine(string Id, string Name, string Details, bool IsOpen, string Linked = "", int Backups = 0)
    {
        public bool IsLinked => Linked.Length > 0;
        public bool IsNotLinked => !IsLinked;
        public bool IsClosed => !IsOpen;
    }

    /// <summary>
    /// Settings → Servers: the folders of the server. Each has its own firms, people, salaries and documents. What is
    /// cleared or deleted waits 30 days in the trash of the server.
    /// </summary>
    public sealed class ServerFoldersViewModel : ViewModelBase
    {
        private readonly AppSettingsService _settingsService;
        private readonly WorkspaceSwitchService _switchService;
        private readonly Func<ServerFolderDialogViewModel, bool> _show;
        private readonly Func<string?, string?> _pick;
        private readonly ServerFolderLinks _links;
        private string _status = string.Empty;
        private bool _isStatusError;
        private bool _isBusy;

        public ServerFoldersViewModel(AppSettingsService settingsService, WorkspaceSwitchService switchService, Func<ServerFolderDialogViewModel, bool>? show = null, Func<string?, string?>? pick = null)
        {
            _settingsService = settingsService;
            _switchService = switchService;
            _show = show ?? (dialog => new Views.ServerFolderWindow(dialog) { Owner = Application.Current?.Windows.OfType<Views.ServerBackupsWindow>().FirstOrDefault() ?? Application.Current?.MainWindow }.ShowDialog() == true);
            _pick = pick ?? (first => _switchService.TryPickFolder(first, out var folder) ? folder : null);
            _links = new ServerFolderLinks(settingsService);
            Backups = new ServerBackupsViewModel(_show, ReopenAsync,
                pickPlace: () => _pick(null),
                copy: (session, place, progress, cancel) => new ServerFolderCopy(session, _settingsService).MakeAsync(place, progress, cancel));
            LinkCommand = new AsyncRelayCommand(line => LinkAsync((ServerFolderLine)line!), _ => !IsBusy);
            UnlinkCommand = new RelayCommand(line => Unlink((ServerFolderLine)line!), _ => !IsBusy);
            CreateCommand = new RelayCommand(_ => Create(), _ => !IsBusy);
            OpenCommand = new AsyncRelayCommand(line => OpenAsync((ServerFolderLine)line!), _ => !IsBusy);
            RenameCommand = new RelayCommand(line => Rename((ServerFolderLine)line!), _ => !IsBusy);
            ClearCommand = new AsyncRelayCommand(line => ClearAsync((ServerFolderLine)line!), _ => !IsBusy);
            DeleteCommand = new RelayCommand(line => Delete((ServerFolderLine)line!), _ => !IsBusy);
            RestoreCommand = new AsyncRelayCommand(line => RestoreAsync((ServerFolderLine)line!), _ => !IsBusy);
            PurgeCommand = new RelayCommand(line => Purge((ServerFolderLine)line!), _ => !IsBusy);
            Fill();
        }

        public ICommand CreateCommand { get; }
        /// <summary>The user chooses the folder of this PC for a folder of the server.</summary>
        public ICommand LinkCommand { get; }
        public ICommand UnlinkCommand { get; }
        public ICommand OpenCommand { get; }
        public ICommand RenameCommand { get; }
        public ICommand ClearCommand { get; }
        public ICommand DeleteCommand { get; }
        public ICommand RestoreCommand { get; }
        public ICommand PurgeCommand { get; }

        public ServerBackupsViewModel Backups { get; }
        public ObservableCollection<ServerFolderLine> Folders { get; } = [];
        public ObservableCollection<ServerFolderLine> Trash { get; } = [];
        public bool HasTrash => Trash.Count > 0;

        /// <summary>False with an older server that has only one folder.</summary>
        public bool IsAvailable => ServerWorkspace.Current is { HasFolders: true };

        public string Status { get => _status; private set => SetProperty(ref _status, value); }
        public bool IsStatusError { get => _isStatusError; private set => SetProperty(ref _isStatusError, value); }
        public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }

        public async Task RefreshAsync()
        {
            if (ServerWorkspace.Current is not { HasFolders: true } session)
                return;
            try
            {
                await session.RefreshFoldersAsync();
                Fill();
                await Backups.RefreshAsync();
            }
            catch (AgencyServerException ex)
            {
                SetStatus(Res(ex.MessageKey), true);
            }
        }

        internal void Fill()
        {
            Folders.Clear();
            Trash.Clear();
            if (ServerWorkspace.Current is { } session)
            {
                foreach (var folder in session.Folders)
                    Folders.Add(new ServerFolderLine(folder.Id, folder.Name, DetailsOf(folder), folder.Id == session.FolderId, _links.Of(folder.Id)));
                foreach (var folder in session.TrashedFolders)
                    Trash.Add(new ServerFolderLine(folder.Id, folder.Name,
                        WorkspaceSwitchService.FolderDetails(folder.Firms, folder.People) + " · "
                            + string.Format(Res("ServerFolderUntilFmt"), folder.DeletedAt.ToLocalTime(), folder.UntilAt.ToLocalTime())
                            + (folder.BeforeRestore ? " · " + Res("ServerFolderBeforeRestore") : string.Empty), false, Backups: folder.Backups));
            }
            OnPropertyChanged(nameof(HasTrash));
        }

        private static string DetailsOf(ServerFolder folder)
        {
            if (ServerWorkspace.Person != null)
                return string.Empty; // the server does not count for a person what is closed to them
            var details = WorkspaceSwitchService.FolderDetails(folder.Firms, folder.People);
            return folder.Users is { Count: > 0 } users ? details + " · " + string.Format(Res("ServerFolderUsersFmt"), string.Join(", ", users)) : details;
        }

        private static AgencyServerClient Client => (ServerWorkspace.Current ?? throw new AgencyServerException("ServerErrorNoConnection")).Client;

        private void Create() =>
            Ask(ServerFolderDialogKind.Create, string.Empty, (name, _) => Client.CreateFolderAsync(name), "ServerFolderCreatedFmt");

        private void Rename(ServerFolderLine line)
        {
            if (Ask(ServerFolderDialogKind.Rename, line.Name, (name, _) => Client.RenameFolderAsync(line.Id, name), "ServerFolderRenamedFmt") is not { } dialog || !line.IsOpen)
                return;
            _settingsService.Settings.ServerFolderName = dialog.Name.Trim();
            _settingsService.SaveSettings();
        }

        private void Delete(ServerFolderLine line)
        {
            if (line.IsOpen)
                SetStatus(Res("ServerFolderDeleteOpen"), true);
            else
                Ask(ServerFolderDialogKind.Delete, line.Name, (name, password) => Client.DeleteFolderAsync(line.Id, name, password), "ServerFolderDeletedFmt");
        }

        private void Purge(ServerFolderLine line)
        {
            ServerFolderDialogViewModel? dialog = null;
            dialog = new ServerFolderDialogViewModel(ServerFolderDialogKind.Purge, line.Name,
                (name, password) => Client.PurgeFolderAsync(line.Id, name, password, dialog!.WithBackups), backups: line.Backups);
            Ask(dialog, "ServerFolderPurgedFmt");
        }

        private async Task ClearAsync(ServerFolderLine line)
        {
            if (Ask(ServerFolderDialogKind.Clear, line.Name, (name, password) => Client.ClearFolderAsync(line.Id, name, password), "ServerFolderClearedFmt") is not { } dialog)
                return;
            MoveLink(line.Id, dialog.ResultId);
            Fill();
            if (line.IsOpen)
                await ReopenAsync(dialog.ResultId);
        }

        /// <summary>The same folder of the server, only with a new number.</summary>
        private void MoveLink(string id, string newId)
        {
            if (newId.Length == 0 || _links.Of(id) is not { Length: > 0 } linked)
                return;
            _links.Remove(id);
            _links.Set(newId, linked);
        }

        /// <summary>This program still has the old data in memory. It cannot write it any more: the folder has a new number.</summary>
        private async Task ReopenAsync(string newId)
        {
            if (ServerWorkspace.Current is { } session)
            {
                MoveLink(session.FolderId, newId);
                session.Leave();
            }
            _settingsService.MoveToServerFolder(newId);
            await _settingsService.SaveSettingsImmediate();
            if (!_switchService.TryRestartApplication(out var error))
                SetStatus(error, true);
        }

        internal async Task LinkAsync(ServerFolderLine line)
        {
            if (ServerWorkspace.Current is not { } session || _pick(line.IsLinked ? line.Linked : null) is not { } picked)
                return;
            var folder = AppSettingsService.NormalizeWorkspacePath(picked);
            if (_links.OtherOwner(folder, line.Id, session) is { } other)
            {
                SetStatus(string.Format(Res("ServerFolderLinkTakenFmt"), TransferFolderChoice.NameOf(folder), other.Name), true);
                return;
            }
            IsBusy = true;
            SetStatus(Res("TransferStepFolders"), false);
            try
            {
                var server = await TransferServerSide.ReadAsync(session, folderId: line.IsOpen ? null : line.Id);
                var check = await Task.Run(() => DataTransferFolder.CheckLink(folder, server));
                if (!check.IsAllowed)
                {
                    SetStatus(TransferFolderChoice.Explain(check, folder, line.Name), true);
                    return;
                }
                _links.Set(line.Id, folder);
                Fill();
                SetStatus(string.Format(Res("ServerFolderLinkedFmt"), line.Name, folder), false);
            }
            catch (AgencyServerException ex)
            {
                SetStatus(Res(ex.MessageKey), true);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void Unlink(ServerFolderLine line)
        {
            _links.Remove(line.Id);
            Fill();
            SetStatus(string.Format(Res("ServerFolderUnlinkedFmt"), line.Name), false);
        }

        private async Task OpenAsync(ServerFolderLine line)
        {
            if (line.IsOpen || AppMessageBox.Show(string.Format(Res("ServerFolderOpenFmt"), line.Name), Res("ServerFoldersTitle"),
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            IsBusy = true;
            try
            {
                var result = await _switchService.PrepareSwitchAsync(ServerWorkspace.PathOfFolder(line.Id));
                if (!result.Success)
                    SetStatus(result.Message, true);
                else if (!_switchService.TryRestartApplication(out var error))
                    SetStatus(error, true);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task RestoreAsync(ServerFolderLine line)
        {
            IsBusy = true;
            try
            {
                var id = await Client.RestoreFolderAsync(line.Id);
                await RefreshAsync();
                SetStatus(string.Format(Res("ServerFolderRestoredFmt"), Folders.FirstOrDefault(folder => folder.Id == id)?.Name ?? line.Name), false);
            }
            catch (AgencyServerException ex)
            {
                SetStatus(Res(ex.MessageKey), true);
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>Null when it was cancelled.</summary>
        private ServerFolderDialogViewModel? Ask(ServerFolderDialogKind kind, string name, Func<string, string, Task<string>> action, string doneKey) =>
            Ask(new ServerFolderDialogViewModel(kind, name, action), doneKey);

        private ServerFolderDialogViewModel? Ask(ServerFolderDialogViewModel dialog, string doneKey)
        {
            SetStatus(string.Empty, false);
            if (!_show(dialog))
                return null;
            SetStatus(string.Format(Res(doneKey), dialog.Name.Trim()), false);
            _ = RefreshAsync();
            return dialog;
        }

        private void SetStatus(string text, bool isError)
        {
            IsStatusError = isError;
            Status = text;
        }
    }

    public enum ServerFolderDialogKind { Create, Rename, Clear, Delete, Purge, RestoreBackup }

    /// <summary>One small window: a name for a new or renamed folder, or the name and the password before data is taken away.</summary>
    public sealed class ServerFolderDialogViewModel : ViewModelBase
    {
        public const int MaxName = 60; // the server checks the same

        private readonly ServerFolderDialogKind _kind;
        private readonly string _oldName;
        private readonly Func<string, string, Task<string>> _action;
        private string _name;
        private string _password = string.Empty;
        private string _error = string.Empty;
        private bool _isBusy;
        private readonly string? _hint;

        /// <param name="action">Gets the name and the password, gives the number of the folder.</param>
        /// <param name="hint">Instead of the usual text.</param>
        /// <param name="backups">How many copies would stay without their folder.</param>
        public ServerFolderDialogViewModel(ServerFolderDialogKind kind, string folderName, Func<string, string, Task<string>> action, string? hint = null, int backups = 0)
        {
            _hint = hint;
            Backups = backups;
            _kind = kind;
            _oldName = folderName;
            _action = action;
            _name = kind == ServerFolderDialogKind.Rename ? folderName : string.Empty;
            SaveCommand = new AsyncRelayCommand(_ => SaveAsync(), _ => CanSave);
        }

        public ICommand SaveCommand { get; }
        public event Action? Finished;

        public string Title => string.Format(Res($"ServerFolder{_kind}Title"), _oldName);
        public string Hint => _hint ?? Res($"ServerFolder{_kind}Hint");
        public string ActionText => Res($"ServerFolder{_kind}Action");
        public bool IsDanger => _kind is ServerFolderDialogKind.Clear or ServerFolderDialogKind.Delete or ServerFolderDialogKind.Purge || !NeedsName;
        /// <summary>The copy was chosen from the list of the open folder, so the password is enough.</summary>
        public bool NeedsName => _kind != ServerFolderDialogKind.RestoreBackup;
        /// <summary>The window waits for the end: it brings the new number of the folder.</summary>
        public bool MustWait => IsBusy && !NeedsName;
        private int Backups { get; }
        public bool AsksBackups => Backups > 0;
        public string BackupsText => string.Format(Res("ServerFolderPurgeBackupsFmt"), Backups);
        public bool WithBackups { get; set; }
        public string NameLabel => IsDanger ? string.Format(Res("ServerFolderTypeNameFmt"), _oldName) : Res("ServerFolderNameLabel");

        public string Name { get => _name; set => SetProperty(ref _name, value ?? string.Empty); }
        public string Password { get => _password; set => SetProperty(ref _password, value ?? string.Empty); }
        public string Error { get => _error; private set => SetProperty(ref _error, value); }
        public bool IsBusy { get => _isBusy; private set { if (SetProperty(ref _isBusy, value)) OnPropertyChanged(nameof(MustWait)); } }

        public string ResultId { get; private set; } = string.Empty;

        internal bool CanSave => !IsBusy && (IsDanger
            ? (!NeedsName || string.Equals(Name.Trim(), _oldName, StringComparison.OrdinalIgnoreCase)) && Password.Length > 0
            : Name.Trim().Length > 0 && Name.Trim() != _oldName);

        internal async Task SaveAsync()
        {
            IsBusy = true;
            Error = string.Empty;
            try
            {
                ResultId = await _action(Name.Trim(), Password);
                Finished?.Invoke();
            }
            catch (AgencyServerException ex)
            {
                Error = ex.People.Count > 0 ? string.Format(Res(ex.MessageKey), string.Join(", ", ex.People)) : Res(ex.MessageKey);
            }
            finally
            {
                IsBusy = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }
}
