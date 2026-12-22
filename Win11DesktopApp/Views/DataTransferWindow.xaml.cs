using System.ComponentModel;
using System.Windows;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    /// <summary>DialogResult is true when the program has to start again with the new data.</summary>
    public partial class DataTransferWindow : Window
    {
        private readonly DataTransferViewModel _viewModel;

        public DataTransferWindow(DataTransferViewModel viewModel)
        {
            InitializeComponent();
            DataContext = _viewModel = viewModel;
            Loaded += async (_, _) => await _viewModel.CompareAsync();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_viewModel.IsMoving)
                e.Cancel = true;
            else
                _viewModel.Cancel();
            // Old lists of the program must not stay on the screen, also when the window is closed with the cross.
            if (!e.Cancel && _viewModel.NeedsRestart && DialogResult != true)
                DialogResult = true;
            base.OnClosing(e);
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
        private void Restart_Click(object sender, RoutedEventArgs e) => Close();
    }
}
