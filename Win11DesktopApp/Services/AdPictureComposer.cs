using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Win11DesktopApp.Services
{
    /// <summary>Where the advert's text goes on the picture.</summary>
    public enum AdPictureLayout
    {
        /// <summary>Headline top left, a round price sticker, a light card at the bottom.</summary>
        Sticker,
        /// <summary>A slanted coloured ribbon on top, a price pill, a dark band at the bottom.</summary>
        Ribbon,
        /// <summary>A dark panel on the left with all the text; the people on the right.</summary>
        Side,
        /// <summary>Text in the middle of the upper half; the people in the lower half.</summary>
        Center
    }

    /// <summary>Colours of one picture: the scene is asked in the same colours as the text plates.</summary>
    public sealed record AdPalette(string Name, string Main, string Dark, string Light, string Accent, string AccentInk, string Words);

    /// <summary>Drawing style and light the AI is asked for.</summary>
    public sealed record AdStyle(string Name, string Prompt);

    /// <summary>One look of the picture: layout, colours, style, light, and the «urgent» word (or empty).</summary>
    public sealed record AdPictureDesign(AdPictureLayout Layout, AdPalette Palette, AdStyle Style, string Light, string UrgentLabel)
    {
        public static readonly IReadOnlyList<AdPalette> Palettes = new[]
        {
            new AdPalette("blue", "#1E6FD9", "#0B2E59", "#EAF3FD", "#FFB020", "#3A2400", "bright sky blue and warm sunny yellow"),
            new AdPalette("coral", "#E8573A", "#4A1608", "#FFF1EC", "#FFD23F", "#3A2A00", "warm coral orange and golden yellow"),
            new AdPalette("teal", "#12A385", "#05372D", "#E6FAF4", "#FF6B6B", "#FFFFFF", "fresh teal green and coral pink"),
            new AdPalette("violet", "#7B4DE0", "#2A1260", "#F3EEFF", "#FF4FA0", "#FFFFFF", "vivid violet and hot pink"),
            new AdPalette("orange", "#FF7A00", "#4A2000", "#FFF4E8", "#1E88E5", "#FFFFFF", "energetic orange and bright blue"),
            new AdPalette("red", "#D7263D", "#4A0A12", "#FFF0F2", "#FFD400", "#3A2E00", "bold red and bright yellow"),
            new AdPalette("green", "#2E9E3E", "#0F3B16", "#EFFAEF", "#FFC107", "#3A2A00", "rich green and amber"),
            new AdPalette("navy", "#0A4D8C", "#04203D", "#E8F4FF", "#00D1C1", "#00302C", "deep navy blue and bright cyan")
        };

        public static readonly IReadOnlyList<AdStyle> Styles = new[]
        {
            new AdStyle("photo", "a bright high-quality realistic photograph with vivid saturated colors and cinematic lighting"),
            new AdStyle("flat", "a colorful modern flat vector illustration with bold shapes, clean lines and a cheerful look"),
            new AdStyle("3d", "a playful 3D cartoon render with rounded friendly characters, soft shadows and rich colors"),
            new AdStyle("painting", "a vibrant digital painting with rich colors, dynamic composition and expressive light")
        };

        public static readonly IReadOnlyList<string> Lights = new[]
        {
            "warm morning sunlight", "golden evening light", "bright daylight through big windows", "colorful accent lighting in the workplace"
        };

        /// <summary>The look used when nothing is chosen (tests, old calls).</summary>
        public static AdPictureDesign Default { get; } = new(AdPictureLayout.Sticker, Palettes[0], Styles[0], Lights[0], string.Empty);

        /// <summary>A random look; the layout and the colours differ from the previous picture when it is given.</summary>
        public static AdPictureDesign Random(Random rng, string urgentLabel, AdPictureDesign? previous = null)
        {
            var layouts = Enum.GetValues<AdPictureLayout>();
            AdPictureLayout layout;
            do layout = layouts[rng.Next(layouts.Length)];
            while (previous != null && layout == previous.Layout);
            AdPalette palette;
            do palette = Palettes[rng.Next(Palettes.Count)];
            while (previous != null && palette.Name == previous.Palette.Name);
            return new AdPictureDesign(layout, palette, Styles[rng.Next(Styles.Count)], Lights[rng.Next(Lights.Count)], urgentLabel ?? string.Empty);
        }

        /// <summary>What part of the scene must stay calm, so the text does not cover the people.</summary>
        public string FreeAreaPrompt => Layout switch
        {
            AdPictureLayout.Ribbon => "Text will cover the top third and the bottom fifth: keep those areas simple, put the people in the middle.",
            AdPictureLayout.Side => "Text will cover the left 45% of the picture: keep it a simple calm background, put the people on the right half.",
            AdPictureLayout.Center => "Text will cover the upper half: keep it a simple calm background (wall, sky, soft blur), put the people in the lower half.",
            _ => "Text will cover the top-left corner and the bottom quarter: keep those simple, put the people in the center and on the right."
        };

        /// <summary>«Urgent» in the advert's language.</summary>
        public static string UrgentWord(string languageCode) => languageCode switch
        {
            "ru" => "СРОЧНО",
            "cs" => "URGENTNĚ",
            "en" => "URGENT",
            _ => "ТЕРМІНОВО"
        };

        /// <summary>Urgent when the start date is set and is at most a week away (or already passed).</summary>
        public static bool IsUrgent(string? neededFrom, DateTime today)
            => DateTime.TryParseExact(neededFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
               && date.Date <= today.Date.AddDays(7);
    }

    /// <summary>
    /// Puts the advert's text over the AI picture in one of four layouts. 1080×1080 PNG.
    /// The text is drawn by the program, so the letters are always correct; long text gets smaller, never cut.
    /// </summary>
    public static class AdPictureComposer
    {
        private const double Size = 1080;
        private const string Font = "Segoe UI";

        /// <summary>The pay line (first line with Kč / CZK / крон) and the other points.</summary>
        public static (string Pay, IReadOnlyList<string> Points) SplitPay(IReadOnlyList<string> lines)
        {
            var pay = lines.FirstOrDefault(IsPay) ?? string.Empty;
            var points = lines.Where(line => line != pay).ToList();
            return (pay, points);
        }

        private static bool IsPay(string line)
            => line.Contains("Kč", StringComparison.OrdinalIgnoreCase) || line.Contains("CZK", StringComparison.OrdinalIgnoreCase)
               || line.Contains("крон", StringComparison.OrdinalIgnoreCase) || line.Contains("Kc/", StringComparison.OrdinalIgnoreCase);

        public static byte[] Compose(byte[] background, VacancyAiWriter.AdPictureText text, AdPictureDesign? design = null)
        {
            design ??= AdPictureDesign.Default;
            byte[]? result = null;
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try { result = Render(background, text, design); }
                catch (Exception ex) { error = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            thread.Join();
            if (error != null)
                throw new InvalidOperationException("The advert picture could not be drawn.", error);
            return result!;
        }

        private static byte[] Render(byte[] background, VacancyAiWriter.AdPictureText text, AdPictureDesign design)
        {
            var image = new BitmapImage();
            using (var stream = new MemoryStream(background))
            {
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                image.EndInit();
            }
            image.Freeze();

            var (pay, points) = SplitPay(text.Lines);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawImage(image, new Rect(0, 0, Size, Size));
                var p = design.Palette;
                switch (design.Layout)
                {
                    case AdPictureLayout.Ribbon: DrawRibbon(dc, text, pay, points, p, design.UrgentLabel); break;
                    case AdPictureLayout.Side: DrawSide(dc, text, pay, points, p, design.UrgentLabel); break;
                    case AdPictureLayout.Center: DrawCenter(dc, text, pay, points, p, design.UrgentLabel); break;
                    default: DrawSticker(dc, text, pay, points, p, design.UrgentLabel); break;
                }
            }

            var bitmap = new RenderTargetBitmap((int)Size, (int)Size, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = new MemoryStream();
            encoder.Save(output);
            return output.ToArray();
        }

        // ===== layouts =====

        private static void DrawSticker(DrawingContext dc, VacancyAiWriter.AdPictureText text, string pay, IReadOnlyList<string> points, AdPalette p, string urgent)
        {
            dc.DrawRectangle(Fade(p.Dark, 0.8, 0, vertical: true), null, new Rect(0, 0, Size, 420));
            var y = 50.0;
            if (urgent.Length > 0)
                y += Pill(dc, urgent, 60, y, p.Accent, p.AccentInk, 34) + 18;
            if (text.Headline.Length > 0)
            {
                var head = Fit(text.Headline, 80, 40, pay.Length > 0 ? 660 : 960, 260, Brushes.White, FontWeights.Bold);
                Shadowed(dc, head, new Point(60, y));
            }

            if (pay.Length > 0)
            {
                var center = new Point(860, urgent.Length > 0 ? 360 : 330);
                dc.PushTransform(new RotateTransform(-10, center.X, center.Y));
                dc.DrawEllipse(Brush(p.Accent), new Pen(Brushes.White, 10), center, 165, 165);
                var label = FitPay(pay, 72, 26, 250, Brush(p.AccentInk));
                dc.DrawText(label, new Point(center.X - 125, center.Y - label.Height / 2));
                dc.Pop();
            }

            BottomCard(dc, points, text.Phone, p);
        }

        private static void DrawRibbon(DrawingContext dc, VacancyAiWriter.AdPictureText text, string pay, IReadOnlyList<string> points, AdPalette p, string urgent)
        {
            dc.DrawGeometry(Brush(p.Accent), null, Polygon((0, 0), (Size, 0), (Size, 330), (0, 470)));
            dc.DrawGeometry(Brush(p.Main), null, Polygon((0, 0), (Size, 0), (Size, 300), (0, 440)));
            var y = 50.0;
            if (urgent.Length > 0)
                y += Pill(dc, urgent, 60, y, p.Dark, "#FFFFFF", 34) + 16;
            if (text.Headline.Length > 0)
                Shadowed(dc, Fit(text.Headline, 80, 40, 960, urgent.Length > 0 ? 200 : 250, Brushes.White, FontWeights.Bold), new Point(60, y));

            var bottom = BottomBand(dc, points, text.Phone, p);
            if (pay.Length > 0)
            {
                var label = FitLine(pay, 76, 30, 760, Brush(p.AccentInk));
                var box = new Rect(50, Math.Min(500, bottom - label.Height - 90), label.Width + 70, label.Height + 34);
                dc.PushTransform(new RotateTransform(-4, box.Left, box.Bottom));
                dc.DrawRoundedRectangle(Brush(p.Accent), new Pen(Brushes.White, 6), box, 30, 30);
                dc.DrawText(label, new Point(box.Left + 35, box.Top + 17));
                dc.Pop();
            }
        }

        private static void DrawSide(DrawingContext dc, VacancyAiWriter.AdPictureText text, string pay, IReadOnlyList<string> points, AdPalette p, string urgent)
        {
            const double width = 480, inner = 400, left = 44;
            dc.DrawRectangle(Brush(p.Dark, 0.94), null, new Rect(0, 0, width, Size));
            dc.DrawRectangle(Brush(p.Accent), null, new Rect(width, 0, 16, Size));

            var phone = text.Phone.Length > 0 ? FitLine(NoteBelow(text.Phone), 52, 22, inner, Brushes.White) : null;
            var bottomLimit = Size - 60 - (phone?.Height ?? 0) - 30;

            var y = 60.0;
            if (urgent.Length > 0)
                y += Pill(dc, urgent, left, y, p.Accent, p.AccentInk, 32) + 22;
            if (text.Headline.Length > 0)
            {
                var head = Fit(text.Headline, 68, 34, inner, 330, Brushes.White, FontWeights.Bold);
                dc.DrawText(head, new Point(left, y));
                y += head.Height + 30;
            }
            if (pay.Length > 0)
            {
                var label = FitLine(pay, 84, 30, inner, Brush(p.Accent));
                dc.DrawText(label, new Point(left, y));
                y += label.Height + 30;
            }
            if (points.Count > 0 && bottomLimit - y > 60)
            {
                var list = Fit(Checked(points), 38, 22, inner, bottomLimit - y, Brush(p.Light), FontWeights.SemiBold);
                dc.DrawText(list, new Point(left, y));
            }
            if (phone != null)
            {
                dc.DrawRectangle(Brush(p.Main), null, new Rect(0, Size - 60 - phone.Height - 30, width, phone.Height + 60 + 30));
                dc.DrawText(phone, new Point(left, Size - 60 - phone.Height));
            }
        }

        private static void DrawCenter(DrawingContext dc, VacancyAiWriter.AdPictureText text, string pay, IReadOnlyList<string> points, AdPalette p, string urgent)
        {
            dc.DrawRectangle(Fade(p.Dark, 0.88, 0, vertical: true), null, new Rect(0, 0, Size, 700));
            const double inner = 920, left = (Size - inner) / 2;
            var y = 60.0;
            if (urgent.Length > 0)
            {
                var word = Text(urgent, 34, Brush(p.AccentInk), FontWeights.Bold);
                y += Pill(dc, urgent, (Size - word.Width - 48) / 2, y, p.Accent, p.AccentInk, 34) + 20;
            }
            if (text.Headline.Length > 0)
            {
                var head = Fit(text.Headline, 88, 40, inner, 270, Brushes.White, FontWeights.Bold, TextAlignment.Center);
                Shadowed(dc, head, new Point(left, y));
                y += head.Height + 18;
            }
            if (pay.Length > 0)
            {
                var label = FitLine(pay, 96, 36, inner, Brush(p.Accent));
                label.MaxTextWidth = inner;
                label.TextAlignment = TextAlignment.Center;
                Shadowed(dc, label, new Point(left, y));
                y += label.Height + 14;
            }
            if (points.Count > 0)
            {
                var list = Fit(Checked(points), 40, 26, inner, Math.Max(90, 700 - y), Brushes.White, FontWeights.SemiBold, TextAlignment.Center);
                Shadowed(dc, list, new Point(left, y));
            }
            if (text.Phone.Length > 0)
            {
                var phone = FitLine(Dialed(text.Phone), 54, 24, 860, Brushes.White);
                var box = new Rect((Size - phone.Width - 80) / 2, Size - 60 - phone.Height - 36, phone.Width + 80, phone.Height + 36);
                dc.DrawRoundedRectangle(Brush(p.Main), new Pen(Brushes.White, 5), box, box.Height / 2, box.Height / 2);
                dc.DrawText(phone, new Point(box.Left + 40, box.Top + 18));
            }
        }

        // ===== parts =====

        /// <summary>A light rounded card at the bottom: ✓ points and the phone.</summary>
        private static void BottomCard(DrawingContext dc, IReadOnlyList<string> points, string phoneText, AdPalette p)
        {
            if (points.Count == 0 && phoneText.Length == 0)
                return;
            const double inner = 920;
            var list = points.Count > 0 ? Fit(Checked(points), 40, 24, inner, 230, Brush(p.Dark), FontWeights.SemiBold) : null;
            var phone = phoneText.Length > 0 ? FitLine(Dialed(phoneText), 56, 24, inner, Brush(p.Main)) : null;
            var height = (list?.Height ?? 0) + (phone?.Height ?? 0) + (list != null && phone != null ? 14 : 0) + 56;
            var box = new Rect(40, Size - 40 - height, Size - 80, height);
            dc.DrawRoundedRectangle(Brush("#FFFFFF", 0.94), null, box, 36, 36);
            dc.DrawRectangle(Brush(p.Main), null, new Rect(box.Left, box.Top + 30, 10, box.Height - 60));
            var y = box.Top + 28;
            if (list != null)
            {
                dc.DrawText(list, new Point(box.Left + 50, y));
                y += list.Height + 14;
            }
            if (phone != null)
                dc.DrawText(phone, new Point(box.Left + 50, y));
        }

        /// <summary>A dark band along the bottom; returns its top.</summary>
        private static double BottomBand(DrawingContext dc, IReadOnlyList<string> points, string phoneText, AdPalette p)
        {
            if (points.Count == 0 && phoneText.Length == 0)
                return Size;
            const double inner = 960;
            var list = points.Count > 0 ? Fit(Checked(points), 38, 22, inner, 220, Brushes.White, FontWeights.SemiBold) : null;
            var phone = phoneText.Length > 0 ? FitLine(Dialed(phoneText), 56, 24, inner, Brush(p.Accent)) : null;
            var height = (list?.Height ?? 0) + (phone?.Height ?? 0) + (list != null && phone != null ? 14 : 0) + 64;
            var top = Size - height;
            dc.DrawRectangle(Brush(p.Dark, 0.92), null, new Rect(0, top, Size, height));
            dc.DrawRectangle(Brush(p.Accent), null, new Rect(0, top, Size, 8));
            var y = top + 34;
            if (list != null)
            {
                dc.DrawText(list, new Point(60, y));
                y += list.Height + 14;
            }
            if (phone != null)
                dc.DrawText(phone, new Point(60, y));
            return top;
        }

        /// <summary>A small rounded label (for «urgent»); returns its height.</summary>
        private static double Pill(DrawingContext dc, string label, double x, double y, string background, string ink, double size)
        {
            var text = Text(label, size, Brush(ink), FontWeights.Bold);
            var box = new Rect(x, y, text.Width + 48, text.Height + 16);
            dc.DrawRoundedRectangle(Brush(background), null, box, box.Height / 2, box.Height / 2);
            dc.DrawText(text, new Point(x + 24, y + 8));
            return box.Height;
        }

        /// <summary>The numbers one per line and the note «(Viber)» on its own last line (for the narrow side panel).</summary>
        private static string NoteBelow(string phones)
        {
            var lines = phones.Split('\n').Select(line => line.Trim()).ToList();
            var cut = lines[0].IndexOf(" (", StringComparison.Ordinal);
            if (cut <= 0)
                return string.Join("\n", lines);
            var note = lines[0][(cut + 1)..];
            lines[0] = lines[0][..cut];
            lines.Add(note);
            return string.Join("\n", lines);
        }

        /// <summary>A ☎ in front of every phone line.</summary>
        private static string Dialed(string phones) => string.Join("\n", phones.Split('\n').Select(line => "☎  " + line.Trim()));

        private static string Checked(IReadOnlyList<string> points) => string.Join("\n", points.Select(point => "✓  " + point));

        private static void Shadowed(DrawingContext dc, FormattedText text, Point at)
        {
            dc.DrawGeometry(Brush("#000000", 0.45), null, text.BuildGeometry(new Point(at.X + 3, at.Y + 4)));
            dc.DrawText(text, at);
        }

        /// <summary>One line, no wrapping: the font gets smaller until the line is not wider than <paramref name="width"/>.</summary>
        private static FormattedText FitLine(string value, double maxSize, double minSize, double width, Brush brush)
        {
            for (var size = maxSize; ; size -= 2)
            {
                var text = Text(value, size, brush, FontWeights.Bold);
                if (text.WidthIncludingTrailingWhitespace <= width || size <= minSize)
                {
                    text.MaxTextWidth = width;
                    return text;
                }
            }
        }

        /// <summary>The price in the round sticker: the amount on one line, «/год» under it when it does not fit.</summary>
        private static FormattedText FitPay(string pay, double maxSize, double minSize, double width, Brush brush)
        {
            var slash = pay.IndexOf('/');
            var value = slash > 0 && Text(pay, maxSize, brush, FontWeights.Bold).Width > width ? pay[..slash].TrimEnd() + "\n" + pay[slash..] : pay;
            for (var size = maxSize; ; size -= 2)
            {
                var text = Text(value, size, brush, FontWeights.Bold, 0, TextAlignment.Center);
                if ((text.Width <= width && text.Height <= width * 0.85) || size <= minSize)
                {
                    text.MaxTextWidth = width;
                    return text;
                }
            }
        }

        /// <summary>The biggest font (down to <paramref name="minSize"/>) at which the text fits the box.</summary>
        private static FormattedText Fit(string value, double maxSize, double minSize, double width, double height, Brush brush, FontWeight weight, TextAlignment alignment = TextAlignment.Left)
        {
            for (var size = maxSize; ; size -= 2)
            {
                var text = Text(value, size, brush, weight, width, alignment);
                if (text.Height <= height || size <= minSize)
                {
                    if (text.Height > height)
                    {
                        text.MaxTextHeight = height;
                        text.Trimming = TextTrimming.WordEllipsis;
                    }
                    return text;
                }
            }
        }

        private static FormattedText Text(string value, double size, Brush brush, FontWeight weight, double width = 0, TextAlignment alignment = TextAlignment.Left)
        {
            var text = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily(Font), FontStyles.Normal, weight, FontStretches.Normal), size, brush, 1.0)
            {
                TextAlignment = alignment,
                LineHeight = size * 1.18
            };
            if (width > 0)
                text.MaxTextWidth = width;
            return text;
        }

        private static Geometry Polygon(params (double X, double Y)[] points)
        {
            var figure = new PathFigure { StartPoint = new Point(points[0].X, points[0].Y), IsClosed = true, IsFilled = true };
            foreach (var (x, y) in points.Skip(1))
                figure.Segments.Add(new LineSegment(new Point(x, y), false));
            var geometry = new PathGeometry(new[] { figure });
            geometry.Freeze();
            return geometry;
        }

        private static SolidColorBrush Brush(string hex, double opacity = 1)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            color.A = (byte)Math.Round(255 * opacity);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static Brush Fade(string hex, double from, double to, bool vertical)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            var start = color; start.A = (byte)Math.Round(255 * from);
            var end = color; end.A = (byte)Math.Round(255 * to);
            var brush = new LinearGradientBrush(start, end, vertical ? 90 : 0);
            brush.Freeze();
            return brush;
        }
    }
}
