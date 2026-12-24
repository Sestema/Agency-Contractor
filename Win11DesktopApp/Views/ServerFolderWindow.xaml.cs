using System.Windows;
using System.Windows.Controls;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    /// <summary>DialogResult is true when the server did what was asked.</summary>
    public partial class ServerFolderWindow : Window
    {
        private readonly ServerFolderDialogViewModel _viewModel;

        public ServerFolderWindow(ServerFolderDialogViewModel viewModel)
        {
            InitializeComponent();
            DataContext = _viewModel = viewModel;
            if (viewModel.IsDanger)
                ActionButton.SetResourceReference(StyleProperty, "BtnDangerFilled");
            var isFinished = false;
            _viewModel.Finished += () =>
            {
                isFinished = true;
                if (IsVisible) // the answer may come after the window was closed
                    DialogResult = true;
            };
            Loaded += (_, _) =>
            {
                if (!viewModel.NeedsName)
                {
                    PasswordField.Focus();
                    return;
                }
                NameBox.Focus();
                NameBox.SelectAll();
            };
            Closing += (_, e) => e.Cancel = viewModel.MustWait && !isFinished;
        }

        private void Password_Changed(object sender, RoutedEventArgs e) => _viewModel.Password = ((PasswordBox)sender).Password;
    }
}
