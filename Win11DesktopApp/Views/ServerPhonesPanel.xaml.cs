using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    /// <summary>Asks the server again every 15 seconds, but only while it is on the screen.</summary>
    public partial class ServerPhonesPanel : UserControl
    {
        public ServerPhonesPanel()
        {
            InitializeComponent();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            timer.Tick += (_, _) => Refresh();
            IsVisibleChanged += (_, _) =>
            {
                timer.IsEnabled = IsVisible;
                if (IsVisible)
                    Refresh();
            };
            Unloaded += (_, _) => timer.Stop();
            Loaded += (_, _) => timer.IsEnabled = IsVisible;
        }

        private void Refresh()
        {
            if (DataContext is ServerPhonesViewModel phones)
                _ = phones.RefreshAsync();
        }

        private void Menu_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { ContextMenu: { } menu } button)
                return;
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }
}
