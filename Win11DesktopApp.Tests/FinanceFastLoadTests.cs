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
    /// <summary>
    /// Opening a month reads the salary history of all people over one database connection and looks at the
    /// employee folders once. These tests check that it finds the same people, folders and debts as before,
    /// and that nothing is kept between two openings (several PCs work on the same data over OneDrive).
    /// </summary>
    public sealed class FinanceFastLoadTests : IDisposable
    {
        private static readonly DateTime Now = new(DateTime.Today.Year, DateTime.Today.Month, 1);
        private static readonly DateTime Last = Now.AddMonths(-1);
        private static readonly DateTime Before = Now.AddMonths(-2);
        private const string Alfa = "Alfa s.r.o.";
        private const string Beta = "Beta a.s.";

        private readonly string _root = Path.Combine(Path.GetTempPath(), "AgencyFastLoadTests_" + Guid.NewGuid().ToString("N"));
        private readonly FolderService _folders;
        private readonly SalaryDbService _salaries;
        private readonly LocalDbService _localDb;
        private readonly CompanyService _companies;
        private readonly EmployeeService _employees;
        private readonly FinanceService _finance;

        public FinanceFastLoadTests()
        {
            var data = Path.Combine(_root, "data");
            Directory.CreateDirectory(data);
            var settings = new AppSettingsService(Path.Combine(_root, "settings"), suppressStartupNotifications: true);
            settings.Settings.RootFolderPath = data;
            _folders = new FolderService(settings);
            _salaries = new SalaryDbService(_folders);
            _localDb = new LocalDbService(_folders, _salaries);
            var index = new EmployeeIndexDbService(_folders);
            var tags = new TagCatalogService(new DocumentLocalizationService());
            var profile = new CurrentProfileService();
            var rename = new FirmFinanceRenameService(
                new AppDataStorageFactory(settings, _folders, new CoreDbService(_folders), _localDb, _salaries),
                _folders, new SharedOperationLockService(_folders, profile));
            _companies = new CompanyService(tags, settings, new PersistenceService(settings, _folders), _folders, index,
                firmFinanceRenameService: rename, vacancyService: new VacancyService(_folders));
            _employees = new EmployeeService(settings, tags, _folders, employeeIndexDbService: index, currentProfileService: profile, companyService: _companies);
            _companies.InitializeEmployeeService(_employees);
            _finance = new FinanceService(_folders, _salaries, _localDb, _companies, index, suppressStartupNotifications: true, firmFinanceRenameService: rename);
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(_root, recursive: true);
        }

        private async Task Firms()
        {
            foreach (var name in new[] { Alfa, Beta })
                await _companies.AddCompanyAsync(new EmployerCompany { Name = name, CreatedAt = new DateTime(2026, 1, 1) }, new AgencyCompany { Name = "Agency" });
        }

        private string Person(string firm, string id)
        {
            var folder = Path.Combine(_folders.GetEmployeesFolder(firm), id + "_Test - 01.01.2026");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "employee.json"),
                JsonSerializer.Serialize(new EmployeeData { UniqueId = id, FirstName = id, LastName = "Test", StartDate = "01.01.2026", Status = "Active" }));
            _employees.SyncEmployeeIndexForFolder(folder, firm);
            return folder;
        }

        private void Paid(DateTime month, string firm, string id, string folder, decimal net)
        {
            // Like the app: a row that is already saved is read first, then changed and saved.
            var saved = _salaries.LoadMonthPayments(month.Year, month.Month).entries.FirstOrDefault(e => e.EmployeeId == id && e.FirmName == firm);
            if (saved != null)
            {
                saved.HoursWorked = net >= 0 ? net / 100 : 0;
                saved.Advance = net >= 0 ? 0 : -net;
                saved.SavedNetSalary = net;
                _salaries.SaveMonthPayments(month.Year, month.Month, new[] { saved }, Array.Empty<FirmExpense>());
                _finance.SaveSalaryHistoryRecord(folder, _finance.BuildHistoryRecord(saved, month.Year, month.Month, new List<CustomSalaryField>()));
                return;
            }

            var entry = new SalaryEntry
            {
                FirmName = firm, EmployeeId = id, EmployeeFolder = folder, FullName = id + " Test",
                // The net pay is counted from hours, rate and advance: a debt comes from an advance bigger than the pay.
                HoursWorked = net >= 0 ? net / 100 : 0, HourlyRate = 100, Advance = net >= 0 ? 0 : -net, SavedNetSalary = net, Status = "paid"
            };
            _salaries.SaveMonthPayments(month.Year, month.Month, new[] { entry }, Array.Empty<FirmExpense>());
            _finance.SaveSalaryHistoryRecord(folder, _finance.BuildHistoryRecord(entry, month.Year, month.Month, new List<CustomSalaryField>()));
        }

        /// <summary>A folder as another PC wrote it: same folder name, a root that does not exist here.</summary>
        private static string FromOtherPc(string folder)
            => Path.Combine(@"C:\Users\SomeoneElse\OneDrive\Agency", Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(folder)))!,
                Path.GetFileName(Path.GetDirectoryName(folder))!, Path.GetFileName(folder));

        [Fact]
        public async Task OneLookAtTheFolders_FindsTheSameFolder_AsTheSearchFirmByFirm()
        {
            await Firms();
            var ivan = Person(Alfa, "ivan");
            var olha = Person(Beta, "olha");
            var archived = Path.Combine(_folders.GetArchiveFolder(), "petr_Test - 01.01.2026");
            Directory.CreateDirectory(archived);

            var inputs = new[]
            {
                ivan, olha, FromOtherPc(ivan), FromOtherPc(olha), FromOtherPc(olha).ToUpperInvariant(), FromOtherPc(olha) + "\\",
                FromOtherPc(olha) + ".", @"C:\Elsewhere\Firm\Працівники\petr_Test - 01.01.2026", @"C:\Elsewhere\nobody_Test - 01.01.2026", "",
            };
            var lookup = _finance.CreateEmployeeFolderLookup();
            foreach (var input in inputs)
            {
                foreach (var id in new string?[] { null, "", "olha", "unknown-id" })
                    Assert.Equal(_finance.ResolveEmployeeFolder(input, id), _finance.ResolveEmployeeFolder(input, id, lookup));
            }

            // It really finds them: another PC's path leads to the folder here.
            Assert.Equal(olha, _finance.ResolveEmployeeFolder(FromOtherPc(olha), null, lookup));
            Assert.Equal(archived, _finance.ResolveEmployeeFolder(@"C:\Elsewhere\Firm\Працівники\petr_Test - 01.01.2026", null, lookup));
        }

        [Fact]
        public async Task PersonMovedToAnotherFirm_IsFoundThereAtTheNextOpening()
        {
            await Firms();
            var ivan = Person(Alfa, "ivan");
            var first = _finance.CreateEmployeeFolderLookup();
            Assert.Equal(ivan, _finance.ResolveEmployeeFolder(FromOtherPc(ivan), null, first));

            // Moved on another PC; OneDrive brought the change here.
            var moved = Path.Combine(_folders.GetEmployeesFolder(Beta), Path.GetFileName(ivan));
            Directory.Move(ivan, moved);

            var next = _finance.CreateEmployeeFolderLookup();
            Assert.Equal(moved, _finance.ResolveEmployeeFolder(FromOtherPc(ivan), null, next));
            Assert.Equal(_finance.ResolveEmployeeFolder(FromOtherPc(ivan)), _finance.ResolveEmployeeFolder(FromOtherPc(ivan), null, next));
        }

        [Fact]
        public async Task HistoryOfManyPeople_IsTheSameAsReadingThemOneByOne()
        {
            await Firms();
            var people = new List<(string id, string folder)>();
            for (var i = 0; i < 6; i++)
            {
                var firm = i % 2 == 0 ? Alfa : Beta;
                var id = "p" + i;
                var folder = Person(firm, id);
                people.Add((id, folder));
                if (i == 5) continue; // one person without any history
                Paid(Before, firm, id, folder, 1000 + i);
                Paid(Last, firm, id, folder, -100 * i);
            }
            people.Add(("", people[1].folder));               // no number, found by the folder
            people.Add(("nobody", @"C:\Elsewhere\nobody"));   // nobody at all

            var many = _localDb.GetSalaryHistoryMany(people.Select(p => (p.id, p.folder)).ToList());
            Assert.Equal(people.Count, many.Count);
            for (var i = 0; i < people.Count; i++)
            {
                var one = _localDb.GetSalaryHistory(people[i].id, people[i].folder);
                Assert.Equal(JsonSerializer.Serialize(one), JsonSerializer.Serialize(many[i]));
            }
            Assert.Equal(2, many[0].Count);
            Assert.Empty(many[5]);
            Assert.Empty(many[7]);
        }

        [Fact]
        public async Task DebtOfManyPeople_IsTheSameAsForEachPersonAlone()
        {
            await Firms();
            var requests = new List<(string requestKey, string employeeId, string employeeFolder, string firmName)>();
            for (var i = 0; i < 6; i++)
            {
                var firm = i % 2 == 0 ? Alfa : Beta;
                var id = "p" + i;
                var folder = Person(firm, id);
                Paid(Before, firm, id, folder, -500);
                Paid(Last, firm, id, folder, i % 3 == 0 ? -(i + 1) * 100m : 800);
                requests.Add(("k" + i, i == 4 ? "" : id, i == 2 ? FromOtherPc(folder) : folder, firm));
            }

            var all = _finance.CalculateCarriedDebtForEntries(requests, Now.Year, Now.Month);
            foreach (var request in requests)
                Assert.Equal(_finance.CalculateCarriedDebtForEntries(new[] { request }, Now.Year, Now.Month)[request.requestKey], all[request.requestKey]);
            Assert.Equal(100m, all["k0"]);
            Assert.Equal(0m, all["k1"]);
            Assert.Equal(400m, all["k3"]);
        }

        [Fact]
        public async Task DebtSeesWhatWasJustWritten_NothingIsKeptBetweenTwoOpenings()
        {
            await Firms();
            var ivan = Person(Alfa, "ivan");
            decimal Debt() => _finance.CalculateCarriedDebtForEntries(new[] { ("k", "ivan", ivan, Alfa) }, Now.Year, Now.Month)["k"];

            Assert.Equal(0m, Debt());
            Paid(Last, Alfa, "ivan", ivan, -1500);
            Assert.Equal(1500m, Debt());
            Paid(Last, Alfa, "ivan", ivan, 200);   // corrected on this or another PC
            Assert.Equal(0m, Debt());
            Paid(Last, Alfa, "ivan", ivan, -700);
            Assert.Equal(700m, Debt());
        }
    }
}
