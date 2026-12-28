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
    /// <summary>A line of the list.</summary>
    public sealed class ServerAccountRow(ServerAccount account, bool isHere = false) : ViewModelBase
    {
        private bool _isOpening;

        internal ServerAccount Account { get; } = account;
        public string Who => Account.Name.Length > 0 ? Account.Name : Account.Login;
        public string Icon => Account.Icon;
        public string Color => Account.Color;
        public string Place => Account.Title.Length > 0 ? $"{Account.Title} · {Account.Host}" : Account.Host;
        /// <summary>For the settings: the person with the own name of the account, and below where it is.</summary>
        public string Heading => Account.Title.Length > 0 ? $"{Who} · {Account.Title}" : Who;
        public string Details => Account.Name.Length > 0 ? $"{Account.Host} · {Account.Login}" : Account.Host;
        /// <summary>The program works with this one now.</summary>
        public bool IsHere { get; } = isHere;
        public bool NeedsPassword => Account.EncryptedPassword.Length == 0;
        public bool IsOpening { get => _isOpening; internal set => SetProperty(ref _isOpening, value); }
    }

    public sealed class ServerAccountColor(string color) : ViewModelBase
    {
        private bool _isChosen;
        public string Color { get; } = color;
        public bool IsChosen { get => _isChosen; internal set => SetProperty(ref _isChosen, value); }
    }

    public enum ServerAccountsPage { List, SignIn, Edit, NewFolder }

    public enum ServerAccountsChoice { None, Account, Folder, NoData }

    /// <summary>
    /// The start of the program with the server: which account opens. Also adds, renames and forgets them.
    /// With a problem of the folder it is the window «Could not connect»: an account, another folder or no data at all.
    /// </summary>
    public sealed class ServerAccountsViewModel : ViewModelBase
    {
        private readonly AppSettingsService _settingsService;
        private readonly Func<Uri, AgencyServerClient> _createClient;
        private readonly ServerAccountRow? _opensAtOnce;
        private readonly bool _isRunning;
        private readonly Func<string, string?> _pickFolder;
        private readonly Func<DataFolderCheck, bool> _confirmsNewDatabase;
        private DataFolderCheck? _problem;
        private ServerAccountRow? _failed;
        private string _newFolder = string.Empty;
        private ServerAccountsPage _page;
        private ServerAccount? _account;
        private string _title = string.Empty;
        private string _address = string.Empty;
        private string _login = string.Empty;
        private string _password = string.Empty;
        private string _error = string.Empty;
        private bool _remembers = true;
        private bool _isBusy;

        /// <param name="isRestart">The program has just restarted itself: the same account goes on.</param>
        /// <param name="accountId">Chosen in the settings before the restart: this one opens instead.</param>
        /// <param name="problem">Why the folder does not open. Null: the ordinary choice of an account.</param>
        /// <param name="isRunning">The program is open already: the choice takes effect with a restart, so the settings of this run stay.</param>
        public ServerAccountsViewModel(AppSettingsService settingsService, bool isRestart = false, string accountId = "", Func<Uri, AgencyServerClient>? createClient = null,
            DataFolderCheck? problem = null, bool isRunning = false, Func<string, string?>? pickFolder = null, Func<DataFolderCheck, bool>? confirmsNewDatabase = null)
        {
            _settingsService = settingsService;
            _problem = problem;
            _isRunning = isRunning;
            _pickFolder = pickFolder ?? PickFolder;
            _confirmsNewDatabase = confirmsNewDatabase ?? DataFolder.AskToCreate;
            _createClient = createClient ?? (address => new AgencyServerClient(address));
            Colors = [.. ServerAccounts.Colors.Select(color => new ServerAccountColor(color))];

            OpenCommand = new AsyncRelayCommand(row => OpenAsync((ServerAccountRow)row!), _ => !IsBusy);
            AddCommand = new RelayCommand(_ => ShowSignIn(null), _ => !IsBusy);
            EditCommand = new RelayCommand(row => ShowEdit(((ServerAccountRow)row!).Account), _ => !IsBusy);
            BackCommand = new RelayCommand(_ => ShowList(), _ => !IsBusy);
            ContinueCommand = new AsyncRelayCommand(_ => ContinueAsync(), _ => !IsBusy && (!IsNew || Address.Trim().Length > 0) && Login.Trim().Length > 0 && Password.Length > 0);
            ChooseColorCommand = new RelayCommand(color => Choose((ServerAccountColor)color!));
            SaveCommand = new RelayCommand(_ => SaveEdited());
            ForgetCommand = new RelayCommand(_ =>
            {
                if (AppMessageBox.Show(Res("AccountsForgetConfirm"), Res("AccountsForget"), MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    Forget();
            });
            UseFolderCommand = new RelayCommand(_ => Finish(ServerAccountsChoice.Folder), _ => !IsBusy);
            RetryAccountCommand = new AsyncRelayCommand(_ => _failed is { } row ? OpenAsync(row) : Task.CompletedTask, _ => !IsBusy);
            RetryFolderCommand = new AsyncRelayCommand(_ => UseAsync(Problem!.Folder, mayCreate: false), _ => !IsBusy);
            OtherFolderCommand = new AsyncRelayCommand(_ => _pickFolder(Problem!.Folder) is { } folder ? UseAsync(folder, mayCreate: true) : Task.CompletedTask, _ => !IsBusy);
            NoDataCommand = new RelayCommand(_ => Finish(ServerAccountsChoice.NoData), _ => !IsBusy);
            CreateFolderCommand = new AsyncRelayCommand(_ => CreateFolderAsync(), _ => !IsBusy && NewFolder.Trim().Length > 0);

            ShowList();
            if (!isRestart)
                return;
            var chosen = Accounts.FirstOrDefault(row => row.Account.Id == accountId); // without a password it is asked for
            _opensAtOnce = chosen ?? Accounts.FirstOrDefault(row => row.Account.Id == Settings.ServerAccountId && !row.NeedsPassword);
        }

        private AppSettingsService.AppSettings Settings => _settingsService.Settings;

        public ObservableCollection<ServerAccountRow> Accounts { get; } = [];
        public IReadOnlyList<ServerAccountColor> Colors { get; }

        public ICommand OpenCommand { get; }
        public ICommand AddCommand { get; }
        public ICommand EditCommand { get; }
        public ICommand BackCommand { get; }
        public ICommand ContinueCommand { get; }
        public ICommand ChooseColorCommand { get; }
        public ICommand SaveCommand { get; }
        public ICommand ForgetCommand { get; }
        public ICommand UseFolderCommand { get; }
        public ICommand RetryAccountCommand { get; }
        public ICommand RetryFolderCommand { get; }
        public ICommand OtherFolderCommand { get; }
        public ICommand NoDataCommand { get; }
        public ICommand CreateFolderCommand { get; }

        /// <summary>The window may close: signed in, or the folder was chosen.</summary>
        public event Action? Finished;

        /// <summary>The new connection; null when the folder was chosen.</summary>
        public ServerSession? Session { get; private set; }

        public ServerAccountsChoice Choice { get; private set; }
        /// <summary>The account that was signed in to.</summary>
        public string AccountId { get; private set; } = string.Empty;
        /// <summary>The folder that can be opened; empty in the ordinary window, where it was not looked at yet.</summary>
        public string Folder { get; private set; } = string.Empty;

        /// <summary>Why the folder does not open.</summary>
        public DataFolderCheck? Problem
        {
            get => _problem;
            private set
            {
                _problem = value;
                foreach (var name in new[] { nameof(Problem), nameof(Reason), nameof(Details) })
                    OnPropertyChanged(name);
            }
        }

        public bool HasProblem => Problem != null;
        public bool ShowsNoData => !(_isRunning && _settingsService.HasNoData);
        public bool ShowsProblem => HasProblem && IsList;
        public string Reason => Problem?.Reason ?? string.Empty;
        /// <summary>To be copied and sent to somebody who can help.</summary>
        public string Details => Problem is not { } problem ? string.Empty :
            string.Join(Environment.NewLine, new[] { $"Agency Contractor {AppSettingsService.CurrentAppVersion}, {DateTime.Now:dd.MM.yyyy HH:mm}", problem.State.ToString(), problem.Folder, problem.Details }
                .Where(line => line.Length > 0).Distinct());
        /// <summary>The server of the last touched line did not answer.</summary>
        public bool CanRetryAccount => _failed != null && IsList;
        public bool ShowsUseFolder => !CanGoBack && !HasProblem;
        public string NewFolder { get => _newFolder; set => SetProperty(ref _newFolder, value ?? string.Empty); }

        public ServerAccountsPage Page
        {
            get => _page;
            private set
            {
                _page = value;
                foreach (var name in new[] { nameof(Page), nameof(IsList), nameof(IsSignIn), nameof(IsEdit), nameof(IsNewFolder), nameof(IsNew), nameof(CanGoBack), nameof(ShowsProblem), nameof(ShowsUseFolder), nameof(CanRetryAccount), nameof(Heading), nameof(Hint) })
                    OnPropertyChanged(name);
            }
        }

        public bool IsList => Page == ServerAccountsPage.List;
        public bool IsSignIn => Page == ServerAccountsPage.SignIn;
        public bool IsEdit => Page == ServerAccountsPage.Edit;
        public bool IsNewFolder => Page == ServerAccountsPage.NewFolder;
        public bool IsNew => IsSignIn && _account == null;
        public bool CanGoBack => !IsList && (Accounts.Count > 0 || HasProblem);
        public string Heading => IsList ? Res(HasProblem ? "ConnectSignIn" : "AccountsChoose") : IsNewFolder ? Res("AccountsNewFolder") : IsNew ? Res("AccountsNew") : Res(IsEdit ? "AccountsEdit" : "ServerSignInTitle");
        public string Hint => IsList ? Res(HasProblem && Accounts.Count == 0 ? "ConnectNoAccounts" : "AccountsChooseHint") : IsNewFolder ? Res("AccountsNewFolderHint") : _account == null ? Res("AccountsNewHint") : new ServerAccountRow(_account).Place;
        public string ContinueText => Res(IsBusy ? "ServerSigningIn" : "ServerSignIn");

        /// <summary>The own name of the account.</summary>
        public string Title { get => _title; set => SetProperty(ref _title, value ?? string.Empty); }
        public string Address { get => _address; set => SetProperty(ref _address, value ?? string.Empty); }
        public string Login { get => _login; set => SetProperty(ref _login, value ?? string.Empty); }
        /// <summary>Saved, encrypted, only after a sign-in that worked and only with <see cref="RemembersPassword"/>.</summary>
        public string Password { get => _password; set => SetProperty(ref _password, value ?? string.Empty); }
        public bool RemembersPassword { get => _remembers; set => SetProperty(ref _remembers, value); }
        public string Error { get => _error; private set => SetProperty(ref _error, value); }

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetProperty(ref _isBusy, value))
                    OnPropertyChanged(nameof(ContinueText));
            }
        }

        /// <summary>Once the window is there. An ordinary start always waits for the choice, even of a single account.</summary>
        public Task StartAsync() => _opensAtOnce == null ? Task.CompletedTask : OpenAsync(_opensAtOnce);

        private void ShowList()
        {
            Accounts.Clear();
            foreach (var account in ServerAccounts.All(Settings))
                Accounts.Add(new ServerAccountRow(account));
            SetFailed(null);
            if (Accounts.Count == 0 && !HasProblem)
            {
                ShowSignIn(null);
                return;
            }
            _account = null;
            Password = Error = string.Empty;
            Page = ServerAccountsPage.List;
        }

        private void SetFailed(ServerAccountRow? row)
        {
            _failed = row;
            OnPropertyChanged(nameof(CanRetryAccount));
        }

        private void Finish(ServerAccountsChoice choice)
        {
            Choice = choice;
            Finished?.Invoke();
        }

        private static string? PickFolder(string first)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = Res("ConnectOtherFolder") };
            if (DataFolder.IsThere(first))
                dialog.InitialDirectory = first;
            return dialog.ShowDialog() == true && dialog.FolderName.Length > 0 ? dialog.FolderName : null;
        }

        /// <summary>The same folder once more, or another one.</summary>
        private async Task UseAsync(string folder, bool mayCreate)
        {
            IsBusy = true;
            Error = string.Empty;
            SetFailed(null);
            try
            {
                var check = await DataFolder.CheckAsync(folder);
                if (check.State == DataFolderState.Empty && mayCreate)
                    DataFolder.TryAccept(_settingsService, folder, _confirmsNewDatabase, out check);
                if (check.IsReady)
                {
                    Folder = folder;
                    Finish(ServerAccountsChoice.Folder);
                }
                else if (mayCreate)
                {
                    Error = check.Reason; // the first folder stays the one to try again
                }
                else
                {
                    Problem = check;
                }
            }
            finally
            {
                IsBusy = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        private void ShowSignIn(ServerAccount? account, string error = "")
        {
            _account = account;
            Title = Address = Password = string.Empty;
            Login = account?.Login ?? string.Empty;
            RemembersPassword = true;
            Error = error;
            Page = ServerAccountsPage.SignIn;
        }

        private void ShowEdit(ServerAccount account)
        {
            _account = account;
            Title = account.Title;
            Error = string.Empty;
            foreach (var color in Colors)
                color.IsChosen = color.Color == account.Color;
            Page = ServerAccountsPage.Edit;
        }

        private void Choose(ServerAccountColor chosen)
        {
            foreach (var color in Colors)
                color.IsChosen = color == chosen;
        }

        private void SaveEdited()
        {
            _account!.Title = Title.Trim();
            _account.Color = Colors.FirstOrDefault(color => color.IsChosen)?.Color ?? _account.Color;
            _settingsService.SaveSettings();
            ShowList();
        }

        internal void Forget()
        {
            ServerAccounts.Remove(Settings, _account!);
            _settingsService.SaveSettings();
            ShowList();
        }

        private async Task OpenAsync(ServerAccountRow row)
        {
            var account = row.Account;
            var password = LocalSecretProtection.Unprotect(account.EncryptedPassword);
            SetFailed(null);
            if (password.Length == 0)
            {
                ShowSignIn(account);
                return;
            }
            row.IsOpening = true;
            var problem = await TrySignInAsync(account, account.Login, password, remembers: true);
            row.IsOpening = false;
            if (problem == "ServerErrorWrongPassword")
            {
                // Not kept, or the program would send it at every start.
                ServerAccounts.ForgetPassword(Settings, account);
                _settingsService.SaveSettings();
                ShowSignIn(account, Res(problem));
            }
            else if (problem == "ServerErrorNoFolder")
            {
                ShowNewFolder(account, password);
            }
            else if (problem != null)
            {
                Error = $"{row.Who}: {Text(problem)}";
                SetFailed(row);
            }
        }

        private async Task ContinueAsync()
        {
            var problem = await TrySignInAsync(_account, Login.Trim(), Password, RemembersPassword);
            if (problem == "ServerErrorWrongPassword")
                Password = string.Empty;
            if (problem == "ServerErrorNoFolder")
                ShowNewFolder(_account, Password);
            else if (problem != null)
                Error = Text(problem);
        }

        /// <summary>The PC itself may be the reason, and then nothing is wrong with the server.</summary>
        private static string Text(string problem) =>
            Res(problem == "ServerErrorNoConnection" && !System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable() ? "ServerErrorNoNetwork" : problem);

        /// <summary>The server has no folder at all, and the owner is signing in. The fields of the sign-in stay for the second call.</summary>
        private void ShowNewFolder(ServerAccount? account, string password)
        {
            (_account, Password) = (account, password);
            if (account != null)
                Login = account.Login;
            NewFolder = Error = string.Empty;
            Page = ServerAccountsPage.NewFolder;
        }

        private async Task CreateFolderAsync()
        {
            if (await TrySignInAsync(_account, Login.Trim(), Password, RemembersPassword, NewFolder.Trim()) is { } problem)
                Error = Text(problem);
        }

        /// <returns>The key of the problem; null when the program can go on.</returns>
        private async Task<string?> TrySignInAsync(ServerAccount? account, string login, string password, bool remembers, string newFolder = "")
        {
            IsBusy = true;
            Error = string.Empty;
            try
            {
                var accounts = ServerAccounts.All(Settings);
                var (home, outside, way) = account == null ? (ServerAddresses.Normalize(Address), string.Empty, ServerWay.Auto) : (account.Address, account.OutsideAddress, account.Way);
                // The other address of a server that is known already need not be typed again.
                if (account == null && accounts.FirstOrDefault(one => one.IsAt(home)) is { } neighbour)
                    (home, outside, way) = (neighbour.Address, neighbour.OutsideAddress, neighbour.Way);
                var twin = accounts.FirstOrDefault(one => one != account && one.IsSame(home, outside, login));

                var known = account ?? twin;
                Session = await ConnectAsync(ServerAddresses.Of(home, outside, way), login, password, known?.FolderId ?? string.Empty, known?.FolderName ?? string.Empty, newFolder);

                if (account != null && twin != null)
                    ServerAccounts.Remove(Settings, twin); // the login was changed to the one of the other line
                var isNew = account == null;
                account ??= twin ?? ServerAccounts.Add(Settings);
                if (isNew && Title.Trim().Length > 0)
                    account.Title = Title.Trim();
                (account.Address, account.OutsideAddress, account.Way, account.Login) = (home, outside, way, login);
                account.EncryptedPassword = remembers ? LocalSecretProtection.Protect(password) : string.Empty;
                if (Session.Person is { } person)
                    account.Name = person.Name;
                if (!_isRunning)
                    ServerAccounts.Use(Settings, account);
                AccountId = account.Id;
                _settingsService.SaveSettings();
                Password = string.Empty;
                Finish(ServerAccountsChoice.Account);
                return null;
            }
            catch (AgencyServerException ex)
            {
                return ex.MessageKey;
            }
            finally
            {
                IsBusy = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        private async Task<ServerSession> ConnectAsync(IReadOnlyList<string> addresses, string login, string password, string folderId, string folderName, string newFolder)
        {
            var client = _createClient(await ServerAddresses.FindAsync(addresses, _createClient));
            try
            {
                return await ServerSession.OpenAsync(client, login, password, folderId, folderName, newFolder);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }
}
