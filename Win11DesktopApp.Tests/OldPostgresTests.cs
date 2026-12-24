using System;
using System.IO;
using Win11DesktopApp.Services;
using Win11DesktopApp.ViewModels;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public sealed class OldPostgresTests : IDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("old-postgres").FullName;

        public void Dispose() => Directory.Delete(_folder, true);

        private static AppSettingsService.AppSettings Settings(bool active) => new()
        {
            DatabaseStorageMode = active ? "Postgres" : "Sqlite",
            PostgresHost = "other-pc",
            PostgresUsername = "somebody",
            PostgresConnectionString = "Host=other-pc",
            EncryptedPostgresPassword = "secret",
            PostgresMigrationCompletedAtUtc = "2026-01-01",
            PostgresEnabledAtUtc = active ? "2026-01-01" : "",
        };

        [Fact]
        public void PcThatWorksWithTheFolder_ForgetsTheOldLogin()
        {
            var settings = Settings(active: false);
            Assert.True(AppSettingsService.ForgetOldPostgres(settings, _folder));
            Assert.Equal("localhost", settings.PostgresHost);
            Assert.Equal("postgres", settings.PostgresUsername);
            Assert.Empty(settings.EncryptedPostgresPassword + settings.PostgresConnectionString + settings.PostgresMigrationCompletedAtUtc);
            Assert.False(AppSettingsService.ForgetOldPostgres(settings, _folder)); // nothing to save at the next start
        }

        [Fact]
        public void PcThatStillWorksWithPostgres_KeepsIt_UntilTheDataIsInTheFolder()
        {
            var settings = Settings(active: true);
            Assert.False(AppSettingsService.ForgetOldPostgres(settings, _folder));
            Assert.True(AppDataStorageFactory.IsOldPostgresEnabled(settings));
            Assert.Equal("secret", settings.EncryptedPostgresPassword);

            Directory.CreateDirectory(Path.Combine(_folder, "SQLite"));
            File.WriteAllText(Path.Combine(_folder, "SQLite", "moved-from-postgres.txt"), "");
            Assert.True(AppSettingsService.ForgetOldPostgres(settings, _folder));
            Assert.False(AppDataStorageFactory.IsOldPostgresEnabled(settings));
            Assert.Empty(settings.EncryptedPostgresPassword);
        }

        [Fact]
        public void ConnectedPc_IsOnline_OnlyWhenItAnsweredLatelyAndWasNotClosed()
        {
            var now = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
            ConnectedClientInfo Client(int minutesAgo, DateTime? closed = null) =>
                new() { MachineName = "PC", WindowsUser = "user", LastSeenAtUtc = now.AddMinutes(-minutesAgo), ClosedAtUtc = closed };

            Assert.True(DataSourceViewModel.ToPc(Client(1), now).IsOnline);
            Assert.False(DataSourceViewModel.ToPc(Client(5), now).IsOnline);
            Assert.False(DataSourceViewModel.ToPc(Client(1, now), now).IsOnline);
            Assert.Equal("user", DataSourceViewModel.ToPc(Client(1), now).Person);
        }
    }
}
