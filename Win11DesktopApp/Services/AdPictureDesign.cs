using System;
using System.Collections.Generic;
using System.Globalization;

// The server draws the same pictures for the phones and is built with this file too: no WPF here.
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
}
