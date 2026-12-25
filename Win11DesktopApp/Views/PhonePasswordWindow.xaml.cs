using System.Windows;
using System.Windows.Threading;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    public partial class PhonePasswordWindow : Window
    {
        public PhonePasswordWindow(PhonePasswordViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel;
            viewModel.Finished += () => DialogResult = true;
            viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PhonePasswordViewModel.IsOwn) && viewModel.IsOwn)
                    Dispatcher.BeginInvoke(Field.FocusField, DispatcherPriority.Input); // after the field is on the screen
            };
        }
    }
}
