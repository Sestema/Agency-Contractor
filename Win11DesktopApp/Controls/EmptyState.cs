using System.Windows;
using System.Windows.Controls;

namespace Win11DesktopApp.Controls
{
    /// <summary>
    /// Shared "nothing here" block: icon in a circle, title, description and optional
    /// action buttons (the Content). Looks come from the implicit style in App.xaml.
    /// </summary>
    public class EmptyState : ContentControl
    {
        static EmptyState()
        {
            DefaultStyleKeyProperty.OverrideMetadata(typeof(EmptyState), new FrameworkPropertyMetadata(typeof(EmptyState)));
        }

        public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
            nameof(Glyph), typeof(string), typeof(EmptyState), new PropertyMetadata("\uE8B7"));

        public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
            nameof(Title), typeof(string), typeof(EmptyState), new PropertyMetadata(string.Empty));

        public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
            nameof(Description), typeof(string), typeof(EmptyState), new PropertyMetadata(string.Empty));

        public static readonly DependencyProperty GlyphBrushProperty = DependencyProperty.Register(
            nameof(GlyphBrush), typeof(System.Windows.Media.Brush), typeof(EmptyState), new PropertyMetadata(null));

        /// <summary>Optional icon colour (e.g. green for "all clear"); grey when not set.</summary>
        public System.Windows.Media.Brush? GlyphBrush { get => (System.Windows.Media.Brush?)GetValue(GlyphBrushProperty); set => SetValue(GlyphBrushProperty, value); }

        public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
            nameof(IsCompact), typeof(bool), typeof(EmptyState), new PropertyMetadata(false));

        public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
        public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
        public string Description { get => (string)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }

        /// <summary>Smaller variant for a block inside a card or list.</summary>
        public bool IsCompact { get => (bool)GetValue(IsCompactProperty); set => SetValue(IsCompactProperty, value); }
    }

    /// <summary>
    /// Shared loading block: a moving accent line with a text. Card variant for a whole
    /// screen, inline variant (IsInline) for a row.
    /// </summary>
    public class LoadingState : Control
    {
        static LoadingState()
        {
            DefaultStyleKeyProperty.OverrideMetadata(typeof(LoadingState), new FrameworkPropertyMetadata(typeof(LoadingState)));
        }

        public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
            nameof(Text), typeof(string), typeof(LoadingState), new PropertyMetadata(string.Empty));

        public static readonly DependencyProperty SubTextProperty = DependencyProperty.Register(
            nameof(SubText), typeof(string), typeof(LoadingState), new PropertyMetadata(string.Empty));

        public static readonly DependencyProperty IsInlineProperty = DependencyProperty.Register(
            nameof(IsInline), typeof(bool), typeof(LoadingState), new PropertyMetadata(false));

        public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
        public string SubText { get => (string)GetValue(SubTextProperty); set => SetValue(SubTextProperty, value); }
        public bool IsInline { get => (bool)GetValue(IsInlineProperty); set => SetValue(IsInlineProperty, value); }
    }
}
