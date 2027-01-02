using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace Win11DesktopApp.Converters
{
    public static class StatusHelper
    {
        public const string Active = "Active";
        public const string OnLeave = "OnLeave";
        public const string Dismissed = "Dismissed";
        public const string AwaitingDocs = "AwaitingDocs";

        public static readonly string[] AllKeys = { Active, OnLeave, Dismissed, AwaitingDocs };

        private static readonly Dictionary<string, string> _legacyMap = new(StringComparer.OrdinalIgnoreCase)
        {
            { "Активний", Active },
            { "Активный", Active },
            { "Aktivní", Active },
            { "Active", Active },
            { "У відпустці", OnLeave },
            { "В отпуске", OnLeave },
            { "Na dovolené", OnLeave },
            { "On Leave", OnLeave },
            { "Звільнений", Dismissed },
            { "Уволен", Dismissed },
            { "Propuštěn", Dismissed },
            { "Dismissed", Dismissed },
            { "Очікує документи", AwaitingDocs },
            { "Ожидает документы", AwaitingDocs },
            { "Čeká na dokumenty", AwaitingDocs },
            { "Awaiting Documents", AwaitingDocs },
        };

        private static readonly Dictionary<string, string> _keyToResource = new()
        {
            { Active, "StatusActive" },
            { OnLeave, "StatusOnLeave" },
            { Dismissed, "StatusDismissed" },
            { AwaitingDocs, "StatusAwaitingDocs" },
        };

        public static string Normalize(string? status)
        {
            if (string.IsNullOrEmpty(status)) return Active;
            if (_keyToResource.ContainsKey(status)) return status;
            return _legacyMap.TryGetValue(status, out var key) ? key : Active;
        }

        public static string GetDisplayText(string? statusKey)
        {
            var normalized = Normalize(statusKey);
            if (_keyToResource.TryGetValue(normalized, out var resKey))
            {
                var text = Application.Current?.TryFindResource(resKey) as string;
                if (!string.IsNullOrEmpty(text)) return text;
            }
            return normalized;
        }
    }

    public class StatusDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return StatusHelper.GetDisplayText(value?.ToString());
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    /// <summary>Hides the usual "active" status on a tile, so that only the other ones catch the eye.</summary>
    public class StatusNoticeVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => StatusHelper.Normalize(value?.ToString()) == StatusHelper.Active ? Visibility.Collapsed : Visibility.Visible;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    /// <summary>
    /// Unified status converter. Parameter: "Foreground" (default), "Background" or "Border" (a softer foreground).
    /// </summary>
    public class StatusColorConverter : IValueConverter
    {
        // Theme colour family of each status (Tag<family>BackgroundBrush / ForegroundBrush),
        // with fallbacks for when the theme is not loaded.
        private static readonly Dictionary<string, (string tag, Color fg, Color bg)> StatusColors = new()
        {
            { StatusHelper.OnLeave, ("Yellow", Color.FromRgb(0x8A, 0x61, 0x00), Color.FromRgb(0xFF, 0xF8, 0xDB)) },
            { StatusHelper.Dismissed, ("Neutral", Color.FromRgb(0x5F, 0x66, 0x73), Color.FromRgb(0xF1, 0xF3, 0xF5)) },
            { StatusHelper.AwaitingDocs, ("Orange", Color.FromRgb(0xB4, 0x53, 0x09), Color.FromRgb(0xFF, 0xF0, 0xE0)) },
        };

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (parameter?.ToString() == "Border")
            {
                var border = ((Brush)Convert(value, targetType, "Foreground", culture)).Clone();
                border.Opacity = 0.4;
                border.Freeze();
                return border;
            }

            var status = StatusHelper.Normalize(value?.ToString());
            bool isBg = parameter?.ToString() == "Background";

            if (status == StatusHelper.Active)
            {
                return FindThemeBrush(
                    isBg ? "AccentLightBrush" : "AccentDarkBrush",
                    isBg ? Color.FromRgb(0xE8, 0xF5, 0xE9) : Color.FromRgb(0x2E, 0x7D, 0x32));
            }

            if (StatusColors.TryGetValue(status, out var c))
                return FindThemeBrush(isBg ? $"Tag{c.tag}BackgroundBrush" : $"Tag{c.tag}ForegroundBrush", isBg ? c.bg : c.fg);
            return new SolidColorBrush(isBg ? Color.FromRgb(0xF0, 0xF0, 0xF0) : Color.FromRgb(0x66, 0x66, 0x66));
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;

        private static Brush FindThemeBrush(string resourceKey, Color fallback)
        {
            return Application.Current?.TryFindResource(resourceKey) as Brush
                ?? new SolidColorBrush(fallback);
        }
    }

    /// <summary>
    /// Kept for backward compatibility — delegates to StatusColorConverter with Background param.
    /// </summary>
    public class StatusBackgroundConverter : IValueConverter
    {
        private static readonly StatusColorConverter _inner = new();
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => _inner.Convert(value, targetType, "Background", culture);
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    public class IntToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            bool hasValue = value is int count && count > 0;
            bool invert = parameter is string p && p == "invert";
            return (hasValue ^ invert) ? Visibility.Visible : Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    public class RatioToWidthConverter : IMultiValueConverter
    {
        public static readonly RatioToWidthConverter Instance = new();

        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values.Length >= 2 && values[0] is double ratio && values[1] is double totalWidth)
                return Math.Max(4, ratio * totalWidth);
            return 4.0;
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
            => Array.ConvertAll<Type, object>(targetTypes, _ => Binding.DoNothing);
    }

    public class NameToColorConverter : IValueConverter
    {
        private static readonly string[] _colors = {
            "#6366F1", "#8B5CF6", "#EC4899", "#EF4444", "#F97316",
            "#EAB308", "#22C55E", "#14B8A6", "#06B6D4", "#3B82F6",
            "#A855F7", "#D946EF", "#0EA5E9", "#10B981", "#F59E0B"
        };

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var name = value as string ?? "";
            var hash = 0;
            foreach (var c in name) hash = hash * 31 + c;
            var idx = Math.Abs(hash) % _colors.Length;
            return (SolidColorBrush)new BrushConverter().ConvertFrom(_colors[idx])!;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    public class IconKeyToGeometryConverter : IValueConverter
    {
        public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is string key && !string.IsNullOrEmpty(key))
                return Application.Current?.TryFindResource(key) as Geometry;
            return null;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    /// <summary>
    /// Maps an internal document-type key (Passport/Visa/Insurance/Work permit)
    /// to its vector geometry from Icons.xaml. Unknown / custom docs get a generic document icon.
    /// </summary>
    public class DocTypeToGeometryConverter : IValueConverter
    {
        // The lists that use this converter recycle their containers, so it runs again for every
        // row that scrolls into view and each call walked the resource tree up to App. The shapes
        // live in Icons.xaml rather than in a theme file, so a theme switch cannot change them and
        // holding on to them is safe. Only successful lookups are stored: caching a miss would
        // outlive whatever made it miss (Icons.xaml not merged yet) and hide the icon for good.
        private static readonly Dictionary<string, Geometry> _geometryByKey = new();

        public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var key = (value as string) switch
            {
                "Паспорт" => "IconDocPassport",
                "Віза" => "IconDocVisa",
                "Страховка" => "IconDocInsurance",
                "Дозвіл на роботу" => "IconDocWorkPermit",
                _ => "IconInvoices"
            };

            if (_geometryByKey.TryGetValue(key, out var cached))
                return cached;

            if (Application.Current?.TryFindResource(key) is not Geometry geometry)
                return null;

            _geometryByKey[key] = geometry;
            return geometry;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    public class ResourceKeyConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is string key && !string.IsNullOrEmpty(key))
                return Application.Current?.TryFindResource(key) as string ?? key;
            return value?.ToString() ?? "";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    public class FirstCharConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var s = value as string;
            return string.IsNullOrEmpty(s) ? "" : s[0].ToString();
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    public class HexToBrushConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            try
            {
                var hex = value?.ToString() ?? "#2196F3";
                var color = (Color)ColorConverter.ConvertFromString(hex);
                double opacity = 1.0;
                if (parameter is string p && double.TryParse(p, NumberStyles.Any, CultureInfo.InvariantCulture, out var o))
                    opacity = o;
                return new SolidColorBrush(color) { Opacity = opacity };
            }
            catch
            {
                return new SolidColorBrush(Color.FromRgb(0x21, 0x96, 0xF3));
            }
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }
}
