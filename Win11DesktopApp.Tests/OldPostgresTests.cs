using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Win11DesktopApp.Services;
using Win11DesktopApp.ViewModels;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public sealed class OldPostgresTests : IDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("old-postgres").FullName;

        public void Dispose() => Directory.Delete(_folder, true);

        /// <summary>A PC that worked with PostgreSQL on one of the PCs until this version.</summary>
        private AppSettingsService OldPc()
        {
            var place = Path.Combine(_folder, "settings");
            Directory.CreateDirectory(place);
            File.WriteAllText(Path.Combine(place, "settings.json"), JsonSerializer.Serialize(new
            {
                RootFolderPath = Work,
                DatabaseStorageMode = "Postgres",
                PostgresConnectionString = "Host=other-pc",
                PostgresHost = "other-pc",
                EncryptedPostgresPassword = "old-secret",
                PostgresMigrationCompletedAtUtc = "2026-01-01",
                PostgresEnabledAtUtc = "2026-01-01",
            }));
            return new AppSettingsService(place, suppressStartupNotifications: true);
        }

        private string Work => Directory.CreateDirectory(Path.Combine(_folder, "work")).FullName;

        [Fact]
        public async Task PcOfTheOldPostgres_WorksWithTheFilesOfTheFolder_AndForgetsTheLogin()
        {
            var settings = OldPc();
            Assert.Equal(Work, settings.Settings.RootFolderPath);
            var folder = new FolderService(settings);
            var salaries = new SalaryDbService(folder);
            var storages = new AppDataStorageFactory(settings, folder, new CoreDbService(folder), new LocalDbService(folder, salaries), salaries);

            Assert.True(storages.IsSqliteMode);
            Assert.False(storages.IsPostgresRuntimeActiveAtStartup);
            object[] all =
            [
                storages.CreateCoreDatabaseStorage(), storages.CreateMonthPaymentsStorage(), storages.CreateAdvancesStorage(),
                storages.CreateSalaryHistoryStorage(), storages.CreateActivityLogStorage(), storages.CreateArchiveLogStorage(),
            ];
            Assert.All(all, storage => Assert.DoesNotContain("Postgres", storage.GetType().Name));
            Assert.Throws<InvalidOperationException>(() => PostgresConnectionFactory.OpenConnection(settings));

            await settings.SaveSettingsImmediate();
            var saved = File.ReadAllText(Path.Combine(_folder, "settings", "settings.json"));
            Assert.DoesNotContain("other-pc", saved);
            Assert.DoesNotContain("old-secret", saved);
        }

        /// <summary>On 25.12.2026 the daily copy of such a PC wrote its old database over the salaries of the folder.</summary>
        [Fact]
        public async Task DailyCopy_OnlyReadsTheFolder()
        {
            var settings = OldPc();
            var folder = new FolderService(settings);
            var databases = Directory.CreateDirectory(folder.GetSqliteFolder()).FullName;
            foreach (var name in new[] { "app.db", "core.db", "employee_index.db", "salary_2026_06.db" })
                File.WriteAllText(Path.Combine(databases, name), "newest " + name);
            Dictionary<string, string> Read(string place) => Directory.GetFiles(place, "*.db").ToDictionary(file => Path.GetFileName(file), File.ReadAllText);
            var before = Read(databases);

            var result = await new DailySqliteBackupService(folder).CreateTodayBackupIfNeededAsync(default);

            Assert.True(result.Created, result.Message);
            Assert.Equal(before, Read(databases));
            Assert.Equal(before, Read(result.BackupFolderPath));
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
