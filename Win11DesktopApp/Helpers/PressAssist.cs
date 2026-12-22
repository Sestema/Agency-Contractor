using System.Windows;
using System.Windows.Input;

namespace Win11DesktopApp.Helpers
{
    /// <summary>
    /// Gives a plain element (a Border used as a button) an IsPressed state for style triggers.
    /// Set PressAssist.Track="True"; it never handles the mouse events, so clicks work as before.
    /// </summary>
    public static class PressAssist
    {
        public static readonly DependencyProperty TrackProperty = DependencyProperty.RegisterAttached(
            "Track", typeof(bool), typeof(PressAssist), new PropertyMetadata(false, OnTrackChanged));

        public static void SetTrack(DependencyObject element, bool value) => element.SetValue(TrackProperty, value);
        public static bool GetTrack(DependencyObject element) => (bool)element.GetValue(TrackProperty);

        public static readonly DependencyProperty IsPressedProperty = DependencyProperty.RegisterAttached(
            "IsPressed", typeof(bool), typeof(PressAssist), new PropertyMetadata(false));

        public static void SetIsPressed(DependencyObject element, bool value) => element.SetValue(IsPressedProperty, value);
        public static bool GetIsPressed(DependencyObject element) => (bool)element.GetValue(IsPressedProperty);

        private static void OnTrackChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not UIElement element) return;

            element.PreviewMouseLeftButtonDown -= OnDown;
            element.PreviewMouseLeftButtonUp -= OnReleased;
            element.MouseLeave -= OnLeave;

            if (e.NewValue is true)
            {
                element.PreviewMouseLeftButtonDown += OnDown;
                element.PreviewMouseLeftButtonUp += OnReleased;
                element.MouseLeave += OnLeave;
            }
        }

        private static void OnDown(object sender, MouseButtonEventArgs e) => SetIsPressed((DependencyObject)sender, true);
        private static void OnReleased(object sender, MouseButtonEventArgs e) => SetIsPressed((DependencyObject)sender, false);
        private static void OnLeave(object sender, MouseEventArgs e) => SetIsPressed((DependencyObject)sender, false);
    }
}
