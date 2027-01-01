using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Win11DesktopApp.Services;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public sealed class DisplayCurrencyTests
    {
        [Theory]
        [InlineData("CZK", "Kč")]
        [InlineData("EUR", "€")]
        [InlineData(" eur ", "€")]
        [InlineData("USD", "$")]
        [InlineData("PLN", "zł")]
        [InlineData("zł", "zł")]
        [InlineData("", "Kč")]
        [InlineData(null, "Kč")]
        [InlineData("GBP", "Kč")] // not offered in the program
        public void EveryCurrency_HasItsSign(string? code, string symbol) => Assert.Equal(symbol, DisplayCurrency.SymbolOf(code));

        [Fact]
        public async Task AfterTheSignIn_TheCurrencyOfTheServerIsKnown_BeforeTheFinanceIsOpened()
        {
            var settings = new AppSettingsService.AppSettings();
            await ServerFinanceSettings.KeepFromServerAsync(settings, () => new ServerFinanceSettings("EUR", true), TimeSpan.FromSeconds(30));
            Assert.Equal(("EUR", true), (settings.SalaryDisplayCurrency, settings.SalaryHoursCustomPrecision));
        }

        [Fact]
        public async Task WithoutAnAnswer_TheLastKnownCurrencyStays_AndTheStartGoesOn()
        {
            var settings = new AppSettingsService.AppSettings { SalaryDisplayCurrency = "PLN" };
            await ServerFinanceSettings.KeepFromServerAsync(settings, () => throw new IOException("no connection"), TimeSpan.FromSeconds(30));
            await ServerFinanceSettings.KeepFromServerAsync(settings, () => null, TimeSpan.FromSeconds(30)); // an older server

            using var late = new ManualResetEventSlim();
            await ServerFinanceSettings.KeepFromServerAsync(settings, () => { late.Wait(); return new("USD", true); }, TimeSpan.FromMilliseconds(50));
            late.Set();
            Assert.Equal(("PLN", false), (settings.SalaryDisplayCurrency, settings.SalaryHoursCustomPrecision));
        }

        [Fact]
        public void NewsOfAnInstalledVersion_AreInTheLanguageOfTheProgram_OrInUkrainian()
        {
            var folder = Directory.CreateTempSubdirectory("notes").FullName;
            try
            {
                void Write(string language, string json) => File.WriteAllText(Path.Combine(folder, $"release-notes.{language}.json"), json);
                string News(string version, string? language) => string.Join("|", AppUpdateNotificationService.ReadInstalledNotes(folder, version, language));
                Write("uk", """{ "1.0.0": ["Одне", " ", "Друге"], "0.9.0": ["Старе"] }""");
                Write("cs", """{ "1.0.0": ["Jedno"] }""");
                Write("en", "broken");

                Assert.Equal("Jedno", News("v1.0.0", "cs"));
                Assert.Equal("Одне|Друге", News("1.0.0", "uk"));
                Assert.Equal("Старе", News("0.9.0", "cs")); // not written in Czech
                Assert.Equal("Одне|Друге", News("1.0.0", "en"));
                Assert.Equal("Одне|Друге", News("1.0.0", "ru"));
                Assert.Equal("Одне|Друге", News("1.0.0", null));
                Assert.Equal("", News("2.0.0", "cs"));
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        [Fact]
        public void TheNewestVersion_IsDescribedInAllLanguages()
        {
            var folder = Path.Combine(AppContext.BaseDirectory, "Resources", "ReleaseNotes");
            using var all = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "release-notes.uk.json")));
            var newest = all.RootElement.EnumerateObject().First();
            foreach (var language in new[] { "cs", "en", "ru" })
            {
                using var other = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, $"release-notes.{language}.json")));
                Assert.Equal(newest.Value.GetArrayLength(), other.RootElement.GetProperty(newest.Name).GetArrayLength());
            }
        }
    }
}
