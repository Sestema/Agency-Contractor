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
        }

        private void Password_Changed(object sender, RoutedEventArgs e)
        {
            if (DataContext is DataSourceViewModel viewModel)
                viewModel.Password = ((PasswordBox)sender).Password;
        }
    }
}
