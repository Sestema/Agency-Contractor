using System.Windows;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    /// <summary>DialogResult is true when the password was changed.</summary>
    public partial class ServerPasswordWindow : Window
    {
        private readonly ServerPasswordViewModel _viewModel;

        public ServerPasswordWindow(ServerPasswordViewModel viewModel)
        {
            InitializeComponent();
            DataContext = _viewModel = viewModel;
            _viewModel.Finished += () =>
            {
                if (IsVisible) // the answer may come after the window was closed
                    DialogResult = true;
            };
            Loaded += (_, _) => OldBox.Focus();
        }

        private void Password_Changed(object sender, RoutedEventArgs e)
        {
            _viewModel.OldPassword = OldBox.Password;
            _viewModel.NewPassword = NewBox.Password;
            _viewModel.Repeated = RepeatBox.Password;
        }
    }
}
