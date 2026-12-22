using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Input;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>A new login or password (or both) for the agency server. On this PC the work goes on, the other PCs must sign in again.</summary>
    public sealed partial class ServerPasswordViewModel : ViewModelBase
    {
        public const int MinLength = 10; // the server checks the same

        private readonly AppSettingsService _settingsService;
        private readonly AgencyServerClient _client;
        private string _login;
        private string _oldPassword = string.Empty;
        private string _newPassword = string.Empty;
        private string _repeated = string.Empty;
        private string _error = string.Empty;
        private bool _isBusy;

        public ServerPasswordViewModel(AppSettingsService settingsService, AgencyServerClient client)
        {
            _settingsService = settingsService;
            _client = client;
            _login = settingsService.Settings.ServerLogin;
            SaveCommand = new AsyncRelayCommand(_ => SaveAsync(), _ => !IsBusy && OldPassword.Length > 0);
        }

        public ICommand SaveCommand { get; }
        public event Action? Finished;

        [GeneratedRegex(@"^[\p{L}\p{N}._@-]{3,40}\z")]
        private static partial Regex LoginRule(); // the same on the server

        public string Login { get => _login; set => SetProperty(ref _login, value ?? string.Empty); }
        private bool IsNewLogin => !string.Equals(Login.Trim(), _settingsService.Settings.ServerLogin.Trim(), StringComparison.OrdinalIgnoreCase);

        /// <summary>None of the three is saved as typed. An empty new password means that the old one stays.</summary>
        public string OldPassword { get => _oldPassword; set => SetProperty(ref _oldPassword, value ?? string.Empty); }
        public string NewPassword { get => _newPassword; set => SetProperty(ref _newPassword, value ?? string.Empty); }
        public string Repeated { get => _repeated; set => SetProperty(ref _repeated, value ?? string.Empty); }
        public string Error { get => _error; private set => SetProperty(ref _error, value); }
        public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }

        private string FindMistake() =>
            IsNewLogin && !LoginRule().IsMatch(Login.Trim()) ? "ServerLoginBad"
            : NewPassword.Length == 0 && Repeated.Length == 0 ? IsNewLogin ? string.Empty : "ServerAccountSame"
            : NewPassword.Length < MinLength ? "ServerPasswordShort"
            : NewPassword != Repeated ? "ServerPasswordNotSame"
            : NewPassword == OldPassword ? "ServerPasswordOld"
            : string.Empty;

        private async Task SaveAsync()
        {
            var mistake = FindMistake();
            Error = mistake.Length > 0 ? Res(mistake) : string.Empty;
            if (mistake.Length > 0)
                return;

            IsBusy = true;
            try
            {
                var login = Login.Trim();
                var password = NewPassword;
                await _client.ChangeAccountAsync(OldPassword, login, password.Length > 0 ? password : null);
                var settings = _settingsService.Settings;
                settings.ServerLogin = login;
                if (password.Length > 0 && !string.IsNullOrEmpty(settings.EncryptedServerPassword)) // only when the user had it remembered
                    settings.EncryptedServerPassword = LocalSecretProtection.Protect(password);
                _settingsService.SaveSettings();
                Finished?.Invoke();
            }
            catch (AgencyServerException ex)
            {
                Error = Res(ex.MessageKey);
            }
            finally
            {
                IsBusy = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }
}
