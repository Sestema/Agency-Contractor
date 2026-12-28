using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Win11DesktopApp.Helpers;

namespace Win11DesktopApp.Views
{
    public partial class CardControl : UserControl
    {
        public CardControl()
        {
            MenuTilePalette.EnsureApplied();
            InitializeComponent();
        }

        public static readonly DependencyProperty TitleProperty =
            DependencyProperty.Register("Title", typeof(string), typeof(CardControl), new PropertyMetadata(string.Empty));

        public string Title
        {
            get { return (string)GetValue(TitleProperty); }
            set { SetValue(TitleProperty, value); }
        }

        /// <summary>Tile id; selects the icon and the theme-dependent hover colour.</summary>
        public static readonly DependencyProperty TileIdProperty =
            DependencyProperty.Register("TileId", typeof(string), typeof(CardControl),
                new PropertyMetadata(string.Empty, OnTileIdChanged));

        public string TileId
        {
            get { return (string)GetValue(TileIdProperty); }
            set { SetValue(TileIdProperty, value); }
        }

        private static void OnTileIdChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not CardControl card || e.NewValue is not string id || id.Length == 0)
                return;

            card.SetResourceReference(IconGradientProperty, MenuTilePalette.GradientKey(id));
            card.SetResourceReference(TileSurfaceProperty, MenuTilePalette.SurfaceKey(id));
            card.SetResourceReference(TileSurfaceBorderProperty, MenuTilePalette.SurfaceBorderKey(id));
            card.SetResourceReference(TitleTintProperty, MenuTilePalette.TitleKey(id));
        }

        /// <summary>Pastel fill of the tile in pastel themes; null means the normal card background.</summary>
        public static readonly DependencyProperty TileSurfaceProperty =
            DependencyProperty.Register("TileSurface", typeof(Brush), typeof(CardControl), new PropertyMetadata(null));

        public Brush? TileSurface
        {
            get { return (Brush?)GetValue(TileSurfaceProperty); }
            set { SetValue(TileSurfaceProperty, value); }
        }

        public static readonly DependencyProperty TileSurfaceBorderProperty =
            DependencyProperty.Register("TileSurfaceBorder", typeof(Brush), typeof(CardControl), new PropertyMetadata(null));

        public Brush? TileSurfaceBorder
        {
            get { return (Brush?)GetValue(TileSurfaceBorderProperty); }
            set { SetValue(TileSurfaceBorderProperty, value); }
        }

        /// <summary>Title colour in pastel themes; null means the theme text colour.</summary>
        public static readonly DependencyProperty TitleTintProperty =
            DependencyProperty.Register("TitleTint", typeof(Brush), typeof(CardControl), new PropertyMetadata(null));

        public Brush? TitleTint
        {
            get { return (Brush?)GetValue(TitleTintProperty); }
            set { SetValue(TitleTintProperty, value); }
        }

        public static readonly DependencyProperty CommandProperty =
            DependencyProperty.Register("Command", typeof(ICommand), typeof(CardControl), new PropertyMetadata(null));

        public ICommand Command
        {
            get { return (ICommand)GetValue(CommandProperty); }
            set { SetValue(CommandProperty, value); }
        }

        public static readonly DependencyProperty BadgeCountProperty =
            DependencyProperty.Register("BadgeCount", typeof(int), typeof(CardControl), new PropertyMetadata(0));

        public int BadgeCount
        {
            get { return (int)GetValue(BadgeCountProperty); }
            set { SetValue(BadgeCountProperty, value); }
        }

        /// <summary>The program works without data: the card stays in its place but opens nothing.</summary>
        public static readonly DependencyProperty IsClosedProperty =
            DependencyProperty.Register("IsClosed", typeof(bool), typeof(CardControl), new PropertyMetadata(false));

        public bool IsClosed
        {
            get { return (bool)GetValue(IsClosedProperty); }
            set { SetValue(IsClosedProperty, value); }
        }

        public static readonly DependencyProperty IconGradientProperty =
            DependencyProperty.Register("IconGradient", typeof(Brush), typeof(CardControl),
                new PropertyMetadata(new SolidColorBrush(Color.FromRgb(0, 120, 212))));

        public Brush IconGradient
        {
            get { return (Brush)GetValue(IconGradientProperty); }
            set { SetValue(IconGradientProperty, value); }
        }
    }
}
