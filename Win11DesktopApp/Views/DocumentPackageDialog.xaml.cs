using System;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Win11DesktopApp.Views
{
    public partial class DocumentPackageDialog : UserControl
    {
        public DocumentPackageDialog()
        {
            InitializeComponent();
            People.SelectionChanged += (_, _) =>
            {
                DocumentsScroll.ScrollToTop();
                ShowSelected(focus: false);
            };
            // The arrows walk through the people as soon as the window is open.
            People.IsVisibleChanged += (_, _) => ShowSelected(focus: true);
        }

        private void ShowSelected(bool focus)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (!People.IsVisible || People.SelectedItem == null)
                    return;

                People.ScrollIntoView(People.SelectedItem);
                if (focus && People.ItemContainerGenerator.ContainerFromItem(People.SelectedItem) is ListBoxItem item)
                    item.Focus();
            }));
        }
    }
}
