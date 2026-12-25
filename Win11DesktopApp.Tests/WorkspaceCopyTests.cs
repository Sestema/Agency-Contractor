using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Xunit;

namespace Win11DesktopApp.Tests
{
    /// <summary>A copy of a workspace made in Explorer, on the same PC as the original: what is done in it stays in it.</summary>
    public sealed class WorkspaceCopyTests : IDisposable
    {
        private const string Firm = "Alfa s.r.o.";
        private readonly string _root = Directory.CreateTempSubdirectory("workspace-copy-").FullName;
        private string Original => Path.Combine(_root, "Agency");
        private string Copy => Path.Combine(_root, "Agency test");

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(_root, recursive: true);
        }

        private sealed record Opened(AppSettingsService Settings, FolderService Folders, SalaryDbService Salaries, LocalDbService LocalDb, EmployeeIndexDbService Index,
            CompanyService Companies, EmployeeService Employees, FinanceService Finance, RecentlyDeletedService Deleted);

        /// <summary>As after a start of the program with this folder.</summary>
        private Opened Open(string folder)
        {
            Directory.CreateDirectory(folder);
            var settings = new AppSettingsService(Path.Combine(_root, "settings " + Path.GetFileName(folder)), suppressStartupNotifications: true);
            settings.Settings.RootFolderPath = folder;
            var folders = new FolderService(settings);
            folders.EnsureWorkspacePassport();
            var salaries = new SalaryDbService(folders);
            var localDb = new LocalDbService(folders, salaries);
            var index = new EmployeeIndexDbService(folders);
            var tags = new TagCatalogService(new DocumentLocalizationService());
            var profile = new CurrentProfileService();
            var companies = new CompanyService(tags, settings, new PersistenceService(settings, folders), folders, index);
            var employees = new EmployeeService(settings, tags, folders, employeeIndexDbService: index, currentProfileService: profile, companyService: companies);
            companies.InitializeEmployeeService(employees);
            var finance = new FinanceService(folders, salaries, localDb, companies, index, suppressStartupNotifications: true);
            return new Opened(settings, folders, salaries, localDb, index, companies, employees, finance,
                new RecentlyDeletedService(folders, employees, profile, finance, employeeIndexDbService: index, companyService: companies));
        }

        private static string AddPerson(Opened place, string id)
        {
            var folder = Path.Combine(place.Folders.GetEmployeesFolder(Firm), id + "_Test - 01.01.2026");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "employee.json"),
                JsonSerializer.Serialize(new EmployeeData { UniqueId = id, FirstName = id, LastName = "Test", StartDate = "01.01.2026", Status = "Active" }));
            place.Employees.SyncEmployeeIndexForFolder(folder, Firm);
            return folder;
        }

        private void CopyInExplorer()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var folder in Directory.GetDirectories(Original, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Copy + folder[Original.Length..]);
            foreach (var file in Directory.GetFiles(Original, "*", SearchOption.AllDirectories))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Copy + file[Original.Length..])!);
                File.Copy(file, Copy + file[Original.Length..]);
            }
        }

        private static Dictionary<string, string> Everything(string folder) =>
            Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(file => file[folder.Length..],
                file => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))));

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task DeletedForGoodInTheCopy_StaysInTheOriginal(bool byHand)
        {
            var original = Open(Original);
            await original.Companies.AddCompanyAsync(new EmployerCompany { Name = Firm }, new AgencyCompany { Name = "Agency" });
            var folder = AddPerson(original, "ivan");
            var item = original.Deleted.MoveEmployeeToRecentlyDeleted(new EmployeeSummary { UniqueId = "ivan", FirmName = Firm, EmployeeFolder = folder, FullName = "ivan Test" }).Item!;
            Assert.True(Directory.Exists(item.DeletedEmployeeFolder));
            if (!byHand) // its time is over: the program removes it at the start
            {
                var manifest = Directory.GetFiles(Original, "*.json", SearchOption.AllDirectories).Single(file => File.ReadAllText(file).Contains(item.Id));
                var items = JsonSerializer.Deserialize<List<Dictionary<string, object>>>(File.ReadAllText(manifest))!;
                items[0][nameof(RecentlyDeletedItem.PurgeAfterUtc)] = DateTime.UtcNow.AddDays(-1);
                File.WriteAllText(manifest, JsonSerializer.Serialize(items));
            }
            CopyInExplorer();
            var before = Everything(Original);

            var copy = Open(Copy);
            var there = Assert.Single(copy.Deleted.GetAllItems());
            Assert.StartsWith(Copy + "\\", there.DeletedEmployeeFolder);
            Assert.True(Directory.Exists(there.DeletedEmployeeFolder));
            if (byHand)
                Assert.True(copy.Deleted.DeletePermanently(item.Id).Success);
            else
                Assert.Equal(1, copy.Deleted.PurgeExpired());

            Assert.False(Directory.Exists(there.DeletedEmployeeFolder));
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Assert.Equal(before, Everything(Original));
        }

        [Fact]
        public async Task WholePaths_LeadIntoTheCopy()
        {
            var original = Open(Original);
            await original.Companies.AddCompanyAsync(new EmployerCompany { Name = Firm }, new AgencyCompany { Name = "Agency" });
            var folder = AddPerson(original, "ivan");
            CopyInExplorer();
            var mine = Copy + folder[Original.Length..];
            var copy = Open(Copy);

            Assert.Equal(mine, copy.Folders.OwnPath(folder));
            Assert.Equal(mine, copy.Finance.ResolveEmployeeFolder(folder)); // also without the number of the person
            Assert.Equal(folder, original.Folders.OwnPath(folder));
            Assert.Equal(folder, original.Folders.OwnPath(mine)); // and the other way round
            Assert.Equal(mine, copy.Folders.OwnPath(mine));
            Assert.Equal(Copy, copy.Folders.OwnPath(Copy));

            // What is not of this agency is left alone.
            foreach (var other in new[] { "", @"Alfa\x", @"Z:\Agency\Alfa\x", Path.Combine(_root, "Something", "x"), Path.GetTempPath() })
                Assert.Equal(other, copy.Folders.OwnPath(other));
            var foreign = Path.Combine(_root, "Foreign");
            Open(foreign);
            Assert.Equal(Path.Combine(foreign, "Beta", "x"), copy.Folders.OwnPath(Path.Combine(foreign, "Beta", "x")));
        }

        [Fact]
        public void BothAreInTheList_ButNotTheSameFolderTwice()
        {
            Open(Original);
            CopyInExplorer();
            var settings = new AppSettingsService(Path.Combine(_root, "settings"), suppressStartupNotifications: true);
            var workspaces = new WorkspaceSwitchService(settings, new FolderService(settings), new NavigationService(new Nothing()), new CurrentProfileService());
            settings.Settings.Workspaces = [];

            Assert.Equal("WorkspaceAdded", workspaces.TryAddWorkspace(Original, allowCreatePassport: false).Message);
            var added = workspaces.TryAddWorkspace(Copy, allowCreatePassport: false);
            Assert.Equal((true, "WorkspaceCopyAddedFmt"), (added.Success, added.Message));
            Assert.Equal([Original, Copy], settings.Settings.Workspaces.Select(entry => entry.Path));
            Assert.Equal("WorkspaceAlreadyAdded", workspaces.TryAddWorkspace(Copy + "\\", allowCreatePassport: false).Message);

            settings.Settings.Workspaces.RemoveAt(1);
            settings.Settings.DatabaseStorageMode = DatabaseStorageModes.Postgres;
            Assert.Equal("WorkspaceCopyPostgres", workspaces.TryAddWorkspace(Copy, allowCreatePassport: false).Message);
        }

        [Fact]
        public async Task TwoWithTheSameNumber_KeepTheirOwnCurrency()
        {
            Open(Original);
            CopyInExplorer();
            var place = Path.Combine(_root, "settings");
            var run = new AppSettingsService(place, suppressStartupNotifications: true);
            run.Settings.RootFolderPath = Original;
            run.Settings.SalaryDisplayCurrency = "EUR";
            run.Settings.Workspaces = [new() { Path = Original, WorkspaceId = "same" }, new() { Path = Copy, WorkspaceId = "same" }];
            await run.SaveSettingsImmediate();

            await SwitchTo(Copy);
            Assert.Equal("CZK", run.Settings.SalaryDisplayCurrency);
            run.Settings.SalaryDisplayCurrency = "PLN";
            await SwitchTo(Original);
            Assert.Equal("EUR", run.Settings.SalaryDisplayCurrency);
            await SwitchTo(Copy);
            Assert.Equal("PLN", run.Settings.SalaryDisplayCurrency);

            async Task SwitchTo(string folder)
            {
                run.BeginWorkspaceHandoff();
                run.Settings.PendingWorkspacePath = folder;
                await run.SaveSettingsImmediate();
                run = new AppSettingsService(place, suppressStartupNotifications: true);
            }
        }

        private sealed class Nothing : IServiceProvider
        {
            public object? GetService(Type serviceType) => null;
        }
    }
}
