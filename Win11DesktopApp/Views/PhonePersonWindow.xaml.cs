using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    public partial class PhonePersonWindow : Window
    {
        public PhonePersonWindow(PhonePersonViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel;
            FitStep();
            viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PhonePersonViewModel.IsForm))
                    Dispatcher.BeginInvoke(FitStep, DispatcherPriority.Loaded); // after the new height: in the same moment the old width would come back
            };
            viewModel.Finished += () =>
            {
                if (IsVisible) // the answer may come after the window was closed
                    DialogResult = true;
            };
            Loaded += (_, _) =>
            {
                if (viewModel.IsForm)
                    NameBox.Focus();
            };
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                    Close();
            };
        }

        /// <summary>The ticks need two columns, the QR code only one; the middle of the window stays where it is.</summary>
        private void FitStep()
        {
            var width = ((PhonePersonViewModel)DataContext).IsForm ? 860 : 480;
            var before = Width;
            SizeToContent = SizeToContent.Manual; // while the height follows the content, Windows gives the old width back
            Width = width;
            SizeToContent = SizeToContent.Height;
            if (IsLoaded)
                Left += (before - width) / 2;
        }

        private void Copy_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(((PhonePersonViewModel)DataContext).PcText);
                Services.ToastService.Instance.Success(Application.Current.TryFindResource("PhonesCopied") as string ?? string.Empty);
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                // Another program holds the clipboard; the fields can still be copied one by one.
            }
        }

        private void Done_Click(object sender, RoutedEventArgs e) => Close();
    }
}
