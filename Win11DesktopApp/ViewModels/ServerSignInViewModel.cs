using System;
using System.Threading.Tasks;
using System.Windows.Input;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>
    /// The sign-in to the agency server when the program starts. The same window appears over the program when the
    /// connection is lost or the sign-in has ended.
    /// </summary>
    public sealed class ServerSignInViewModel : ViewModelBase
    {
        private readonly AppSettingsService _settingsService;
        private readonly Func<Uri, AgencyServerClient> _createClient;
        private readonly ServerSession? _lostSession;
        private string _login;
        private string _password = string.Empty;
        private string _error = string.Empty;
        private bool _rememberPassword;
        private bool _isBusy;
        private bool _needsPassword = true;

        /// <summary>At the start of the program.</summary>
        public ServerSignInViewModel(AppSettingsService settingsService, Func<Uri, AgencyServerClient>? createClient = null)
        {
            _settingsService = settingsService;
            _createClient = createClient ?? (address => new AgencyServerClient(address));
            _login = settingsService.Settings.ServerLogin;
            _password = LocalSecretProtection.Unprotect(settingsService.Settings.EncryptedServerPassword);
            _rememberPassword = _password.Length > 0;
            ContinueCommand = new AsyncRelayCommand(_ => ContinueAsync(), _ => CanContinue);
            UseFolderCommand = new RelayCommand(_ => Finished?.Invoke(), _ => !IsBusy);
        }

        /// <summary>While the program works.</summary>
        public ServerSignInViewModel(AppSettingsService settingsService, ServerSession lostSession, string messageKey, ICommand useFolderCommand)
            : this(settingsService)
        {
            _lostSession = lostSession;
            UseFolderCommand = useFolderCommand;
            ShowError(messageKey);
        }

        public ICommand ContinueCommand { get; }
        public ICommand UseFolderCommand { get; }

        /// <summary>The window may close: signed in, connected again, or going back to the folder.</summary>
        public event Action? Finished;

        /// <summary>The new connection; null when the folder was chosen.</summary>
        public ServerSession? Session { get; private set; }

        public string ServerAddress => _lostSession != null
            ? _lostSession.Client.Address.GetLeftPart(UriPartial.Authority)
            : string.Join(" · ", ServerAddresses.Of(_settingsService.Settings));
        public string Title => Res(NeedsPassword ? "ServerSignInTitle" : "ServerLostTitle");
        public string ContinueText => Res(NeedsPassword ? IsBusy ? "ServerSigningIn" : "ServerSignIn" : "ServerRetry");

        public string Login { get => _login; set => SetProperty(ref _login, value ?? string.Empty); }

        /// <summary>Saved, encrypted, only after a sign-in that worked and only with <see cref="RememberPassword"/>.</summary>
        public string Password { get => _password; set => SetProperty(ref _password, value ?? string.Empty); }

        public bool RememberPassword
        {
            get => _rememberPassword;
            set
            {
                if (SetProperty(ref _rememberPassword, value) && !value)
                    KeepPassword(string.Empty); // forgotten at once, not only after the next sign-in
            }
        }

        /// <summary>At the start the folder is for one run; from a working program it disconnects the server.</summary>
        public string UseFolderText => Res(_lostSession == null ? "ServerStartFromFolder" : "DataSourceUseFolder");

        public string Error { get => _error; private set => SetProperty(ref _error, value); }

        public bool NeedsPassword
        {
            get => _needsPassword;
            private set
            {
                if (!SetProperty(ref _needsPassword, value))
                    return;
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(ContinueText));
            }
        }

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetProperty(ref _isBusy, value))
                    OnPropertyChanged(nameof(ContinueText));
            }
        }

        private bool CanContinue => !IsBusy && (!NeedsPassword || (!string.IsNullOrWhiteSpace(Login) && Password.Length > 0));

        /// <summary>A lost connection comes back by itself; a password must be typed.</summary>
        public Task RetryQuietlyAsync() => _lostSession != null && !NeedsPassword && !IsBusy ? ContinueAsync() : Task.CompletedTask;

        private async Task ContinueAsync()
        {
            IsBusy = true;
            try
            {
                if (_lostSession != null)
                    await _lostSession.ReconnectAsync(Login.Trim(), NeedsPassword ? Password : null);
                else
                    Session = await OpenAsync();

                if (_settingsService.Settings.ServerLogin != Login.Trim())
                {
                    _settingsService.Settings.ServerLogin = Login.Trim();
                    _settingsService.SaveSettings();
                }
                if (NeedsPassword)
                    KeepPassword(RememberPassword ? Password : string.Empty);
                if (!RememberPassword)
                    Password = string.Empty;
                Error = string.Empty;
                Finished?.Invoke();
            }
            catch (AgencyServerException ex)
            {
                if (ex.MessageKey == "ServerErrorWrongPassword")
                {
                    KeepPassword(string.Empty);
                    Password = string.Empty;
                }
                ShowError(ex.MessageKey);
            }
            finally
            {
                IsBusy = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        private void KeepPassword(string password)
        {
            var settings = _settingsService.Settings;
            if (LocalSecretProtection.Unprotect(settings.EncryptedServerPassword) == password)
                return;
            settings.EncryptedServerPassword = LocalSecretProtection.Protect(password);
            _settingsService.SaveSettings();
        }

        private async Task<ServerSession> OpenAsync()
        {
            var client = _createClient(await ServerAddresses.FindAsync(ServerAddresses.Of(_settingsService.Settings), _createClient));
            try
            {
                return await ServerSession.OpenAsync(client, Login.Trim(), Password, _settingsService.Settings.ServerFolderId, _settingsService.Settings.ServerFolderName);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        private void ShowError(string messageKey)
        {
            if (_lostSession != null)
                NeedsPassword = messageKey is AgencyServerException.LoginNeededKey or "ServerErrorWrongPassword" or "ServerErrorTooManyTries" or "ServerErrorOwnerOnly" or "ServerErrorNotOnPc";
            Error = Res(_lostSession != null && messageKey == "ServerErrorNoConnection" ? "ServerLostHint" : messageKey);
            if (_lostSession != null && !NeedsPassword && ServerAddresses.Of(_settingsService.Settings).Count > 1)
                Error += " " + Res("ServerLostOtherNetwork"); // the other address is looked for only at the start
        }
    }
}
