using System;
using System.Windows.Input;
using Win11DesktopApp.Helpers;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>A new password for a known person: made by the server, or the owner's own.</summary>
    public sealed class PhonePasswordViewModel : ViewModelBase
    {
        private readonly string _login;
        private bool _isOwn;
        private string _password = string.Empty;
        private string _error = string.Empty;

        public PhonePasswordViewModel(string name, string login)
        {
            _login = login;
            Question = string.Format(Res("PhonesPasswordAskFmt"), name);
            SaveCommand = new RelayCommand(_ => Save());
        }

        public string Question { get; }
        public ICommand SaveCommand { get; }
        public event Action? Finished;

        public bool IsOwn
        {
            get => _isOwn;
            set
            {
                if (!SetProperty(ref _isOwn, value))
                    return;
                Error = string.Empty;
                OnPropertyChanged(nameof(IsMade));
            }
        }

        public bool IsMade { get => !IsOwn; set => IsOwn = !value; }

        public string Password
        {
            get => _password;
            set
            {
                if (SetProperty(ref _password, value ?? string.Empty))
                    Error = string.Empty;
            }
        }

        public string Error { get => _error; private set => SetProperty(ref _error, value); }

        /// <summary>What goes to the server; null: it makes one itself.</summary>
        public string? Chosen => IsOwn ? Password : null;

        internal void Save()
        {
            var mistake = IsOwn ? PhonePasswordRule.FindMistake(Password, _login) : string.Empty;
            Error = mistake.Length > 0 ? Res(mistake) : string.Empty;
            if (mistake.Length == 0)
                Finished?.Invoke();
        }
    }
}
