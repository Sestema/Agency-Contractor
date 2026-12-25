using System.Windows;
using System.Windows.Controls;

namespace Win11DesktopApp.Controls
{
    /// <summary>A field for a password with an eye that shows what is written.</summary>
    public partial class PasswordField : UserControl
    {
        public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(PasswordField),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (field, _) => ((PasswordField)field).Show()));
        public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(nameof(Label), typeof(string), typeof(PasswordField));

        public PasswordField() => InitializeComponent();

        public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
        /// <summary>For screen readers.</summary>
        public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }

        /// <summary>Puts the cursor into the field.</summary>
        public void FocusField()
        {
            if (Eye.IsChecked == true)
                Plain.Focus();
            else
                Hidden.Focus();
        }

        private void Show()
        {
            var text = Text ?? string.Empty;
            if (Hidden.Password != text) // setting it moves the cursor to the start
                Hidden.Password = text;
            if (Plain.Text != text)
                Plain.Text = text;
        }

        private void Hidden_Changed(object sender, RoutedEventArgs e) => SetCurrentValue(TextProperty, Hidden.Password);
        private void Plain_Changed(object sender, TextChangedEventArgs e) => SetCurrentValue(TextProperty, Plain.Text);

        private void Eye_Click(object sender, RoutedEventArgs e)
        {
            var isShown = Eye.IsChecked == true;
            Plain.Visibility = isShown ? Visibility.Visible : Visibility.Collapsed;
            Hidden.Visibility = isShown ? Visibility.Collapsed : Visibility.Visible;
            Plain.CaretIndex = Plain.Text.Length;
            FocusField();
        }
    }
}
