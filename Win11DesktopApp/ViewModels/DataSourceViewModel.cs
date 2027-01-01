using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    public sealed record ConnectedPc(string Name, string Person, string Version, string LastSeen, bool IsOnline);

    /// <summary>
    /// The choice in Settings → Servers: work with a folder on this PC or with the agency server.
    /// Only one is connected at a time, so a change restarts the program.
    /// </summary>
    public sealed class DataSourceViewModel : ViewModelBase
    {
        private readonly AppSettingsService _settingsService;
        private readonly WorkspaceSwitchService _workspaceSwitchService;
        private readonly ConnectedClientsService? _connectedClients;
        private string _pcsStatus = string.Empty;
        private bool _isServerChosen;
        private bool _isBusy;
        private string _address;
        private string _outsideAddress;
        private ServerWay _way;
        private string _login;
        private string _checkedAddress = string.Empty;
        private string _wayStatus = string.Empty;
        private bool _isWayStatusError;
        private string _password = string.Empty;
        private string _status = string.Empty;
        private bool _isStatusError;
        private bool _isAdding;
        private string _formTitle = string.Empty;

        public DataSourceViewModel(AppSettingsService settingsService, WorkspaceSwitchService workspaceSwitchService, ConnectedClientsService? connectedClients = null,
            Func<(string? Key, string Model)>? ai = null)
        {
            _connectedClients = connectedClients;
            _settingsService = settingsService;
            _workspaceSwitchService = workspaceSwitchService;
            _address = settingsService.Settings.ServerAddress;
            _outsideAddress = settingsService.Settings.ServerOutsideAddress;
            _way = settingsService.Settings.ServerWay;
            _login = settingsService.Settings.ServerLogin;
            _isServerChosen = IsServerActive;
            Folders = new ServerFoldersViewModel(settingsService, workspaceSwitchService);
            Phones = new ServerPhonesViewModel(() => ServerWorkspace.Current?.Client, () => settingsService.Settings.ServerAddress, outside: () => settingsService.Settings.ServerOutsideAddress, ai: ai);
            Errors = new ServerErrorsViewModel(() => ServerWorkspace.Current?.Client);
            OldPrograms = new OldProgramsViewModel(() => ServerWorkspace.Current?.Client);

            ChooseFolderCommand = new RelayCommand(_ => IsServerChosen = false, _ => !IsBusy);
            ChooseServerCommand = new RelayCommand(_ => IsServerChosen = true, _ => !IsBusy);
            CheckCommand = new AsyncRelayCommand(_ => CheckAsync(), _ => CanCallServer);
            SetWayCommand = new RelayCommand(way => Way = Enum.Parse<ServerWay>((string)way!), _ => !IsBusy);
            SaveAddressesCommand = new AsyncRelayCommand(_ => SaveAddressesAsync(), _ => !IsBusy && !IsAdding && HasAddress && AreAddressesChanged);
            ConnectCommand = new AsyncRelayCommand(_ => ConnectAsync(), _ => CanCallServer);
            TransferCommand = new RelayCommand(to => Transfer(to as string == "server"), _ => !IsBusy);
            ChangePasswordCommand = new RelayCommand(_ => ChangePassword(), _ => !IsBusy);
            ImportCommand = new RelayCommand(_ => Transfer(toServer: true), _ => !IsBusy);
            RefreshPcsCommand = new AsyncRelayCommand(_ => RefreshPcsAsync());
            UseFolderCommand = new AsyncRelayCommand(_ => UseFolderAsync(), _ => !IsBusy);
            OpenAccountCommand = new AsyncRelayCommand(row => OpenAccountAsync(((ServerAccountRow)row!).Account), _ => !IsBusy);
            AddAccountCommand = new RelayCommand(_ => ShowForm(null), _ => !IsBusy);
            CancelAddingCommand = new RelayCommand(_ => IsAdding = false, _ => !IsBusy);
            FillAccounts();
        }

        public ICommand ChooseFolderCommand { get; }
        public ICommand ChooseServerCommand { get; }
        public ICommand CheckCommand { get; }
        public ICommand ConnectCommand { get; }
        public ICommand SetWayCommand { get; }
        public ICommand SaveAddressesCommand { get; }
        public ICommand UseFolderCommand { get; }
        /// <summary>The program starts again with this saved sign-in.</summary>
        public ICommand OpenAccountCommand { get; }
        public ICommand AddAccountCommand { get; }
        public ICommand CancelAddingCommand { get; }
        public ICommand TransferCommand { get; }
        public ICommand ImportCommand { get; }
        public ICommand ChangePasswordCommand { get; }
        public ICommand RefreshPcsCommand { get; }

        /// <summary>The folders of the server: make, open, rename, clear, delete.</summary>
        public ServerFoldersViewModel Folders { get; }

        /// <summary>The people who work from a phone.</summary>
        public ServerPhonesViewModel Phones { get; }

        /// <summary>What went wrong in the programs of all people.</summary>
        public ServerErrorsViewModel Errors { get; }

        /// <summary>Whether programs that are too old may only look.</summary>
        public OldProgramsViewModel OldPrograms { get; }

        public ObservableCollection<ConnectedPc> ConnectedPcs { get; } = [];
        public string PcsStatus { get => _pcsStatus; private set => SetProperty(ref _pcsStatus, value); }

        public bool IsServerActive => _settingsService.IsServerMode;
        /// <summary>The saved sign-ins of this PC, also while the program works with a folder.</summary>
        public ObservableCollection<ServerAccountRow> Accounts { get; } = [];
        public bool ShowAccounts => IsServerChosen && Accounts.Count > 0;
        public bool CanAddAccount => !IsAdding;
        /// <summary>The form for one more account, or for the password of a saved one. Otherwise the addresses are those of the open one.</summary>
        public bool IsAdding
        {
            get => _isAdding;
            private set
            {
                if (!SetProperty(ref _isAdding, value))
                    return;
                var settings = _settingsService.Settings;
                if (!value)
                    (Address, OutsideAddress, Way, Login) = (settings.ServerAddress, settings.ServerOutsideAddress, settings.ServerWay, settings.ServerLogin);
                Password = string.Empty;
                SetStatus(string.Empty, false);
                SetWayStatus(string.Empty, false);
                TellForms();
            }
        }

        public string FormTitle { get => _formTitle; private set => SetProperty(ref _formTitle, value); }

        private void ShowForm(ServerAccount? account)
        {
            IsAdding = false; // also clears the password that was typed
            IsAdding = true;
            FormTitle = account == null ? Res("AccountsNew") : new ServerAccountRow(account).Heading;
            (Address, OutsideAddress, Way, Login) = account == null ? (string.Empty, string.Empty, ServerWay.Auto, string.Empty)
                : (account.Address, account.OutsideAddress, account.Way, account.Login);
        }

        /// <summary>For an account that is not saved yet, or whose password is missing.</summary>
        public bool ShowServerForm => IsServerChosen && (IsAdding || !IsServerActive && Accounts.Count == 0);
        public bool ShowAddresses => ShowServerForm || IsServerChosen && IsServerActive;
        public bool ShowSaveAddresses => IsServerActive && !IsAdding;

        private void TellForms()
        {
            foreach (var name in new[] { nameof(ShowAccounts), nameof(CanAddAccount), nameof(ShowServerForm), nameof(ShowAddresses), nameof(ShowSaveAddresses) })
                OnPropertyChanged(name);
        }

        /// <summary>Also when the page is shown again: the name and the icon come from the server a little later.</summary>
        internal void FillAccounts()
        {
            var settings = _settingsService.Settings;
            Accounts.Clear();
            foreach (var account in ServerAccounts.All(settings))
                Accounts.Add(new ServerAccountRow(account, IsServerActive && account.Id == settings.ServerAccountId));
            TellForms();
        }

        public bool ShowReturnToFolder => !IsServerChosen && _settingsService.Settings.UseServer; // also in a run that was started with the folder

        /// <summary>Only the owner can enter with the program and write.</summary>
        public bool ShowImport => IsServerOwner && ServerWorkspace.Current is { CanWrite: true };
        /// <summary>The people, the PCs, the password and the folders themselves are only for the owner.</summary>
        public bool IsServerOwner => IsServerActive && ServerWorkspace.Person == null;

        public string FolderText
        {
            get
            {
                var settings = _settingsService.Settings;
                var path = IsServerActive ? settings.FolderBeforeServer : _settingsService.KnownFolder;
                return string.IsNullOrWhiteSpace(path) ? Res("DataSourceNoFolder") : NameOf(path);
            }
        }

        public string LoginText => string.Format(Res("ServerPasswordLoginFmt"), _settingsService.Settings.ServerLogin);

        private void ChangePassword()
        {
            if (ServerWorkspace.Current is not { } session)
                return;
            var window = new Views.ServerPasswordWindow(new ServerPasswordViewModel(_settingsService, session.Client)) { Owner = Application.Current?.MainWindow };
            if (window.ShowDialog() != true)
                return;
            Login = _settingsService.Settings.ServerLogin;
            OnPropertyChanged(nameof(LoginText));
            SetStatus(Res("ServerPasswordDone"), false);
        }

        private static string NameOf(string path) =>
            Path.GetFileName(path.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : path;

        public string ServerText => IsServerActive ? ActiveAddress : Res("DataSourceServerHint");

        /// <summary>The address this run signed in at.</summary>
        private string ActiveAddress => ServerWorkspace.Current?.Client.Address.GetLeftPart(UriPartial.Authority) ?? _settingsService.Settings.ServerAddress;

        public bool IsServerChosen
        {
            get => _isServerChosen;
            private set
            {
                if (!SetProperty(ref _isServerChosen, value))
                    return;
                SetStatus(string.Empty, false);
                IsAdding = false;
                TellForms();
                OnPropertyChanged(nameof(ShowReturnToFolder));
            }
        }

        public string Address { get => _address; set => SetProperty(ref _address, value ?? string.Empty); }
        /// <summary>The same server over the internet; may be empty.</summary>
        public string OutsideAddress { get => _outsideAddress; set => SetProperty(ref _outsideAddress, value ?? string.Empty); }

        public ServerWay Way
        {
            get => _way;
            private set
            {
                if (SetProperty(ref _way, value))
                    OnPropertyChanged(nameof(WayHint));
            }
        }

        public string WayHint => Res("ServerWayHint" + Way);

        /// <summary>Next to the button that saves the addresses.</summary>
        public string WayStatus { get => _wayStatus; private set => SetProperty(ref _wayStatus, value); }
        public bool IsWayStatusError { get => _isWayStatusError; private set => SetProperty(ref _isWayStatusError, value); }

        private void SetWayStatus(string text, bool isError)
        {
            IsWayStatusError = isError;
            WayStatus = text;
        }

        private bool HasAddress => ServerAddresses.Of(Address, OutsideAddress, Way).Count > 0;

        private bool AreAddressesChanged => _settingsService.Settings is var settings
            && (Address.Trim(), OutsideAddress.Trim(), Way) != (settings.ServerAddress, settings.ServerOutsideAddress, settings.ServerWay);

        public string Login { get => _login; set => SetProperty(ref _login, value ?? string.Empty); }

        /// <summary>Saved, encrypted, only after a sign-in that worked.</summary>
        public string Password { get => _password; set => SetProperty(ref _password, value ?? string.Empty); }

        public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }
        public string Status { get => _status; private set => SetProperty(ref _status, value); }
        public bool IsStatusError { get => _isStatusError; private set => SetProperty(ref _isStatusError, value); }

        private bool CanCallServer =>
            !IsBusy && HasAddress && !string.IsNullOrWhiteSpace(Login) && Password.Length > 0;

        private async Task CheckAsync()
        {
            if (await TrySignInAsync() is { } user)
                SetStatus(string.Format(Res("DataSourceCheckOkFmt"), user.Login) + (OutsideAddress.Length > 0 ? " " + _checkedAddress : string.Empty), false);
        }

        private async Task ConnectAsync()
        {
            if (await TrySignInAsync() != null && ConfirmsSwitch())
                await SwitchAsync(useServer: true, SaveAccount().Id);
        }

        /// <summary>The saved sign-in with this login at this server, or a new one: the others and the open one stay as they are.</summary>
        internal ServerAccount SaveAccount()
        {
            var settings = _settingsService.Settings;
            var account = ServerAccounts.All(settings).FirstOrDefault(one => one.IsSame(Address, OutsideAddress, Login)) ?? ServerAccounts.Add(settings);
            (account.Address, account.OutsideAddress, account.Way) = (Address, OutsideAddress, Way);
            (account.Login, account.EncryptedPassword) = (Login.Trim(), LocalSecretProtection.Protect(Password)); // kept until the account is left
            if (account.Id == settings.ServerAccountId)
                ServerAccounts.Use(settings, account); // otherwise the old address and password would come back
            FillAccounts();
            return account;
        }

        private async Task OpenAccountAsync(ServerAccount account)
        {
            if (await CanOpenAsync(account) && ConfirmsSwitch())
                await SwitchAsync(useServer: true, account.Id); // the settings of the server become its own only after the sign-in at the start
        }

        /// <summary>Tried before anything is disconnected. Without a password that works it is asked for here.</summary>
        internal async Task<bool> CanOpenAsync(ServerAccount account)
        {
            IsAdding = false;
            var password = LocalSecretProtection.Unprotect(account.EncryptedPassword);
            if (password.Length == 0)
            {
                ShowForm(account);
                SetStatus(Res("AccountsNeedsPassword"), true);
                return false;
            }
            var (user, problem) = await SignInAsync(ServerAddresses.Of(account.Address, account.OutsideAddress, account.Way), account.Login, password);
            if (user != null)
                return true;
            if (problem == "ServerErrorWrongPassword")
            {
                ServerAccounts.ForgetPassword(_settingsService.Settings, account);
                _settingsService.SaveSettings();
                FillAccounts();
                ShowForm(account);
            }
            SetStatus(Res(problem), true);
            return false;
        }

        private bool ConfirmsSwitch() => Confirm(IsServerActive ? "AccountsOpenConfirm" : "DataSourceConfirmServer");

        private void KeepAddresses()
        {
            var settings = _settingsService.Settings;
            string[] known = [settings.ServerAddress, settings.ServerOutsideAddress, string.Empty];
            if (!known.Contains(Address) || !known.Contains(OutsideAddress))
                settings.EncryptedServerPassword = string.Empty; // a new address may be another server: the password is typed once more
            (settings.ServerAddress, settings.ServerOutsideAddress, settings.ServerWay) = (Address, OutsideAddress, Way);
        }

        /// <summary>The key of the reason when one of them is written wrong.</summary>
        private string? NormalizeAddresses()
        {
            try
            {
                (Address, OutsideAddress) = (ServerAddresses.Normalize(Address), ServerAddresses.Normalize(OutsideAddress));
                return null;
            }
            catch (AgencyServerException ex)
            {
                return ex.MessageKey;
            }
        }

        /// <summary>While the program works with the server. This run stays with its connection, the next sign-in takes the new way.</summary>
        internal async Task SaveAddressesAsync()
        {
            if (NormalizeAddresses() is { } errorKey)
            {
                SetWayStatus(Res(errorKey), true);
                return;
            }
            IsBusy = true;
            SetWayStatus(Res("DataSourceChecking"), false);
            try
            {
                var isNewOutside = OutsideAddress.Length > 0 && OutsideAddress != _settingsService.Settings.ServerOutsideAddress;
                KeepAddresses();
                FillAccounts();
                await _settingsService.SaveSettingsImmediate();

                var addresses = ServerAddresses.Of(Address, OutsideAddress, Way);
                var answers = await Task.WhenAll(addresses.Select(address => ServerAddresses.AnswersAsync(ServerAddresses.Parse(address))));
                var silent = addresses.Where((_, i) => !answers[i]).ToList();
                if (isNewOutside && !silent.Contains(OutsideAddress) && addresses.Contains(OutsideAddress))
                    await TellPhonesAsync(OutsideAddress);
                SetWayStatus(silent.Count == 0 ? Res("ServerWaySaved") : string.Format(Res("ServerWaySavedSilentFmt"), string.Join(", ", silent)), silent.Count > 0);
            }
            finally
            {
                IsBusy = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        /// <summary>The QR code for a phone gets the same address, so it is typed only once.</summary>
        private static async Task TellPhonesAsync(string address)
        {
            if (ServerWorkspace.Current is not { CanWrite: true } session)
                return;
            try
            {
                await session.Client.SavePhoneOutsideAsync(address);
            }
            catch (AgencyServerException ex)
            {
                LoggingService.LogWarning("DataSource.TellPhones", ex.Message); // an older server; it can be typed in the window of the phone
            }
        }

        /// <summary>For somebody who starts with the server: everything from any folder of the program on this PC.</summary>
        private void Transfer(bool toServer)
        {
            if (ServerWorkspace.Current is not { } session)
                return;
            var settings = _settingsService.Settings;
            var links = new ServerFolderLinks(_settingsService);
            var key = ServerFolderLinks.KeyOf(session);
            var open = session.Folders.FirstOrDefault(folder => folder.Id == session.FolderId);
            var choice = new TransferFolderChoice(toServer, session.FolderName,
                open == null ? ActiveAddress : $"{ActiveAddress} · {WorkspaceSwitchService.FolderDetails(open.Firms, open.People)}", links.Of(key),
                cancel => TransferServerSide.ReadAsync(session, cancel),
                first => _workspaceSwitchService.TryPickFolder(first, out var picked) ? picked : null,
                folder => links.OtherOwner(folder, key, session) != null,
                folder =>
                {
                    links.Set(key, folder);
                    Folders.Fill();
                });
            var window = new Views.DataTransferWindow(new DataTransferViewModel(choice, folder => new DataTransferService(session, _settingsService, folder, toServer), folder =>
                {
                    if (!toServer || !string.IsNullOrWhiteSpace(settings.FolderBeforeServer))
                        return;
                    settings.FolderBeforeServer = folder; // the program can also return to it
                    _settingsService.SaveSettings();
                    OnPropertyChanged(nameof(FolderText));
                }, OtherPeople))
            {
                Owner = Application.Current?.MainWindow,
            };
            if (window.ShowDialog() == true && !_workspaceSwitchService.TryRestartApplication(out var error))
                SetStatus(error, true);
        }

        /// <summary>Everybody who worked with the server in the last seven days, those who are there now first.</summary>
        internal async Task RefreshPcsAsync()
        {
            if (!IsServerActive || _connectedClients is not { } clients)
                return;
            try
            {
                var list = await Task.Run(() =>
                {
                    clients.RefreshNow();
                    return clients.GetClients();
                });
                var pcs = list.Select(client => ToPc(client, client.ReadAtUtc)).OrderByDescending(pc => pc.IsOnline)
                    .ThenBy(pc => pc.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                ConnectedPcs.Clear();
                foreach (var pc in pcs)
                    ConnectedPcs.Add(pc);
                PcsStatus = string.Format(Res("ServerPcsOnlineFmt"), pcs.Count(pc => pc.IsOnline));
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("DataSource.RefreshPcs", ex.Message);
                PcsStatus = Res("SettingsConnectedClientsReadFailed");
            }
        }

        internal static ConnectedPc ToPc(ConnectedClientInfo client, DateTime now)
        {
            var isOnline = IsOnline(client, now);
            return new ConnectedPc(client.MachineName, client.ProfileName.Length > 0 ? client.ProfileName : client.WindowsUser, client.AppVersion,
                isOnline ? Res("SettingsClientOnline") : client.LastSeenAtUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm"), isOnline);
        }

        private static bool IsOnline(ConnectedClientInfo client, DateTime now) =>
            client.ClosedAtUtc == null && client.LastSeenAtUtc.ToUniversalTime() > now.AddMinutes(-3);

        /// <summary>Programs on other PCs that work with the same database right now.</summary>
        private System.Collections.Generic.IReadOnlyList<string> OtherPeople() =>
            _connectedClients is not { IsAvailable: true } clients ? [] :
            [.. clients.GetClients()
                .Where(client => IsOnline(client, client.ReadAtUtc) && client.MachineName != Environment.MachineName)
                .Select(client => client.ProfileName.Length > 0 ? $"{client.ProfileName} ({client.MachineName})" : client.MachineName).Distinct()];

        private async Task UseFolderAsync()
        {
            if (Confirm("DataSourceConfirmFolder"))
                await SwitchAsync(useServer: false);
        }

        private static bool Confirm(string messageKey) =>
            AppMessageBox.Show(Res(messageKey), Res("DataSourceTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

        /// <summary>Signs in and out again, to be sure before the folder is disconnected.</summary>
        private async Task<ServerUser?> TrySignInAsync()
        {
            if (NormalizeAddresses() is { } errorKey)
            {
                SetStatus(Res(errorKey), true);
                return null;
            }

            var (user, problem) = await SignInAsync(ServerAddresses.Of(Address, OutsideAddress, Way), Login.Trim(), Password);
            if (user == null)
                SetStatus(Res(problem), true);
            return user;
        }

        private async Task<(ServerUser? User, string Problem)> SignInAsync(System.Collections.Generic.IReadOnlyList<string> addresses, string login, string password)
        {
            IsBusy = true;
            SetStatus(Res("DataSourceChecking"), false);
            try
            {
                using var client = new AgencyServerClient(await ServerAddresses.FindAsync(addresses));
                var user = await client.LoginAsync(login, password);
                await client.GetWorkspaceAsync();
                await client.LogoutAsync();
                _checkedAddress = client.Address.GetLeftPart(UriPartial.Authority);
                SetStatus(string.Empty, false);
                return (user, string.Empty);
            }
            catch (AgencyServerException ex)
            {
                return (null, ex.MessageKey);
            }
            finally
            {
                IsBusy = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        private async Task SwitchAsync(bool useServer, string accountId = "")
        {
            var settings = _settingsService.Settings;
            var before = settings.UseServer;
            settings.UseServer = useServer;
            await _settingsService.SaveSettingsImmediate();
            if (_workspaceSwitchService.TryRestartApplication(out var error, accountId))
                return;

            settings.UseServer = before;
            await _settingsService.SaveSettingsImmediate();
            SetStatus(error, true);
        }

        private void SetStatus(string text, bool isError)
        {
            IsStatusError = isError;
            Status = text;
        }
    }
}
