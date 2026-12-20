using System.Windows;
using System.Windows.Controls;

namespace Win11DesktopApp.Helpers
{
    /// <summary>
    /// Wiring for the shared "AppWindow" style: the icon glyph shown in the header
    /// and the minimize / maximize / close buttons drawn by the style's template.
    /// </summary>
    public static class WindowAssist
    {
        public static readonly DependencyProperty GlyphProperty = DependencyProperty.RegisterAttached(
            "Glyph", typeof(string), typeof(WindowAssist), new PropertyMetadata(string.Empty));

        public static string GetGlyph(DependencyObject d) => (string)d.GetValue(GlyphProperty);
        public static void SetGlyph(DependencyObject d, string value) => d.SetValue(GlyphProperty, value);

        public static readonly DependencyProperty HeaderButtonsProperty = DependencyProperty.RegisterAttached(
            "HeaderButtons", typeof(bool), typeof(WindowAssist), new PropertyMetadata(false, OnHeaderButtonsChanged));

        public static bool GetHeaderButtons(DependencyObject d) => (bool)d.GetValue(HeaderButtonsProperty);
        public static void SetHeaderButtons(DependencyObject d, bool value) => d.SetValue(HeaderButtonsProperty, value);

        private static void OnHeaderButtonsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not Window window || e.NewValue is not true) return;
            // Template parts exist only after the template is applied, so hook buttons
            // by their routed Click instead of looking them up by name.
            window.AddHandler(Button.ClickEvent, new RoutedEventHandler(OnHeaderClick));
        }

        private static void OnHeaderClick(object sender, RoutedEventArgs e)
        {
            if (sender is not Window window || e.OriginalSource is not FrameworkElement source) return;
            switch (source.Name)
            {
                case "PART_WindowClose":
                    e.Handled = true;
                    window.Close();
                    break;
                case "PART_WindowMinimize":
                    e.Handled = true;
                    window.WindowState = WindowState.Minimized;
                    break;
                case "PART_WindowMaximize":
                    e.Handled = true;
                    window.WindowState = window.WindowState == WindowState.Maximized
                        ? WindowState.Normal
                        : WindowState.Maximized;
                    break;
            }
        }
    }
}
