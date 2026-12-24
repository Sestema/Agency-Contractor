using System.Windows;
using System.Windows.Input;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    /// <summary>A copy that is being made goes on when the window is closed.</summary>
    public partial class ServerBackupsWindow : Window
    {
        public ServerBackupsWindow(ServerBackupsViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel;
            viewModel.Reopening += Close;
            Closed += (_, _) => viewModel.Reopening -= Close;
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                    Close();
            };
        }
    }
}
