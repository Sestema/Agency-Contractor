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
    /// <summary>December was created while the person still worked; then they were archived with a November end date.</summary>
    public sealed class SalaryFinishedEmployeeTests : IDisposable
    {
        private const string Firm = "Test firma s.r.o.";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "AgencySalaryFinishedTests_" + Guid.NewGuid().ToString("N"));
        private readonly FolderService _folders;
        private readonly SalaryDbService _salaries;
        private readonly FinanceService _finance;
        private readonly CompanyService _companies;
        private readonly SalaryMonthDisplayService _display;

        public SalaryFinishedEmployeeTests()
        {
            var data = Path.Combine(_root, "data");
            Directory.CreateDirectory(data);
            var settings = new AppSettingsService(Path.Combine(_root, "settings"), suppressStartupNotifications: true);
            settings.Settings.RootFolderPath = data;
            _folders = new FolderService(settings);
            _salaries = new SalaryDbService(_folders);
            var tags = new TagCatalogService(new DocumentLocalizationService());
            var profile = new CurrentProfileService();
            _companies = new CompanyService(tags, settings, new PersistenceService(settings, _folders), _folders);
            var employees = new EmployeeService(settings, tags, _folders, currentProfileService: profile, companyService: _companies);
            _finance = new FinanceService(_folders, _salaries, new LocalDbService(_folders, _salaries), _companies, suppressStartupNotifications: true);
            _display = new SalaryMonthDisplayService(_finance, employees, _companies, new RecentlyDeletedService(_folders, employees, profile));
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(_root, recursive: true);
        }

        private async Task<string> AddIvan(bool archived)
        {
            await _companies.AddCompanyAsync(new EmployerCompany { Name = Firm }, new AgencyCompany { Name = "Agency" });
            var parent = archived ? _folders.GetArchiveFolder() : _folders.GetEmployeesFolder(Firm);
            var folder = Path.Combine(parent, "Ivan_Test - 13.05.2026");
            Directory.CreateDirectory(folder);
            var person = new EmployeeData { UniqueId = "ivan", FirstName = "Ivan", LastName = "Test", StartDate = "13.05.2026" };
            if (archived)
            {
                person.IsArchived = true;
                person.ArchivedFromFirm = Firm;
                person.EndDate = "27.11.2026";
                person.FirmHistory = new List<FirmHistoryEntry> { new() { FirmName = Firm, StartDate = "13.05.2026", EndDate = "27.11.2026" } };
            }
            File.WriteAllText(Path.Combine(folder, "employee.json"), JsonSerializer.Serialize(person));
            return folder;
        }

        private void Save(int month, string folder, Action<SalaryEntry>? edit = null)
        {
            var entry = new SalaryEntry { FirmName = Firm, EmployeeId = "ivan", EmployeeFolder = folder, FullName = "Ivan Test", HourlyRate = 150, Status = "pending" };
            edit?.Invoke(entry);
            _salaries.SaveMonthPayments(2026, month, new[] { entry }, Array.Empty<FirmExpense>());
        }

        [Fact]
        public async Task RateNoteAndCarriedDebt_DoNotKeepAFinishedPerson()
        {
            var folder = await AddIvan(archived: true);
            Save(11, folder, e => { e.HoursWorked = 23; e.SavedNetSalary = -994; e.Status = "paid"; });
            Save(12, folder, e => { e.Advance = 994; e.SavedNetSalary = -994; e.Note = "old note"; });

            Assert.Empty(_display.BuildDisplayedEntries(2026, 12));
            Assert.Equal(-994m, Assert.Single(_display.BuildDisplayedEntries(2026, 11)).SavedNetSalary);
            Assert.Empty(_display.WithoutFinished(_salaries.LoadMonthPayments(2026, 12).entries, 2026, 12));
            Assert.Single(_display.WithoutFinished(_salaries.LoadMonthPayments(2026, 11).entries, 2026, 11));
            Assert.Single(_salaries.LoadMonthPayments(2026, 12).entries); // only hidden, nothing is deleted on opening
        }

        [Theory]
        [InlineData("hours")]
        [InlineData("paid")]
        [InlineData("column")]
        [InlineData("advance")]
        public async Task DataEnteredForTheMonth_KeepsTheRow(string what)
        {
            var folder = await AddIvan(archived: true);
            Save(12, folder, e =>
            {
                if (what == "hours") e.HoursWorked = 5;
                if (what == "paid") e.Status = "paid";
                if (what == "column") e.CustomValues = new Dictionary<string, decimal> { ["housing"] = 500 };
            });
            if (what == "advance")
                _finance.AddAdvance(new AdvancePayment { EmployeeFolder = folder, EmployeeName = "Ivan Test", CompanyId = Firm, Amount = 700, Month = "2026-12" });

            Assert.Single(_display.BuildDisplayedEntries(2026, 12));
            Assert.Single(_display.WithoutFinished(_salaries.LoadMonthPayments(2026, 12).entries, 2026, 12));
        }

        [Theory]
        [InlineData("nothing", false)]
        [InlineData("rate, note and an old saved advance", false)]
        [InlineData("hours", true)]
        [InlineData("column", true)]
        [InlineData("advance", true)]
        [InlineData("all pay taken as advance", true)]
        [InlineData("debt", true)]
        public async Task WithMoney_HidesOnlyPeopleWithZerosEverywhere(string what, bool stays)
        {
            var folder = await AddIvan(archived: false);
            if (what == "debt")
                Save(11, folder, e => { e.HoursWorked = 10; e.Advance = 2000; e.SavedNetSalary = -500; e.Status = "paid"; });
            Save(12, folder, e =>
            {
                if (what.StartsWith("rate")) { e.Note = "note"; e.Advance = 994; }
                if (what is "hours" or "all pay taken as advance") e.HoursWorked = 10;
                if (what == "column") e.CustomValues = new Dictionary<string, decimal> { ["housing"] = 500 };
            });
            if (what == "advance" || what == "all pay taken as advance")
                _finance.AddAdvance(new AdvancePayment { EmployeeFolder = folder, EmployeeName = "Ivan Test", CompanyId = Firm, Amount = 1500, Month = "2026-12" });

            var rows = _display.WithMoney(_salaries.LoadMonthPayments(2026, 12).entries, 2026, 12);

            Assert.Equal(stays ? 1 : 0, rows.Count);
            Assert.Single(_salaries.LoadMonthPayments(2026, 12).entries); // nothing is deleted
        }

        [Fact]
        public async Task PersonWhoWorks_OrIsBackFromTheArchive_IsInTheMonth()
        {
            var folder = await AddIvan(archived: false);
            Save(12, folder);

            Assert.Equal(150m, Assert.Single(_display.BuildDisplayedEntries(2026, 12)).HourlyRate);
            var stranger = new SalaryEntry { FirmName = Firm, EmployeeId = "unknown", EmployeeFolder = "x", HourlyRate = 100 };
            Assert.Equal(2, _display.WithoutFinished(_salaries.LoadMonthPayments(2026, 12).entries.Append(stranger), 2026, 12).Count);
        }

        [Fact]
        public void EndedBeforeMonth_LooksAtAllPeriods()
        {
            var ended = new List<(string, string)> { ("13.01.2026", "30.04.2026"), ("13.05.2026", "27.11.2026") };
            Assert.False(SalaryMonthDisplayService.EndedBeforeMonth(ended, 2026, 11));
            Assert.True(SalaryMonthDisplayService.EndedBeforeMonth(ended, 2026, 12));
            ended.Add(("15.12.2026", ""));
            Assert.False(SalaryMonthDisplayService.EndedBeforeMonth(ended, 2026, 12));
        }
    }
}
