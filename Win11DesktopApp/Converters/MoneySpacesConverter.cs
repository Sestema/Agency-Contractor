using System;
using System.Globalization;
using System.Windows.Data;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Converters
{
    /// <summary>
    /// Shows a total as "362 712" (spaces between thousands, whole crowns), the same way across the finance page.
    /// With ConverterParameter="hours" it shows hours instead: "30 499" or "30 499.5".
    /// </summary>
    public sealed class MoneySpacesConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            decimal? number = value switch
            {
                decimal amount => amount,
                double d => (decimal)d,
                int whole => whole,
                _ => null
            };
            if (number == null)
                return value?.ToString() ?? string.Empty;

            return string.Equals(parameter as string, "hours", StringComparison.OrdinalIgnoreCase)
                ? SalaryViewModel.FormatHours(number.Value)
                : SalaryViewModel.FormatMoneyWhole(number.Value);
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }
}
