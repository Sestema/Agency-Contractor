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
    public sealed class ServerAccountRow(ServerAccount account) : ViewModelBase
    {
        private bool _isOpening;

        internal ServerAccount Account { get; } = account;
        public string Who => Account.Name.Length > 0 ? Account.Name : Account.Login;
        public string Icon => Account.Icon;
        public string Color => Account.Color;
        public string Place => Account.Title.Length > 0 ? $"{Account.Title} · {Account.Host}" : Account.Host;
        public bool NeedsPassword => Account.EncryptedPassword.Length == 0;
        public bool IsOpening { get => _isOpening; internal set => SetProperty(ref _isOpening, value); }
    }

    public sealed class ServerAccountColor(string color) : ViewModelBase
    {
        private bool _isChosen;
        public string Color { get; } = color;
        public bool IsChosen { get => _isChosen; internal set => SetProperty(ref _isChosen, value); }
    }

    public enum ServerAccountsPage { List, SignIn, Edit }

    /// <summary>The start of the program with the server: which account opens. Also adds, renames and forgets them.</summary>
    public sealed class ServerAccountsViewModel : ViewModelBase
    {
        private readonly AppSettingsService _settingsService;
        private readonly Func<Uri, AgencyServerClient> _createClient;
        private readonly ServerAccountRow? _opensAtOnce;
        private ServerAccountsPage _page;
        private ServerAccount? _account;
        private string _title = string.Empty;
        private string _address = string.Empty;
        private string _login = string.Empty;
        private string _password = string.Empty;
        private string _error = string.Empty;
        private bool _remembers = true;
        private bool _isBusy;

        /// <param name="showsList">The user wants to choose, so nothing opens by itself.</param>
        /// <param name="isRestart">The program has just restarted itself: the same account goes on.</param>
        public ServerAccountsViewModel(AppSettingsService settingsService, bool showsList = false, bool isRestart = false, Func<Uri, AgencyServerClient>? createClient = null)
        {
            _settingsService = settingsService;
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
            UseFolderCommand = new RelayCommand(_ => Finished?.Invoke(), _ => !IsBusy);

            ShowList();
            if (!showsList && isRestart && ServerAccounts.Current(Settings) is { } current)
                _opensAtOnce = Accounts.FirstOrDefault(row => row.Account == current && !row.NeedsPassword);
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

        /// <summary>The window may close: signed in, or the folder was chosen.</summary>
        public event Action? Finished;

        /// <summary>The new connection; null when the folder was chosen.</summary>
        public ServerSession? Session { get; private set; }

        public ServerAccountsPage Page
        {
            get => _page;
            private set
            {
                _page = value;
                foreach (var name in new[] { nameof(Page), nameof(IsList), nameof(IsSignIn), nameof(IsEdit), nameof(IsNew), nameof(CanGoBack), nameof(Heading), nameof(Hint) })
                    OnPropertyChanged(name);
            }
        }

        public bool IsList => Page == ServerAccountsPage.List;
        public bool IsSignIn => Page == ServerAccountsPage.SignIn;
        public bool IsEdit => Page == ServerAccountsPage.Edit;
        public bool IsNew => IsSignIn && _account == null;
        public bool CanGoBack => !IsList && Accounts.Count > 0;
        public string Heading => IsList ? Res("AccountsChoose") : IsNew ? Res("AccountsNew") : Res(IsEdit ? "AccountsEdit" : "ServerSignInTitle");
        public string Hint => IsList ? Res("AccountsChooseHint") : _account == null ? Res("AccountsNewHint") : new ServerAccountRow(_account).Place;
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
            if (Accounts.Count == 0)
            {
                ShowSignIn(null);
                return;
            }
            _account = null;
            Password = Error = string.Empty;
            Page = ServerAccountsPage.List;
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
            else if (problem != null)
            {
                Error = $"{row.Who}: {Res(problem)}";
            }
        }

        private async Task ContinueAsync()
        {
            var problem = await TrySignInAsync(_account, Login.Trim(), Password, RemembersPassword);
            if (problem == "ServerErrorWrongPassword")
                Password = string.Empty;
            if (problem != null)
                Error = Res(problem);
        }

        /// <returns>The key of the problem; null when the program can go on.</returns>
        private async Task<string?> TrySignInAsync(ServerAccount? account, string login, string password, bool remembers)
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
                Session = await ConnectAsync(ServerAddresses.Of(home, outside, way), login, password, known?.FolderId ?? string.Empty, known?.FolderName ?? string.Empty);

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
                ServerAccounts.Use(Settings, account);
                _settingsService.SaveSettings();
                Password = string.Empty;
                Finished?.Invoke();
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

        private async Task<ServerSession> ConnectAsync(IReadOnlyList<string> addresses, string login, string password, string folderId, string folderName)
        {
            var client = _createClient(await ServerAddresses.FindAsync(addresses, _createClient));
            try
            {
                return await ServerSession.OpenAsync(client, login, password, folderId, folderName);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }
}
