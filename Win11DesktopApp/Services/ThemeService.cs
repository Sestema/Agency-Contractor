using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Win11DesktopApp.Helpers;

namespace Win11DesktopApp.Services
{
    public class ThemeService
    {
        private static readonly string[] GlassThemes = { "Glass", "GlassDark" };
        private static readonly string[] DarkThemes = { "Dark2", "DarkWord", "GlassDark", "VantaDark", "AgencyTeal" };
        private readonly AppSettingsService _appSettingsService;

        /// <summary>
        /// Curated Win11-style accent palette. First item is the theme's default (no override).
        /// </summary>
        public static readonly IReadOnlyList<AccentPreset> AccentPresets = new List<AccentPreset>
        {
            new("Default",    ""),
            new("Blue",       "#0067C0"),
            new("Teal",       "#008080"),
            new("Emerald",    "#107C10"),
            new("Mint",       "#2CA9A4"),
            new("Plum",       "#744DA9"),
            new("Violet",     "#5C2D91"),
            new("Pink",       "#C239B3"),
            new("Rose",       "#E3008C"),
            new("Orange",     "#D83B01"),
            new("Amber",      "#CA5010"),
            new("Gold",       "#986F0B"),
            new("Crimson",    "#B4009E"),
            new("Graphite",   "#4A5459")
        };

        public ThemeService(AppSettingsService appSettingsService)
        {
            _appSettingsService = appSettingsService ?? throw new ArgumentNullException(nameof(appSettingsService));
        }

        public void SetTheme(string themeName)
        {
            ResourceDictionary newDict;
            try
            {
                newDict = LoadThemeDictionary(themeName);
            }
            catch (Exception ex) when (!string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase))
            {
                // An unknown or broken theme must never stop the app from opening: fall back to Light.
                LoggingService.LogWarning("ThemeService.SetTheme", $"Theme '{themeName}' could not be loaded, using Light: {ex.Message}");
                themeName = "Light";
                newDict = LoadThemeDictionary(themeName);
            }

            var oldDict = Application.Current.Resources.MergedDictionaries
                .FirstOrDefault(d => d.Source != null && d.Source.OriginalString.Contains("Resources/Themes/Theme."));

            if (oldDict != null)
            {
                Application.Current.Resources.MergedDictionaries.Remove(oldDict);
            }

            Application.Current.Resources.MergedDictionaries.Add(newDict);

            if (string.Equals(themeName, "AgencyTeal", StringComparison.OrdinalIgnoreCase))
                AgencyTealBackgroundBrushes.ApplyToResources();
            else
                AgencyTealBackgroundBrushes.ClearOverrides();

            // Must come after the Agency Teal clear: both themes override the same page background key.
            if (string.Equals(themeName, "Aurora", StringComparison.OrdinalIgnoreCase))
                AuroraBackgroundBrushes.ApplyToResources();

            ApplyBackdrop(Application.Current.MainWindow, themeName);

            // Re-apply accent override (theme just reset AccentBrush to theme default).
            ApplyAccent(_appSettingsService.Settings.AccentColor, themeName);

            MenuTilePalette.Apply(themeName);

            if (_appSettingsService.Settings.ThemeName != themeName)
            {
                _appSettingsService.Settings.ThemeName = themeName;
                _appSettingsService.SaveSettings();
            }
        }

        private static ResourceDictionary LoadThemeDictionary(string themeName)
            => new() { Source = new Uri($"Resources/Themes/Theme.{themeName}.xaml", UriKind.Relative) };

        /// <summary>
        /// Overrides AccentBrush / AccentDarkBrush / AccentLightBrush with a user-picked color.
        /// Pass empty / null to reset to the theme's built-in accent.
        /// </summary>
        public void SetAccentColor(string hex)
        {
            ApplyAccent(hex, _appSettingsService.Settings.ThemeName);

            if (_appSettingsService.Settings.AccentColor != (hex ?? string.Empty))
            {
                _appSettingsService.Settings.AccentColor = hex ?? string.Empty;
                _appSettingsService.SaveSettings();
            }
        }

        public static void ApplyAccent(string? hex, string? themeName)
        {
            if (string.IsNullOrWhiteSpace(hex))
            {
                // Remove any overrides so theme defaults bubble back up.
                var res = Application.Current.Resources;
                res.Remove("AccentBrush");
                res.Remove("AccentDarkBrush");
                res.Remove("AccentLightBrush");
                res.Remove("OnAccentBrush");
                res.Remove("RowHoverBrush");
                res.Remove("RowSelectedBrush");
                return;
            }

            if (!TryParseColor(hex, out var baseColor)) return;

            // AccentDarkBrush is the readable accent for text and AccentLightBrush a subtle tint,
            // so on dark themes both have to go the opposite way from light themes.
            bool isDark = Array.Exists(DarkThemes, t => t.Equals(themeName, StringComparison.OrdinalIgnoreCase));
            var dark = isDark ? Lighten(baseColor, 0.45) : Darken(baseColor, 0.22);
            var light = isDark ? Darken(baseColor, 0.68) : Lighten(baseColor, 0.85);

            var res2 = Application.Current.Resources;
            res2["AccentBrush"] = new SolidColorBrush(baseColor) { Opacity = 1.0 };
            res2["AccentDarkBrush"] = new SolidColorBrush(dark);
            res2["AccentLightBrush"] = new SolidColorBrush(light);
            res2["OnAccentBrush"] = new SolidColorBrush(OnAccentFor(baseColor));
            res2["RowHoverBrush"] = new SolidColorBrush(Color.FromArgb((byte)(isDark ? 0x24 : 0x14), baseColor.R, baseColor.G, baseColor.B));
            res2["RowSelectedBrush"] = new SolidColorBrush(Color.FromArgb((byte)(isDark ? 0x42 : 0x2A), baseColor.R, baseColor.G, baseColor.B));
        }

        /// <summary>
        /// Text colour for a fill of the given accent: white on dark accents, a dark
        /// shade of the same hue on light ones (WCAG relative luminance).
        /// </summary>
        public static Color OnAccentFor(Color accent)
        {
            static double Lin(byte v)
            {
                double c = v / 255.0;
                return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }
            double l = 0.2126 * Lin(accent.R) + 0.7152 * Lin(accent.G) + 0.0722 * Lin(accent.B);
            double contrastWhite = 1.05 / (l + 0.05);
            // Button labels are semibold, so 3:1 (the large-text level) keeps white
            // on the usual mid-tone accents and switches only on really light ones.
            return contrastWhite >= 3.0 ? Colors.White : Darken(accent, 0.82);
        }

        private static bool TryParseColor(string hex, out Color color)
        {
            try
            {
                var obj = ColorConverter.ConvertFromString(hex);
                if (obj is Color c) { color = c; return true; }
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("ThemeService.TryParseColor", ex.Message);
            }
            color = Colors.Transparent;
            return false;
        }

        private static Color Darken(Color c, double amount)
        {
            amount = Math.Clamp(amount, 0, 1);
            byte r = (byte)(c.R * (1 - amount));
            byte g = (byte)(c.G * (1 - amount));
            byte b = (byte)(c.B * (1 - amount));
            return Color.FromArgb(c.A, r, g, b);
        }

        private static Color Lighten(Color c, double amount)
        {
            amount = Math.Clamp(amount, 0, 1);
            byte r = (byte)(c.R + (255 - c.R) * amount);
            byte g = (byte)(c.G + (255 - c.G) * amount);
            byte b = (byte)(c.B + (255 - c.B) * amount);
            return Color.FromArgb(c.A, r, g, b);
        }

        public record AccentPreset(string Name, string Hex);

        public static void ApplyBackdrop(Window window, string themeName)
        {
            if (window == null) return;

            bool isDark = Array.Exists(DarkThemes, t => t.Equals(themeName, StringComparison.OrdinalIgnoreCase));
            bool isGlass = Array.Exists(GlassThemes, t => t.Equals(themeName, StringComparison.OrdinalIgnoreCase));

            // "Custom" (sepia) relies on its warm solid tones. Mica would tint them
            // with the desktop wallpaper and kill the sepia character, so we opt out.
            bool isSolidCharacterTheme =
                string.Equals(themeName, "Custom", StringComparison.OrdinalIgnoreCase)
                || string.Equals(themeName, "VantaDark", StringComparison.OrdinalIgnoreCase)
                || string.Equals(themeName, "AgencyTeal", StringComparison.OrdinalIgnoreCase)
                || string.Equals(themeName, "DarkWord", StringComparison.OrdinalIgnoreCase)
                || string.Equals(themeName, "Aurora", StringComparison.OrdinalIgnoreCase);

            if (isGlass)
            {
                AcrylicHelper.EnableBackdrop(window, isDark, AcrylicHelper.BackdropKind.Acrylic);
                return;
            }

            if (isSolidCharacterTheme)
            {
                AcrylicHelper.DisableAcrylic(window);
                AcrylicHelper.ApplyImmersiveDarkMode(window, isDark);
                return;
            }

            if (AcrylicHelper.IsWindows11)
            {
                AcrylicHelper.EnableBackdrop(window, isDark, AcrylicHelper.BackdropKind.Mica);
            }
            else
            {
                AcrylicHelper.DisableAcrylic(window);
                AcrylicHelper.ApplyImmersiveDarkMode(window, isDark);
            }
        }
    }
}
