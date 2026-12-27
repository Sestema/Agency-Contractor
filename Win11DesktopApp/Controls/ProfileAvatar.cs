using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Win11DesktopApp.Controls
{
    /// <summary>The icons somebody can choose for themselves. The server and the phone know them by the same words.</summary>
    public static class ProfileIcons
    {
        private static readonly Dictionary<string, ImageSource> Loaded = [];

        public static IReadOnlyList<string> Names { get; } =
        [
            "fox", "manager", "robot", "panda", "builder", "owl", "astronaut", "cat", "director", "lion", "ninja", "koala", "welder", "penguin", "chef", "alien", "bear", "captain", "dog", "accountant",
            "tiger", "medic", "frog", "pirate", "wolf", "detective", "rabbit", "monster", "operator", "avocado", "viking", "duck", "king", "coffee", "piglet", "dragon", "cactus", "dumpling", "ghost", "rocket",
        ];

        /// <summary>False also for an icon of a newer program.</summary>
        public static bool IsKnown(string? name) => name != null && Names.Contains(name);

        internal static ImageSource? Find(string? name)
        {
            if (!IsKnown(name))
                return null;
            if (Loaded.TryGetValue(name!, out var known))
                return known;
            var picture = new BitmapImage(new Uri($"pack://application:,,,/Win11DesktopApp;component/Resources/ProfileIcons/{name}.png"));
            picture.Freeze();
            return Loaded[name!] = picture;
        }

        internal static string LetterOf(string? name) =>
            string.IsNullOrWhiteSpace(name) ? "?" : StringInfo.GetNextTextElement(name.Trim()).ToUpper(CultureInfo.CurrentCulture);
    }

    /// <summary>A person: the chosen icon, or a circle with the letters when there is none.</summary>
    public sealed class ProfileAvatar : Grid
    {
        public static readonly DependencyProperty IconProperty = DependencyProperty.Register(nameof(Icon), typeof(string), typeof(ProfileAvatar), new PropertyMetadata(null, Changed));
        /// <summary>The first letter of it is shown.</summary>
        public static readonly DependencyProperty PersonProperty = DependencyProperty.Register(nameof(Person), typeof(string), typeof(ProfileAvatar), new PropertyMetadata(null, Changed));
        /// <summary>Shown as they are, instead of the first letter.</summary>
        public static readonly DependencyProperty LettersProperty = DependencyProperty.Register(nameof(Letters), typeof(string), typeof(ProfileAvatar), new PropertyMetadata(null, Changed));

        private readonly Border _circle = new();
        private readonly TextBlock _letters = new() { FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        private readonly Image _picture = new() { Stretch = Stretch.Uniform };

        public ProfileAvatar()
        {
            _circle.SetResourceReference(Border.BackgroundProperty, "AccentLightBrush");
            _letters.SetResourceReference(TextBlock.ForegroundProperty, "AccentDarkBrush");
            RenderOptions.SetBitmapScalingMode(_picture, BitmapScalingMode.HighQuality);
            _circle.Child = _letters;
            Children.Add(_circle);
            Children.Add(_picture);
            SizeChanged += (_, size) =>
            {
                _circle.CornerRadius = new CornerRadius(size.NewSize.Height / 2);
                _letters.FontSize = Math.Max(9, size.NewSize.Height * 0.38);
            };
            Show();
        }

        public string? Icon { get => (string?)GetValue(IconProperty); set => SetValue(IconProperty, value); }
        public string? Person { get => (string?)GetValue(PersonProperty); set => SetValue(PersonProperty, value); }
        public string? Letters { get => (string?)GetValue(LettersProperty); set => SetValue(LettersProperty, value); }

        internal bool HasPicture => _picture.Source != null;
        internal string ShownLetters => _letters.Text;

        private static void Changed(DependencyObject avatar, DependencyPropertyChangedEventArgs e) => ((ProfileAvatar)avatar).Show();

        private void Show()
        {
            _picture.Source = ProfileIcons.Find(Icon);
            _circle.Visibility = _picture.Source == null ? Visibility.Visible : Visibility.Collapsed;
            _letters.Text = Letters ?? ProfileIcons.LetterOf(Person);
        }
    }

    /// <summary>True when all the values are the same text: the icon in the list that is the chosen one.</summary>
    public sealed class SameTextConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) => values.Length > 1 && values[0] is string first && values.All(value => value as string == first);

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
