using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    /// <summary>DialogResult is true when the program can go on: with the server or with the folder.</summary>
    public partial class ServerSignInWindow : Window
    {
        private readonly ServerSignInViewModel _viewModel;
        private readonly DispatcherTimer _retry = new() { Interval = TimeSpan.FromSeconds(5) };

        public ServerSignInWindow(ServerSignInViewModel viewModel)
        {
            InitializeComponent();
            DataContext = _viewModel = viewModel;
            _viewModel.Finished += () =>
            {
                if (IsVisible) // a retry may end after the window was closed
                    DialogResult = true;
            };
            _viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ServerSignInViewModel.Password) && _viewModel.Password.Length == 0)
                    PasswordInput.Clear();
            };
            _retry.Tick += async (_, _) => await _viewModel.RetryQuietlyAsync();
            PasswordInput.Password = _viewModel.Password; // a remembered one: only "Sign in" is left to press
            Loaded += (_, _) =>
            {
                if (_viewModel.Password.Length > 0)
                    ContinueButton.Focus();
                else if (string.IsNullOrEmpty(_viewModel.Login))
                    LoginBox.Focus();
                else
                    PasswordInput.Focus();
                _retry.Start();
            };
            Closed += (_, _) => _retry.Stop();
        }

        private void Password_Changed(object sender, RoutedEventArgs e) => _viewModel.Password = ((PasswordBox)sender).Password;

        private void CloseProgram_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    }
}
