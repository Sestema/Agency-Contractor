using System;
using System.Linq;

namespace Win11DesktopApp.Services
{
    /// <summary>What the owner may choose as the password of a person. The server is open to the internet and asks the same (Auth.IsGoodPassword).</summary>
    public static class PhonePasswordRule
    {
        public const int Shortest = 8, Longest = 200;
        private static readonly string[] Known = ["password", "password1", "password123", "passw0rd", "qwertyui", "qwertyuiop", "qwerty12", "qwerty123", "1q2w3e4r", "1qaz2wsx", "admin123", "iloveyou", "1234567890", "0987654321",
            "heslo123", "heslo1234", "parol123", "parol1234", "пароль123", "йцукенгш"];

        /// <summary>The text of the mistake, empty when the password is good.</summary>
        public static string FindMistake(string password, string login)
        {
            var small = password.ToLowerInvariant();
            return password.Length is < Shortest or > Longest ? "PhonesPasswordShort"
                : password.Any(char.IsControl) || password.Trim() != password ? "PhonesPasswordSpaces"
                : small == login.Trim().ToLowerInvariant() ? "PhonesPasswordLogin"
                : small.Distinct().Count() < 4 || Known.Contains(small) || IsRow(small, 1) || IsRow(small, -1) ? "PhonesPasswordSimple"
                : string.Empty;

            static bool IsRow(string text, int step) => Enumerable.Range(1, text.Length - 1).All(i => text[i] - text[i - 1] == step);
        }
    }
}
