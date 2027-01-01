using System.Windows;
using System.Windows.Controls;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    public partial class DataSourceCard : UserControl
    {
        public DataSourceCard()
        {
            InitializeComponent();
            IsVisibleChanged += async (_, _) =>
            {
                if (!IsVisible || DataContext is not DataSourceViewModel viewModel)
                    return;
                viewModel.FillAccounts();
                await System.Threading.Tasks.Task.WhenAll(viewModel.Folders.RefreshAsync(), viewModel.RefreshPcsAsync(), viewModel.Errors.RefreshAsync(), viewModel.OldPrograms.RefreshAsync());
            };
            PasswordInput.IsVisibleChanged += (_, _) => PasswordInput.Clear();
        }

        private void Password_Changed(object sender, RoutedEventArgs e)
        {
            if (DataContext is DataSourceViewModel viewModel)
                viewModel.Password = ((PasswordBox)sender).Password;
        }
    }
}
