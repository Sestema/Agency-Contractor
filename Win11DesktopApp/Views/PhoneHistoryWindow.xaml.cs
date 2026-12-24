using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    public partial class PhoneHistoryWindow : Window
    {
        public PhoneHistoryWindow(string title, IReadOnlyList<PhoneActionLine> lines)
        {
            InitializeComponent();
            Title = title;
            List.ItemsSource = lines;
            Empty.Visibility = lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                    Close();
            };
        }
    }
}
