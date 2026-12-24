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
    /// <summary>Renames a firm through the real CompanyService and checks that nothing stays under the old name.</summary>
    public sealed class FirmRenameTests : IDisposable
    {
        private const string Old = "Alfa s.r.o.";
        private const string New = "Beta s.r.o."; // sorted after the old name: a leftover old row would win
        private static readonly DateTime Now = new(DateTime.Today.Year, DateTime.Today.Month, 1);
        private static readonly DateTime Last = Now.AddMonths(-1);

        private readonly string _root = Path.Combine(Path.GetTempPath(), "AgencyFirmRenameTests_" + Guid.NewGuid().ToString("N"));
        private readonly FolderService _folders;
        private readonly SalaryDbService _salaries;
        private readonly CompanyService _companies;
        private readonly EmployeeService _employees;
        private readonly FinanceService _finance;
        private readonly VacancyService _vacancies;
        private readonly RecentlyDeletedService _deleted;
        private readonly SalaryMonthDisplayService _display;
        private readonly EmployerCompany _firm = new() { Name = Old, CreatedAt = new DateTime(2026, 1, 1) };

        public FirmRenameTests()
        {
            var data = Path.Combine(_root, "data");
            Directory.CreateDirectory(data);
            var settings = new AppSettingsService(Path.Combine(_root, "settings"), suppressStartupNotifications: true);
            settings.Settings.RootFolderPath = data;
            _folders = new FolderService(settings);
            _salaries = new SalaryDbService(_folders);
            var localDb = new LocalDbService(_folders, _salaries);
            var index = new EmployeeIndexDbService(_folders);
            var tags = new TagCatalogService(new DocumentLocalizationService());
            var profile = new CurrentProfileService();
            var rename = new FirmFinanceRenameService(
                new AppDataStorageFactory(settings, _folders, new CoreDbService(_folders), localDb, _salaries),
                _folders, new SharedOperationLockService(_folders, profile));
            _vacancies = new VacancyService(_folders);
            _companies = new CompanyService(tags, settings, new PersistenceService(settings, _folders), _folders, index,
                firmFinanceRenameService: rename, vacancyService: _vacancies);
            _employees = new EmployeeService(settings, tags, _folders, employeeIndexDbService: index, currentProfileService: profile, companyService: _companies);
            _companies.InitializeEmployeeService(_employees);
            _finance = new FinanceService(_folders, _salaries, localDb, _companies, index, suppressStartupNotifications: true, firmFinanceRenameService: rename);
            _deleted = new RecentlyDeletedService(_folders, _employees, profile, _finance, employeeIndexDbService: index, companyService: _companies);
            _display = new SalaryMonthDisplayService(_finance, _employees, _companies, _deleted);
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(_root, recursive: true);
        }

        private async Task<string> AddPerson(string id)
        {
            if (_companies.Companies.Count == 0)
                await _companies.AddCompanyAsync(_firm, new AgencyCompany { Name = "Agency" });
            var folder = Path.Combine(_folders.GetEmployeesFolder(_firm.Name), id + "_Test - 01.01.2026");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "employee.json"),
                JsonSerializer.Serialize(new EmployeeData { UniqueId = id, FirstName = id, LastName = "Test", StartDate = "01.01.2026", Status = "Active" }));
            _employees.SyncEmployeeIndexForFolder(folder, _firm.Name);
            return folder;
        }

        private void Save(DateTime month, string id, string folder, decimal hours, decimal net, string status, decimal advance = 0)
        {
            var entry = new SalaryEntry
            {
                FirmName = _firm.Name, EmployeeId = id, EmployeeFolder = folder, FullName = id + " Test",
                HoursWorked = hours, HourlyRate = 100, Advance = advance, SavedNetSalary = net, Status = status
            };
            _salaries.SaveMonthPayments(month.Year, month.Month, new[] { entry }, Array.Empty<FirmExpense>());
            if (status == "paid")
                _finance.SaveSalaryHistoryRecord(folder, _finance.BuildHistoryRecord(entry, month.Year, month.Month, new List<CustomSalaryField>()));
        }

        private async Task Rename(string to)
        {
            var from = _firm.Name;
            _firm.Name = to;
            Assert.True(await _companies.UpdateCompanyAsync(_firm, from));
        }

        private string NewFolder(string oldFolder) => Path.Combine(_folders.GetEmployeesFolder(_firm.Name), Path.GetFileName(oldFolder));

        private decimal Debt(string id, string folder)
        {
            var many = _finance.CalculateCarriedDebtForEntries(new[] { ("k", id, NewFolder(folder), _firm.Name) }, Now.Year, Now.Month)["k"];
            Assert.Equal(many, _finance.CalculateCarriedDebtForFirm(NewFolder(folder), _firm.Name, Now.Year, Now.Month).totalDebt);
            return many;
        }

        [Fact]
        public async Task Debt_History_Advance_AndColumns_FollowTheFirm_AlsoAfterASecondRename()
        {
            var folder = await AddPerson("ivan");
            Save(Last, "ivan", folder, 10, -1500, "paid", advance: 2500);
            Save(Now, "ivan", folder, 5, 500, "pending");
            _finance.AddAdvance(new AdvancePayment { EmployeeFolder = folder, EmployeeName = "ivan Test", CompanyId = Old, Amount = 300, Month = $"{Now:yyyy-MM}" });
            _finance.AddCustomField(new CustomSalaryField { Name = "Premie", FirmName = Old });
            Assert.Equal(1500m, Debt("ivan", folder));

            foreach (var name in new[] { New, "Gama s.r.o.", Old })
            {
                await Rename(name);
                Assert.Equal(1500m, Debt("ivan", folder));
                Assert.Equal(name, Assert.Single(_finance.LoadSalaryHistory(NewFolder(folder))).FirmName);
                Assert.Equal(300m, _finance.GetTotalAdvancesForEmployee(NewFolder(folder), name, $"{Now:yyyy-MM}"));
                Assert.Single(_finance.GetFieldsForFirm(name));
                Assert.True(Directory.Exists(NewFolder(folder)));
                foreach (var month in new[] { Last, Now })
                {
                    Assert.Equal(name, Assert.Single(_salaries.LoadMonthPayments(month.Year, month.Month).entries).FirmName);
                    Assert.Single(_display.BuildDisplayedEntries(month.Year, month.Month));
                }
            }
        }

        [Fact]
        public async Task OnlyCapitalLetters_CanBeChanged_AndNothingIsLost()
        {
            const string upper = "ALFA S.R.O.";
            var folder = await AddPerson("ivan");
            Save(Last, "ivan", folder, 10, -1500, "paid", advance: 2500);
            Save(Now, "ivan", folder, 5, 500, "pending");
            _finance.AddAdvance(new AdvancePayment { EmployeeFolder = folder, EmployeeName = "ivan Test", CompanyId = Old, Amount = 300, Month = $"{Now:yyyy-MM}" });
            _finance.AddCustomField(new CustomSalaryField { Name = "Premie", FirmName = Old });

            foreach (var name in new[] { upper, Old })
            {
                await Rename(name);
                Assert.Contains(_folders.GetCompanyFolder(name), Directory.GetDirectories(_folders.RootPath)); // the letters are compared too
                Assert.Empty(_firm.NameHistory); // it is still the same name
                Assert.Equal(1500m, Debt("ivan", folder));
                Assert.Equal(name, Assert.Single(_finance.LoadSalaryHistory(NewFolder(folder))).FirmName);
                Assert.Equal(300m, _finance.GetTotalAdvancesForEmployee(NewFolder(folder), name, $"{Now:yyyy-MM}"));
                Assert.Single(_finance.GetFieldsForFirm(name));
                Assert.Single(_employees.GetEmployeesForFirm(name));
                foreach (var month in new[] { Last, Now })
                {
                    Assert.Equal(name, Assert.Single(_salaries.LoadMonthPayments(month.Year, month.Month).entries).FirmName);
                    Assert.Single(_display.BuildDisplayedEntries(month.Year, month.Month));
                }
            }
        }

        [Fact]
        public async Task PayingLastMonthAfterTheRename_DoesNotDoubleTheRow()
        {
            var folder = await AddPerson("olha");
            Save(Last, "olha", folder, 20, 2000, "pending");
            await Rename(New);

            var rows = _display.BuildDisplayedEntries(Last.Year, Last.Month);
            Assert.Single(rows).Status = "paid";
            Assert.True(_finance.SaveAllFirmPayments(Last.Year, Last.Month, rows, new List<FirmExpense>()));

            Assert.Equal("paid", Assert.Single(_salaries.LoadMonthPayments(Last.Year, Last.Month).entries).Status);
            Assert.Equal("paid", Assert.Single(_display.BuildDisplayedEntries(Last.Year, Last.Month)).Status);
        }

        [Fact]
        public async Task WindowOpenedBeforeTheRename_SavesUnderTheNewName()
        {
            var folder = await AddPerson("olha");
            Save(Last, "olha", folder, 20, 2000, "pending");
            var opened = _display.BuildDisplayedEntries(Last.Year, Last.Month);
            await Rename(New);

            Assert.Single(opened).Status = "paid";
            Assert.True(_finance.UpsertSalaryEntries(Last.Year, Last.Month, opened));

            var saved = Assert.Single(_salaries.LoadMonthPayments(Last.Year, Last.Month).entries);
            Assert.Equal((New, "paid"), (saved.FirmName, saved.Status));
        }

        [Fact]
        public async Task Vacancies_AndFirmNote_FollowTheFirm()
        {
            await AddPerson("olha");
            _vacancies.Save(new Vacancy { Id = "a1", FirmName = Old, Position = "Welder" });
            _vacancies.Save(new Vacancy { Id = "b2", FirmName = "Other s.r.o.", Position = "Driver" });
            _vacancies.SaveFirmNote(Old, "call first");
            await Rename(New);

            Assert.Equal(New, _vacancies.GetAll().Single(v => v.Id == "a1").FirmName);
            Assert.Equal("Other s.r.o.", _vacancies.GetAll().Single(v => v.Id == "b2").FirmName);
            Assert.Equal("call first", _vacancies.GetFirmNote(New));
            Assert.Equal(string.Empty, _vacancies.GetFirmNote(Old));
        }

        [Fact]
        public async Task RestoringSomeoneDeletedBeforeTheRename_UsesTheNewFolder()
        {
            var folder = await AddPerson("petro");
            var person = _employees.GetEmployeesForFirm(Old).Single();
            var item = _deleted.MoveEmployeeToRecentlyDeleted(person).Item;
            await Rename(New);

            Assert.True(_deleted.RestoreEmployee(item!.Id).Success);
            Assert.True(Directory.Exists(NewFolder(folder)));
            Assert.False(Directory.Exists(_folders.GetCompanyFolder(Old)));
        }

        [Fact]
        public async Task FailedRename_LeavesEverythingAsItWas()
        {
            var folder = await AddPerson("ivan");
            Save(Last, "ivan", folder, 10, -1500, "paid", advance: 2500);
            Directory.CreateDirectory(_folders.GetCompanyFolder(New)); // the target folder is taken

            Assert.False(_folders.RenameCompanyFolder(Old, New));
            Assert.Equal(1500m, Debt("ivan", folder));
            Assert.True(Directory.Exists(folder));
        }

        [Fact]
        public async Task NameOfAnotherCurrentFirm_IsNeverTakenForAFormerName()
        {
            await AddPerson("ivan");
            await Rename(New);
            Assert.Equal(New, _companies.ResolveCurrentName(Old));

            await _companies.AddCompanyAsync(new EmployerCompany { Name = Old }, new AgencyCompany { Name = "Agency" });
            Assert.Equal(Old, _companies.ResolveCurrentName(Old));
            Assert.Equal("Unknown", _companies.ResolveCurrentName("Unknown"));
        }
    }
}
