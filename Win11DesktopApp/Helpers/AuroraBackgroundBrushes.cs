using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Win11DesktopApp.Helpers
{
    /// <summary>
    /// Page background of the "Aurora" theme: a calm blue base with soft sky, lilac and mint glows.
    /// Baked once into a bitmap (like the Agency Teal background) so scrolling stays smooth.
    /// </summary>
    public static class AuroraBackgroundBrushes
    {
        private const int BakeWidth = 1920;
        private const int BakeHeight = 1080;
        private const string PageBackgroundKey = "PageBackgroundBrush";

        private static Brush? _pageBackgroundBrush;

        public static void ApplyToResources(ResourceDictionary? resources = null)
        {
            resources ??= Application.Current.Resources;
            resources[PageBackgroundKey] = GetPageBackgroundBrush();
        }

        public static void ClearOverrides(ResourceDictionary? resources = null)
        {
            resources ??= Application.Current.Resources;
            resources.Remove(PageBackgroundKey);
        }

        private static Brush GetPageBackgroundBrush()
        {
            if (_pageBackgroundBrush != null)
                return _pageBackgroundBrush;

            _pageBackgroundBrush = Bake(CreateDrawingBrush());
            return _pageBackgroundBrush;
        }

        private static DrawingBrush CreateDrawingBrush()
        {
            var group = new DrawingGroup();

            var baseGradient = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            baseGradient.GradientStops.Add(new GradientStop(Color.FromRgb(0xDC, 0xE6, 0xF5), 0));
            baseGradient.GradientStops.Add(new GradientStop(Color.FromRgb(0xDF, 0xE2, 0xF4), 0.55));
            baseGradient.GradientStops.Add(new GradientStop(Color.FromRgb(0xDC, 0xE8, 0xF0), 1));
            AddLayer(group, baseGradient);

            // Wide, soft glows: sky top-left, lilac top-right, mint at the bottom, a light veil in the middle.
            AddLayer(group, Glow(new Point(0.0, 0.0), 0.75, 0.70, Color.FromRgb(0xC6, 0xE8, 0xF7)));
            AddLayer(group, Glow(new Point(1.0, 0.05), 0.65, 0.70, Color.FromRgb(0xE4, 0xD8, 0xF8)));
            AddLayer(group, Glow(new Point(0.5, 1.08), 0.85, 0.60, Color.FromRgb(0xCD, 0xEE, 0xE3)));
            AddLayer(group, Glow(new Point(0.5, 0.42), 0.55, 0.45, Color.FromRgb(0xF3, 0xF6, 0xFD), 0x80));

            group.Freeze();
            return new DrawingBrush(group)
            {
                Stretch = Stretch.UniformToFill,
                Viewport = new Rect(0, 0, 1, 1),
                ViewportUnits = BrushMappingMode.RelativeToBoundingBox
            };
        }

        private static RadialGradientBrush Glow(Point center, double radiusX, double radiusY, Color color, byte alpha = 0xFF)
        {
            var brush = new RadialGradientBrush
            {
                Center = center,
                GradientOrigin = center,
                RadiusX = radiusX,
                RadiusY = radiusY
            };
            // Eased fade (many stops) so the glow has no visible edge.
            const int steps = 8;
            for (var i = 0; i <= steps; i++)
            {
                var t = i / (double)steps;
                var a = alpha * Math.Pow(1 - t, 2.2);
                brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)Math.Round(a), color.R, color.G, color.B), t));
            }
            return brush;
        }

        private static ImageBrush CreateGrainBrush()
        {
            const int size = 128;
            var pixels = new byte[size * size * 4];
            var random = new Random(20261129);
            for (var i = 0; i < pixels.Length; i += 4)
            {
                // Premultiplied BGRA: very faint white or dark specks.
                var light = random.Next(2) == 0;
                var alpha = (byte)random.Next(0, 9);
                var value = light ? alpha : (byte)0;
                pixels[i] = value;
                pixels[i + 1] = value;
                pixels[i + 2] = value;
                pixels[i + 3] = alpha;
            }

            var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Pbgra32, null, pixels, size * 4);
            bitmap.Freeze();
            var brush = new ImageBrush(bitmap)
            {
                TileMode = TileMode.Tile,
                Stretch = Stretch.None,
                Viewport = new Rect(0, 0, size, size),
                ViewportUnits = BrushMappingMode.Absolute
            };
            brush.Freeze();
            return brush;
        }

        private static void AddLayer(DrawingGroup group, Brush brush)
        {
            brush.Freeze();
            group.Children.Add(new GeometryDrawing(brush, null, new RectangleGeometry(new Rect(0, 0, 1, 1))));
        }

        private static Brush Bake(DrawingBrush source)
        {
            try
            {
                double dpiX = 96, dpiY = 96;
                if (Application.Current?.MainWindow != null)
                {
                    var dpi = VisualTreeHelper.GetDpi(Application.Current.MainWindow);
                    dpiX = dpi.PixelsPerInchX;
                    dpiY = dpi.PixelsPerInchY;
                }

                var width = Math.Max((int)Math.Round(BakeWidth * dpiX / 96d), BakeWidth);
                var height = Math.Max((int)Math.Round(BakeHeight * dpiY / 96d), BakeHeight);

                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    dc.DrawRectangle(source, null, new Rect(0, 0, width, height));
                    // A barely visible grain hides the 8-bit steps that show up as stripes in big soft gradients.
                    dc.DrawRectangle(CreateGrainBrush(), null, new Rect(0, 0, width, height));
                }

                var bitmap = new RenderTargetBitmap(width, height, dpiX, dpiY, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                bitmap.Freeze();

                var imageBrush = new ImageBrush(bitmap)
                {
                    Stretch = Stretch.UniformToFill,
                    AlignmentX = AlignmentX.Center,
                    AlignmentY = AlignmentY.Center
                };
                imageBrush.Freeze();
                return imageBrush;
            }
            catch
            {
                // Without the picture the theme still works on its plain gradient.
                source.Freeze();
                return source;
            }
        }
    }
}
