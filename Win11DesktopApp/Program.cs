using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Windows;
using Velopack;
using Win11DesktopApp.Services;

namespace Win11DesktopApp
{
    public static class Program
    {
        private const string AppMutexName = @"Local\AgencyContractor.Win11DesktopApp";
        public const string RestartArgument = "--restart";
        private const string AccountsArgument = "--accounts";

        /// <summary>This run was started by the program itself, after a switch or a change of the settings.</summary>
        internal static bool IsRestart { get; private set; }
        internal static bool ShowsAccounts { get; private set; }

        [STAThread]
        public static void Main(string[] args)
        {
            VelopackApp.Build().Run();

            var isRestart = IsRestart = HasFlag(args, RestartArgument);
            ShowsAccounts = HasFlag(args, AccountsArgument);
            using var mutex = new Mutex(initiallyOwned: false, AppMutexName);
            if (!TryAcquireMutex(mutex, isRestart))
            {
                AppMessageBox.Show(
                    ResolveSingleInstanceMessage(),
                    "Agency Contractor",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            try
            {
                var app = new App();
                app.InitializeComponent();
                app.Run();
            }
            finally
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                }
            }
        }

        public static ProcessStartInfo CreateRestartStartInfo(string exePath, bool showsAccounts = false)
        {
            return new ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                Arguments = showsAccounts ? $"{RestartArgument} {AccountsArgument}" : RestartArgument
            };
        }

        private static bool HasFlag(string[] args, string flag) =>
            args.Any(argument => string.Equals(argument, flag, StringComparison.OrdinalIgnoreCase));

        private static bool TryAcquireMutex(Mutex mutex, bool isRestart)
        {
            try
            {
                return isRestart
                    ? mutex.WaitOne(TimeSpan.FromSeconds(20))
                    : mutex.WaitOne(TimeSpan.Zero);
            }
            catch (AbandonedMutexException)
            {
                return true;
            }
        }

        private static string ResolveSingleInstanceMessage()
        {
            const string fallback = "Програма вже запущена. Закрийте інше вікно або використовуйте вже відкриту програму.";
            try
            {
                var lang = "uk";
                var settingsPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "AgencyContractor",
                    "settings.json");
                if (File.Exists(settingsPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
                    if (doc.RootElement.TryGetProperty("LanguageCode", out var langProp))
                    {
                        var code = langProp.GetString();
                        if (!string.IsNullOrWhiteSpace(code))
                            lang = code.Trim();
                    }
                }

                var dict = LanguageService.LoadDictionary(lang);
                if (dict.Contains("SingleInstanceAlreadyRunning")
                    && dict["SingleInstanceAlreadyRunning"] is string text
                    && !string.IsNullOrWhiteSpace(text)
                    && text != "SingleInstanceAlreadyRunning")
                {
                    return text;
                }
            }
            catch
            {
            }

            return fallback;
        }
    }
}
