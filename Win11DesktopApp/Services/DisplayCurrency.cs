using System;

namespace Win11DesktopApp.Services
{
    /// <summary>The currency chosen for the finance of a folder. Only a sign beside the amounts: nothing is converted.</summary>
    public static class DisplayCurrency
    {
        public static string Normalize(string? value) => (value ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "EUR" or "€" => "EUR",
            "USD" or "$" => "USD",
            "PLN" or "ZŁ" or "ZL" => "PLN",
            _ => "CZK"
        };

        public static string SymbolOf(string? value) => Normalize(value) switch
        {
            "EUR" => "€",
            "USD" => "$",
            "PLN" => "zł",
            _ => "Kč"
        };
    }
}
