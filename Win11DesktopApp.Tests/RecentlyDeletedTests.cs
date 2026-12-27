using System;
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
    public sealed class RecentlyDeletedTests : IDisposable
    {
        private const string Firm = "Alfa s.r.o.";
        private readonly string _base = Directory.CreateTempSubdirectory("recently-deleted-").FullName;
        private readonly FolderService _folders;
        private readonly EmployeeService _employees;
        private readonly LocalDbService _localDb;
        private readonly SqliteEmployeeHistoryStorage _history;
        private readonly RecentlyDeletedService _deleted;

        public RecentlyDeletedTests()
        {
            var settings = new AppSettingsService(Path.Combine(_base, "settings"), suppressStartupNotifications: true);
            settings.Settings.RootFolderPath = Path.Combine(_base, "Agency");
            Directory.CreateDirectory(settings.Settings.RootFolderPath);
            _folders = new FolderService(settings);
            _localDb = new LocalDbService(_folders, new SalaryDbService(_folders));
            _history = new SqliteEmployeeHistoryStorage(_localDb);
            var profile = new CurrentProfileService();
            _employees = new EmployeeService(settings, new TagCatalogService(new DocumentLocalizationService()), _folders, currentProfileService: profile);
            _deleted = new RecentlyDeletedService(_folders, _employees, profile, localDbService: _localDb);
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(_base, recursive: true);
        }

        private string Home => Path.Combine(_folders.GetRecentlyDeletedFolder(), "Employees");
        private string Manifest => Path.Combine(_folders.GetRecentlyDeletedFolder(), "manifest.json");

        private string AddPerson(string id, string? folder = null, string archivedFrom = "")
        {
            folder ??= Path.Combine(_folders.GetEmployeesFolder(Firm), id + "_Test - 01.01.2026");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "employee.json"),
                JsonSerializer.Serialize(new EmployeeData { UniqueId = id, FirstName = id, LastName = "Test", StartDate = "01.01.2026", Status = "Active", ArchivedFromFirm = archivedFrom }));
            _history.InsertEmployeeHistory(id, folder, Firm, new EmployeeHistoryEntry { EventType = "Created", Action = "Created" });
            return folder;
        }

        private RecentlyDeletedItem Delete(string id) => _deleted.MoveEmployeeToRecentlyDeleted(
            new EmployeeSummary { UniqueId = id, FirmName = Firm, EmployeeFolder = AddPerson(id), FullName = id + " Test" }).Item!;

        private void Write(params RecentlyDeletedItem[] items) => File.WriteAllText(Manifest, JsonSerializer.Serialize(items));

        /// <summary>As another PC with another Windows user has written it.</summary>
        private static RecentlyDeletedItem FromAnotherPc(RecentlyDeletedItem item)
        {
            item.OriginalEmployeeFolder = @"Q:\Users\other\OneDrive\Agency\Alfa s.r.o\Employees\" + Path.GetFileName(item.OriginalEmployeeFolder);
            item.DeletedEmployeeFolder = @"Q:\Users\other\OneDrive\Agency\Recently Deleted\Employees\" + Path.GetFileName(item.DeletedEmployeeFolder);
            return item;
        }

        [Fact]
        public void DeletedOnAnotherPc_StaysInTheListAndComesBackIntoTheFirmHere()
        {
            var item = Delete("ivan");
            Write(FromAnotherPc(item));

            var shown = Assert.Single(_deleted.GetAllItems());
            Assert.StartsWith(Home, shown.DeletedEmployeeFolder);
            Assert.Single(JsonDocument.Parse(File.ReadAllText(Manifest)).RootElement.EnumerateArray());

            Assert.True(_deleted.RestoreEmployee(item.Id).Success);
            Assert.True(File.Exists(Path.Combine(_folders.GetEmployeesFolder(Firm), "ivan_Test - 01.01.2026", "employee.json")));
            Assert.Empty(_deleted.GetAllItems());
        }

        [Fact]
        public void FilesThatAreNotHereYet_DoNotTakeThePersonOutOfTheList()
        {
            var item = Delete("ivan");
            Directory.Move(item.DeletedEmployeeFolder, _base + @"\later");
            Assert.Empty(_deleted.GetAllItems());
            Assert.Equal(0, _deleted.PurgeExpired());
            Directory.Move(_base + @"\later", item.DeletedEmployeeFolder);
            Assert.Equal(item.Id, Assert.Single(_deleted.GetAllItems()).Id);
        }

        [Fact]
        public void LostPeople_ComeBackWithThirtyNewDays()
        {
            _deleted.EnsureStorage();
            AddPerson("ivan", Path.Combine(Home, "ivan_Test - 01.01.2026__1a2b3c4d"), archivedFrom: Firm);
            AddPerson("petro", Path.Combine(Home, "petro_Test - 01.01.2026__5e6f7a8b"));
            AddPerson("petro"); // works again
            Directory.CreateDirectory(Path.Combine(Home, "no card"));

            Assert.Equal(0, _deleted.PurgeExpired());
            var item = Assert.Single(_deleted.GetAllItems());
            Assert.Equal(("ivan", Firm, 30), (item.UniqueId, item.FirmName, item.DaysRemaining));
            _deleted.PurgeExpired();
            Assert.Equal(item.Id, Assert.Single(_deleted.GetAllItems()).Id);
            Assert.True(Directory.Exists(Path.Combine(Home, "no card")));

            Assert.True(_deleted.RestoreEmployee(item.Id).Success);
            Assert.True(Directory.Exists(Path.Combine(_folders.GetEmployeesFolder(Firm), "ivan_Test - 01.01.2026")));
        }

        [Fact]
        public void BrokenList_IsLeftAlone()
        {
            _deleted.EnsureStorage();
            AddPerson("ivan", Path.Combine(Home, "ivan__1a2b3c4d"));
            File.WriteAllText(Manifest, "[{ broken");
            Assert.Equal(0, _deleted.PurgeExpired());
            Assert.Equal("[{ broken", File.ReadAllText(Manifest));
            Assert.True(Directory.Exists(Path.Combine(Home, "ivan__1a2b3c4d")));
        }

        [Fact]
        public void AfterThirtyDays_FilesAndHistoryGo_ButWhoeverWorksKeepsTheHistory()
        {
            var ivan = Delete("ivan");
            var petro = Delete("petro");
            var fresh = Delete("fresh");
            AddPerson("petro");
            ivan.PurgeAfterUtc = petro.PurgeAfterUtc = DateTime.UtcNow.AddMinutes(-1);
            Write(FromAnotherPc(ivan), petro, fresh);

            Assert.Equal(2, _deleted.PurgeExpired());
            Assert.Equal("fresh", Assert.Single(_deleted.GetAllItems()).UniqueId);
            Assert.Single(Directory.GetDirectories(Home));
            Assert.Empty(_history.GetEmployeeHistory("ivan"));
            Assert.NotEmpty(_history.GetEmployeeHistory("petro"));
            Assert.NotEmpty(_history.GetEmployeeHistory("fresh"));
        }

        [Fact]
        public void OpenFile_KeepsThePersonInTheListUntilTheFilesAreGone()
        {
            var item = Delete("ivan");
            using (new FileStream(Path.Combine(item.DeletedEmployeeFolder, "employee.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(_deleted.DeletePermanently(item.Id).Success);
                Assert.Equal(0, Assert.Single(_deleted.GetAllItems()).DaysRemaining);
            }
            Assert.Equal(1, _deleted.PurgeExpired());
            Assert.False(Directory.Exists(item.DeletedEmployeeFolder));
            Assert.Empty(_deleted.GetAllItems());
        }
    }
}
