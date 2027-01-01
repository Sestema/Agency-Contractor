using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    public partial class EmployeeDetailsView : UserControl
    {
        public EmployeeDetailsView()
        {
            InitializeComponent();
            PreviewKeyDown += EmployeeDetailsView_PreviewKeyDown;
            Loaded += (_, _) => Focus();
            Focusable = true;
            DataContextChanged += (_, e) =>
            {
                if (e.OldValue is EmployeeDetailsViewModel old)
                    old.ShownAnew -= MarkNew;
                if (e.NewValue is EmployeeDetailsViewModel card)
                    card.ShownAnew += MarkNew;
            };
        }

        // After the new values are on the screen.
        private void MarkNew(IReadOnlySet<string> fields) =>
            Dispatcher.BeginInvoke(() => ChangedMark.Show(this, fields), DispatcherPriority.Loaded);

        private void EmployeeDetailsView_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape)
                return;

            if (DataContext is not EmployeeDetailsViewModel vm)
                return;

            if (vm.TryHandleEscape())
                e.Handled = true;
        }
    }
}
