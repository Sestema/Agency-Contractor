using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    public partial class ProblemsView : UserControl
    {
        public ProblemsView()
        {
            InitializeComponent();
        }

        // The list is edited in place, so without this the other tab would open somewhere in the middle.
        private void Tab_Click(object sender, RoutedEventArgs e) =>
            (ProblemList.Template.FindName("ListScroll", ProblemList) as ScrollViewer)?.ScrollToTop();

        // One click opens the file. Handled always, so a double click does not open it twice nor the card behind it.
        private void Document_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (e.ClickCount == 1 && (sender as FrameworkElement)?.DataContext is DocumentExpiryInfo document)
                (DataContext as ProblemsViewModel)?.OpenDocumentCommand.Execute(document);
        }

        private void EmployeeCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2 && sender is FrameworkElement fe && fe.DataContext is EmployeeProblemGroup group)
            {
                var vm = DataContext as ProblemsViewModel;
                vm?.OpenEmployeeCommand.Execute(group);
                e.Handled = true;
            }
        }
    }
}
