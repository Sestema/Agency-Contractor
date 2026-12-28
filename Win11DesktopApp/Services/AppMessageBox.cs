using System;
using System.Linq;
using System.Windows;
using Win11DesktopApp.Views;

namespace Win11DesktopApp
{
    /// <summary>
    /// Drop-in replacement for <see cref="MessageBox.Show(string)"/>: same arguments
    /// and results, but shown in the program's themed window. Falls back to the
    /// Windows message box when the program's resources are not loaded yet
    /// (start-up errors, crash handlers).
    /// </summary>
    public static class AppMessageBox
    {
        public static MessageBoxResult Show(string message) =>
            Show(null, message, string.Empty, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);

        public static MessageBoxResult Show(string message, string caption) =>
            Show(null, message, caption, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);

        public static MessageBoxResult Show(string message, string caption, MessageBoxButton buttons) =>
            Show(null, message, caption, buttons, MessageBoxImage.None, MessageBoxResult.None);

        public static MessageBoxResult Show(string message, string caption, MessageBoxButton buttons, MessageBoxImage image) =>
            Show(null, message, caption, buttons, image, MessageBoxResult.None);

        public static MessageBoxResult Show(string message, string caption, MessageBoxButton buttons, MessageBoxImage image,
            MessageBoxResult defaultResult) =>
            Show(null, message, caption, buttons, image, defaultResult);

        public static MessageBoxResult Show(Window? owner, string message, string caption, MessageBoxButton buttons,
            MessageBoxImage image) =>
            Show(owner, message, caption, buttons, image, MessageBoxResult.None);

        public static MessageBoxResult Show(Window? owner, string message, string caption, MessageBoxButton buttons,
            MessageBoxImage image, MessageBoxResult defaultResult)
        {
            var app = Application.Current;
            if (app == null)
                return Native(owner, message, caption, buttons, image, defaultResult);

            if (!app.Dispatcher.CheckAccess())
                return app.Dispatcher.Invoke(() => Show(owner, message, caption, buttons, image, defaultResult));

            if (buttons == MessageBoxButton.YesNoCancel || app.TryFindResource("BtnPrimary") == null)
                return Native(owner, message, caption, buttons, image, defaultResult);

            try
            {
                var dialog = new AppDialogWindow(message, caption, buttons, image, defaultResult);
                var realOwner = owner ?? FindOwner(app);
                if (realOwner != null && !ReferenceEquals(realOwner, dialog))
                    dialog.Owner = realOwner;
                else
                    dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                dialog.ShowDialog();
                return dialog.Result;
            }
            catch (Exception)
            {
                return Native(owner, message, caption, buttons, image, defaultResult);
            }
        }

        /// <summary>Never the splash: it closes as soon as another window opens and would take the message with it, unread.</summary>
        internal static Window? FindOwner(Application app)
        {
            var windows = app.Windows.OfType<Window>().Where(w => w.IsVisible && w.IsLoaded && w is not (AppDialogWindow or SplashWindow)).ToList();
            return windows.FirstOrDefault(w => w.IsActive)
                   ?? (app.MainWindow is { IsVisible: true, IsLoaded: true } and not SplashWindow ? app.MainWindow : null)
                   ?? windows.LastOrDefault();
        }

        private static MessageBoxResult Native(Window? owner, string message, string caption, MessageBoxButton buttons,
            MessageBoxImage image, MessageBoxResult defaultResult) =>
            owner != null
                ? MessageBox.Show(owner, message, caption, buttons, image, defaultResult)
                : MessageBox.Show(message, caption, buttons, image, defaultResult);
    }
}
