using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>
    /// The choice in Settings → Servers: work with a folder on this PC or with the agency server.
    /// Only one is connected at a time, so a change restarts the program.
    /// </summary>
    public sealed class DataSourceViewModel : ViewModelBase
    {
        private readonly AppSettingsService _settingsService;
        private readonly WorkspaceSwitchService _workspaceSwitchService;
        private readonly ConnectedClientsService? _connectedClients;
        private bool _isServerChosen;
        private bool _isBusy;
        private string _address;
        private string _login;
        private string _password = string.Empty;
        private string _status = string.Empty;
        private bool _isStatusError;

        public DataSourceViewModel(AppSettingsService settingsService, WorkspaceSwitchService workspaceSwitchService, ConnectedClientsService? connectedClients = null)
        {
            _connectedClients = connectedClients;
            _settingsService = settingsService;
            _workspaceSwitchService = workspaceSwitchService;
            _address = settingsService.Settings.ServerAddress;
            _login = settingsService.Settings.ServerLogin;
            _isServerChosen = IsServerActive;

            ChooseFolderCommand = new RelayCommand(_ => IsServerChosen = false, _ => !IsBusy);
            ChooseServerCommand = new RelayCommand(_ => IsServerChosen = true, _ => !IsBusy);
            CheckCommand = new AsyncRelayCommand(_ => CheckAsync(), _ => CanCallServer);
            ConnectCommand = new AsyncRelayCommand(_ => ConnectAsync(), _ => CanCallServer);
            TransferCommand = new RelayCommand(to => Transfer(to as string == "server"), _ => !IsBusy);
            ChangePasswordCommand = new RelayCommand(_ => ChangePassword(), _ => !IsBusy);
            ImportCommand = new RelayCommand(_ => Import(), _ => !IsBusy);
            UseFolderCommand = new AsyncRelayCommand(_ => UseFolderAsync(), _ => !IsBusy);
        }

        public ICommand ChooseFolderCommand { get; }
        public ICommand ChooseServerCommand { get; }
        public ICommand CheckCommand { get; }
        public ICommand ConnectCommand { get; }
        public ICommand UseFolderCommand { get; }
        public ICommand TransferCommand { get; }
        public ICommand ImportCommand { get; }
        public ICommand ChangePasswordCommand { get; }

        public bool IsServerActive => _settingsService.IsServerMode;
        public bool ShowServerForm => IsServerChosen && !IsServerActive;
        public bool ShowReturnToFolder => !IsServerChosen && _settingsService.Settings.UseServer; // also in a run that was started with the folder

        /// <summary>Only the owner can enter with the program and write.</summary>
        public bool ShowImport => IsServerActive && ServerWorkspace.Current is { CanWrite: true };

        /// <summary>There is a folder this PC worked with before the server.</summary>
        public bool ShowTransfer => ShowImport && !string.IsNullOrWhiteSpace(_settingsService.Settings.FolderBeforeServer);

        public string FolderText
        {
            get
            {
                var settings = _settingsService.Settings;
                var path = IsServerActive ? settings.FolderBeforeServer : settings.RootFolderPath;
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

        public string ServerText => IsServerActive ? Address : Res("DataSourceServerHint");

        public bool IsServerChosen
        {
            get => _isServerChosen;
            private set
            {
                if (!SetProperty(ref _isServerChosen, value))
                    return;
                SetStatus(string.Empty, false);
                OnPropertyChanged(nameof(ShowServerForm));
                OnPropertyChanged(nameof(ShowReturnToFolder));
            }
        }

        public string Address { get => _address; set => SetProperty(ref _address, value ?? string.Empty); }
        public string Login { get => _login; set => SetProperty(ref _login, value ?? string.Empty); }

        /// <summary>Never saved.</summary>
        public string Password { get => _password; set => SetProperty(ref _password, value ?? string.Empty); }

        public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }
        public string Status { get => _status; private set => SetProperty(ref _status, value); }
        public bool IsStatusError { get => _isStatusError; private set => SetProperty(ref _isStatusError, value); }

        private bool CanCallServer =>
            !IsBusy && !string.IsNullOrWhiteSpace(Address) && !string.IsNullOrWhiteSpace(Login) && Password.Length > 0;

        private async Task CheckAsync()
        {
            if (await TrySignInAsync() is { } user)
                SetStatus(string.Format(Res("DataSourceCheckOkFmt"), user.Login), false);
        }

        private async Task ConnectAsync()
        {
            if (await TrySignInAsync() == null || !Confirm("DataSourceConfirmServer"))
                return;

            var settings = _settingsService.Settings;
            if (settings.ServerAddress != Address.Trim() || settings.ServerLogin != Login.Trim())
                settings.EncryptedServerPassword = string.Empty; // it belongs to another server or person
            settings.ServerAddress = Address.Trim();
            settings.ServerLogin = Login.Trim();
            await SwitchAsync(useServer: true);
        }

        /// <summary>For somebody who starts with the server: everything from any folder of the program on this PC.</summary>
        private void Import()
        {
            var settings = _settingsService.Settings;
            if (!_workspaceSwitchService.TryPickFolder(settings.FolderBeforeServer, out var folder))
                return;
            if (!IsAgencyFolder(folder))
            {
                AppMessageBox.Show(Res("ImportWrongFolder"), Res("ImportFromFolder"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (string.IsNullOrWhiteSpace(settings.FolderBeforeServer))
            {
                settings.FolderBeforeServer = folder; // now later changes can be brought both ways
                _settingsService.SaveSettings();
                OnPropertyChanged(nameof(ShowTransfer));
                OnPropertyChanged(nameof(FolderText));
            }
            Transfer(toServer: true, folder);
        }

        internal static bool IsAgencyFolder(string folder) =>
            !ServerWorkspace.IsServerPath(folder) && System.IO.File.Exists(Path.Combine(folder, "SQLite", "core.db"));

        private void Transfer(bool toServer) => Transfer(toServer, _settingsService.Settings.FolderBeforeServer);

        private void Transfer(bool toServer, string folder)
        {
            if (ServerWorkspace.Current is not { } session)
                return;
            var service = new DataTransferService(session, _settingsService, folder, toServer);
            var window = new Views.DataTransferWindow(new DataTransferViewModel(service, toServer, NameOf(folder), Address, OtherPeople))
            {
                Owner = Application.Current?.MainWindow,
            };
            if (window.ShowDialog() == true && !_workspaceSwitchService.TryRestartApplication(out var error))
                SetStatus(error, true);
        }

        /// <summary>Programs on other PCs that work with the server right now.</summary>
        private System.Collections.Generic.IReadOnlyList<string> OtherPeople() =>
            _connectedClients is not { IsAvailable: true } clients ? [] :
            [.. clients.GetClients()
                .Where(client => client.ClosedAtUtc == null && client.LastSeenAtUtc > DateTime.UtcNow.AddMinutes(-3) && client.MachineName != Environment.MachineName)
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
            if (!AgencyServerClient.TryParseAddress(Address, out var address, out var errorKey))
            {
                SetStatus(Res(errorKey), true);
                return null;
            }

            IsBusy = true;
            SetStatus(Res("DataSourceChecking"), false);
            try
            {
                using var client = new AgencyServerClient(address!);
                var user = await client.LoginAsync(Login.Trim(), Password);
                await client.GetWorkspaceAsync();
                await client.LogoutAsync();
                Address = address!.GetLeftPart(UriPartial.Authority);
                SetStatus(string.Empty, false);
                return user;
            }
            catch (AgencyServerException ex)
            {
                SetStatus(Res(ex.MessageKey), true);
                return null;
            }
            finally
            {
                IsBusy = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        private async Task SwitchAsync(bool useServer)
        {
            var settings = _settingsService.Settings;
            var before = settings.UseServer;
            settings.UseServer = useServer;
            await _settingsService.SaveSettingsImmediate();
            if (_workspaceSwitchService.TryRestartApplication(out var error))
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
