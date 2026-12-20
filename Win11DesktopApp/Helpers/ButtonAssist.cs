using System.Windows;

namespace Win11DesktopApp.Helpers
{
    /// <summary>
    /// Extra settings for the shared button styles in Resources/ButtonStyles.xaml:
    /// the corner radius and whether a segment button is the selected one.
    /// </summary>
    public static class ButtonAssist
    {
        public static readonly DependencyProperty CornerRadiusProperty =
            DependencyProperty.RegisterAttached(
                "CornerRadius",
                typeof(CornerRadius),
                typeof(ButtonAssist),
                new FrameworkPropertyMetadata(new CornerRadius(6)));

        public static CornerRadius GetCornerRadius(DependencyObject element) =>
            (CornerRadius)element.GetValue(CornerRadiusProperty);

        public static void SetCornerRadius(DependencyObject element, CornerRadius value) =>
            element.SetValue(CornerRadiusProperty, value);

        public static readonly DependencyProperty IsActiveProperty =
            DependencyProperty.RegisterAttached(
                "IsActive",
                typeof(bool),
                typeof(ButtonAssist),
                new FrameworkPropertyMetadata(false));

        public static bool GetIsActive(DependencyObject element) =>
            (bool)element.GetValue(IsActiveProperty);

        public static void SetIsActive(DependencyObject element, bool value) =>
            element.SetValue(IsActiveProperty, value);
    }
}
