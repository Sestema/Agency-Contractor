using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    /// <summary>DialogResult is true when the program can go on: with the server or with the folder.</summary>
    public partial class ServerAccountsWindow : Window
    {
        private readonly ServerAccountsViewModel _viewModel;

        public ServerAccountsWindow(ServerAccountsViewModel viewModel)
        {
            InitializeComponent();
            DataContext = _viewModel = viewModel;
            _viewModel.Finished += () =>
            {
                if (IsVisible) // the sign-in may end after the window was closed
                    DialogResult = true;
            };
            _viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ServerAccountsViewModel.Password) && _viewModel.Password.Length == 0)
                    PasswordInput.Clear();
                else if (e.PropertyName == nameof(ServerAccountsViewModel.Page))
                    Dispatcher.BeginInvoke(FocusFirst, DispatcherPriority.Input);
            };
            Loaded += async (_, _) =>
            {
                FocusFirst();
                await _viewModel.StartAsync();
            };
        }

        private void FocusFirst()
        {
            var first = _viewModel switch
            {
                { IsNew: true } => AddressBox,
                { IsSignIn: true, Login.Length: 0 } => LoginBox,
                { IsSignIn: true } => (UIElement)PasswordInput,
                { IsEdit: true } => NameBox,
                { IsNewFolder: true } => NewFolderBox,
                _ => null,
            };
            if (first != null)
                Keyboard.Focus(first);
        }

        private void Password_Changed(object sender, RoutedEventArgs e) => _viewModel.Password = ((PasswordBox)sender).Password;
    }
}
