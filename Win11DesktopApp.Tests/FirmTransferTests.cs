using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Win11DesktopApp.ViewModels;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public class FirmTransferTests : IDisposable
    {
        private const string Moved = "Říčany Sklad s.r.o.";
        private const string Other = "Jiná firma";

        /// <summary>One workspace folder with the program's own services on top of it.</summary>
        private sealed class Workspace
        {
            public string Root { get; }
            public AppSettingsService Settings { get; }
            public FolderService Folders { get; }
            public SalaryDbService Salaries { get; }
            public LocalDbService LocalDb { get; }
            public EmployeeIndexDbService Index { get; }
            public CompanyService Companies { get; }
            public EmployeeService Employees { get; }

            public Workspace(string root)
            {
                Root = root;
                Directory.CreateDirectory(root);
                Settings = new AppSettingsService(root + "-settings", suppressStartupNotifications: true);
                Settings.Settings.RootFolderPath = root;
                Settings.Settings.LanguageCode = "uk";
                Folders = new FolderService(Settings);
                Salaries = new SalaryDbService(Folders);
                LocalDb = new LocalDbService(Folders, Salaries);
                Index = new EmployeeIndexDbService(Folders);
                var tags = new TagCatalogService(new DocumentLocalizationService());
                Companies = new CompanyService(tags, Settings, new PersistenceService(Settings, Folders), Folders, Index);
                Employees = new EmployeeService(Settings, tags, Folders, employeeIndexDbService: Index, currentProfileService: new CurrentProfileService());
            }

            public FirmTransferService CreateTransfer()
            {
                var profile = new CurrentProfileService();
                return new FirmTransferService(Folders, Companies, LocalDb, Salaries, Index,
                    new SharedOperationLockService(Folders, profile), new OtherWorkspaceEmployeeService(Settings, profile),
                    new AppDataStorageFactory(Settings, Folders, new CoreDbService(Folders), LocalDb, Salaries), Employees,
                    new FinanceService(Folders, Salaries, LocalDb, Companies, Index, suppressStartupNotifications: true));
            }

            public string AddPerson(string parent, string first, string id, Action<EmployeeData>? edit = null)
            {
                var folder = Path.Combine(parent, first + "_Test - 01.03.2026");
                Directory.CreateDirectory(folder);
                var data = new EmployeeData { UniqueId = id, FirstName = first, LastName = "Test", PassportNumber = "P" + first, StartDate = "01.03.2026" };
                edit?.Invoke(data);
                File.WriteAllText(Path.Combine(folder, "employee.json"), JsonSerializer.Serialize(data));
                File.WriteAllText(Path.Combine(folder, "pass.jpg"), first);
                return folder;
            }

            public List<SalaryEntry> Entries(int month) => Salaries.LoadMonthPayments(2026, month).entries;
        }

        private readonly string _base = Path.Combine(Path.GetTempPath(), "AgencyFirmTransferTests_" + Guid.NewGuid().ToString("N"));
        private readonly Workspace _source;
        private readonly Workspace _target;

        public FirmTransferTests()
        {
            _source = new Workspace(Path.Combine(_base, "B"));
            _target = new Workspace(Path.Combine(_base, "A"));
            FillSource().GetAwaiter().GetResult();
            FillTarget().GetAwaiter().GetResult();
        }

        public void Dispose() => Directory.Delete(_base, recursive: true);

        private async Task FillSource()
        {
            await _source.Companies.AddCompanyAsync(new EmployerCompany { Name = Moved, ICO = "123", Positions = new ObservableCollection<Position> { new() { Title = "Skladník" } } }, new AgencyCompany { Name = "Agency" });
            await _source.Companies.AddCompanyAsync(new EmployerCompany { Name = Other }, new AgencyCompany());

            var ivan = _source.AddPerson(_source.Folders.GetEmployeesFolder(Moved), "Ivan", "ivan");
            var petro = _source.AddPerson(_source.Folders.GetArchiveFolder(), "Petro", "petro", data => { data.IsArchived = true; data.ArchivedFromFirm = Moved; });
            var olena = _source.AddPerson(_source.Folders.GetEmployeesFolder(Other), "Olena", "olena", data => data.FirmHistory = new List<FirmHistoryEntry>
            {
                new() { FirmName = Moved, StartDate = "01.01.2026", EndDate = "30.09.2026" }, new() { FirmName = Other, StartDate = "01.10.2026" }
            });
            _source.AddPerson(_source.Folders.GetEmployeesFolder(Other), "Stranger", "stranger");
            var templates = _source.Folders.GetTemplatesFolder(Moved);
            File.WriteAllText(Path.Combine(templates, "index.json"), "[{\"Name\":\"Smlouva\"}]");

            _source.LocalDb.UpsertCustomSalaryField(new CustomSalaryField { Id = "premie", Name = "Premie", Operation = FieldOperation.Add, FirmName = FinanceConstants.AllFirmsKey });
            _source.LocalDb.UpsertCustomSalaryField(new CustomSalaryField { Id = "doplatek-b", Name = "Doplatek", Operation = FieldOperation.Add, FirmName = FinanceConstants.AllFirmsKey });
            _source.LocalDb.UpsertCustomSalaryField(new CustomSalaryField { Id = "unused", Name = "Nic", Operation = FieldOperation.Add, FirmName = FinanceConstants.AllFirmsKey });

            // The same folder has another path on the other PC.
            var ivanElsewhere = ivan.Replace(_source.Root, @"C:\Users\Other\OneDrive\B");
            _source.Salaries.SaveMonthPayments(2026, 9, new[] { Entry(Moved, "olena", olena, 50, 5000) }, Array.Empty<FirmExpense>());
            _source.Salaries.SaveMonthPayments(2026, 10, new[]
            {
                Entry(Moved, "ivan", ivanElsewhere, 100.5m, 15000, ("premie", 500), ("doplatek-b", 70)),
                Entry(Moved, "petro", petro, 10, 1000),
                Entry(Moved, "gone", @"C:\B\Deleted_Person - 01.01.2026", 5, 400),
                Entry(Other, "stranger", "x", 999, 99999)
            }, new[]
            {
                new FirmExpense { Id = "same-id", FirmName = Moved, Year = 2026, Month = 10, Name = "Doprava", Amount = 300 },
                new FirmExpense { FirmName = Other, Year = 2026, Month = 10, Name = "Foreign", Amount = 1 }
            });
            _source.LocalDb.InsertAdvance("ivan", ivan, new AdvancePayment { CompanyId = Moved, Amount = 2000, Month = "2026-10", Date = new DateTime(2026, 10, 5) });
            _source.LocalDb.InsertAdvance("stranger", "x", new AdvancePayment { CompanyId = Other, Amount = 7, Month = "2026-10", Date = new DateTime(2026, 10, 5) });
            _source.LocalDb.InsertEmployeeHistory("ivan", ivan, Moved, new EmployeeHistoryEntry { Timestamp = DateTime.Now, Description = "moved along" });
        }

        private async Task FillTarget()
        {
            await _target.Companies.AddCompanyAsync(new EmployerCompany { Name = "Moje firma" }, new AgencyCompany());
            var mine = _target.AddPerson(_target.Folders.GetEmployeesFolder("Moje firma"), "Mine", "mine");
            _target.Employees.SyncEmployeeIndexForFolder(mine, "Moje firma");
            _target.LocalDb.UpsertCustomSalaryField(new CustomSalaryField { Id = "doplatek-a", Name = "Doplatek", Operation = FieldOperation.Add, FirmName = FinanceConstants.AllFirmsKey });
            _target.Salaries.SaveMonthPayments(2026, 10, new[] { Entry("Moje firma", "mine", mine, 160, 30000) },
                new[] { new FirmExpense { Id = "same-id", FirmName = "Moje firma", Year = 2026, Month = 10, Name = "Mine", Amount = 5 } });
        }

        private static SalaryEntry Entry(string firm, string id, string folder, decimal hours, decimal net, params (string Id, decimal Value)[] columns) => new()
        {
            FirmName = firm, EmployeeId = id, EmployeeFolder = folder, FullName = id, HoursWorked = hours, HourlyRate = 100, SavedNetSalary = net,
            Status = "paid", CustomValues = columns.ToDictionary(column => column.Id, column => column.Value)
        };

        private FirmTransferPlan ReadPlan(FirmTransferService service) =>
            service.ReadPlan(_source.Root, _source.Companies.Companies.Single(company => company.Name == Moved).Id);

        private static Dictionary<string, string> Snapshot(string root) => Directory
            .EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !path.Contains(@"\backups\") && !path.Contains(@"\SQLite\"))
            .ToDictionary(path => path, File.ReadAllText);

        [Fact]
        public async Task WholeFirmIsMoved_AndNothingElse()
        {
            var service = _target.CreateTransfer();
            var sourceFiles = Snapshot(_source.Root);
            var plan = ReadPlan(service);

            Assert.Equal(string.Empty, plan.Problem);
            Assert.Equal(1, plan.TemplateCount);
            Assert.Equal(new[] { ("Ivan", false), ("Olena", true), ("Petro", false) },
                plan.People.Select(person => (person.Source.Data.FirstName, person.IsFormer)).OrderBy(person => person.FirstName));
            Assert.Equal(new[] { (9, 1, 50m, 5000m), (10, 3, 115.5m, 16400m) }, plan.GetMonths().Select(month => (month.Month, month.People, month.Hours, month.Net)));

            var result = await service.MoveAsync(plan);

            Assert.Empty(result.Warnings);
            var company = _target.Companies.Companies.Single(item => item.Name == Moved);
            Assert.Equal(("123", "Skladník", "Agency"), (company.ICO, company.Positions[0].Title, company.Agency.Name));

            // People and documents
            var ivan = Directory.GetDirectories(_target.Folders.GetEmployeesFolder(Moved)).Single();
            Assert.Equal("Ivan", File.ReadAllText(Path.Combine(ivan, "pass.jpg")));
            Assert.Equal("Ivan Test", _target.Employees.GetEmployeesForFirm(Moved).Single().FullName);
            Assert.Equal(2, Directory.GetDirectories(_target.Folders.GetArchiveFolder()).Length);
            var olena = JsonSerializer.Deserialize<EmployeeData>(File.ReadAllText(
                Path.Combine(_target.Folders.GetArchiveFolder(), "Olena_Test - 01.03.2026", "employee.json")))!;
            Assert.Equal((true, Moved, "01.01.2026", "30.09.2026"), (olena.IsArchived, olena.ArchivedFromFirm, olena.StartDate, olena.EndDate));
            Assert.Single(olena.FirmHistory);
            Assert.True(File.Exists(Path.Combine(_target.Folders.GetTemplatesFolder(Moved), "index.json")));

            // Salaries: joined with the month that was here
            var october = _target.Entries(10);
            Assert.Equal(4, october.Count);
            Assert.Equal(30000, october.Single(entry => entry.FirmName == "Moje firma").SavedNetSalary);
            Assert.Equal(16400, october.Where(entry => entry.FirmName == Moved).Sum(entry => entry.SavedNetSalary));
            var paid = october.Single(entry => entry.EmployeeId == "ivan");
            Assert.Equal(ivan, paid.EmployeeFolder);
            var fields = _target.LocalDb.GetCustomSalaryFields();
            Assert.Equal(new[] { "Doplatek", "Premie" }, fields.Select(field => field.Name).OrderBy(name => name));
            var premie = fields.Single(field => field.Name == "Premie");
            Assert.Equal(Moved, premie.FirmName);
            Assert.Equal((500m, 70m), (paid.CustomValues[premie.Id], paid.CustomValues["doplatek-a"]));
            Assert.Equal(new[] { "Doprava", "Mine" }, _target.Salaries.LoadFirmExpensesOnly(2026, 10).Select(expense => expense.Name).OrderBy(name => name));
            Assert.Equal(2000, _target.LocalDb.GetAllAdvancesForEmployee("ivan", ivan).Single().Amount);
            Assert.Empty(_target.LocalDb.GetAllAdvancesForEmployee("stranger", "x"));
            Assert.Equal("moved along", _target.LocalDb.GetEmployeeHistory("ivan").Single().Description);

            // The old folder keeps everything, the firm is only hidden
            Assert.Equal(sourceFiles, Snapshot(_source.Root));
            Assert.Equal(new[] { (Other, 0), (Moved, DateTime.Today.Year) }, FirmTransferService.ReadFirms(_source.Root).Select(firm => (firm.Name, firm.HiddenFromYear)));
            Assert.Equal(5, _source.Entries(9).Count + _source.Entries(10).Count);

            // A second time is refused
            Assert.NotEqual(string.Empty, ReadPlan(service).Problem);
        }

        [Fact]
        public async Task UntickedPerson_StaysBehindWithTheSalaries()
        {
            var service = _target.CreateTransfer();
            var plan = ReadPlan(service);
            plan.People.Single(person => person.IsFormer).IsIncluded = false;

            await service.MoveAsync(plan);

            Assert.Empty(_target.Entries(9));
            Assert.Single(Directory.GetDirectories(_target.Folders.GetArchiveFolder()));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WhenSomethingFails_TheFolderIsAsBefore(bool unreadableFile)
        {
            var service = _target.CreateTransfer();
            var plan = ReadPlan(service);
            var before = Snapshot(_target.Root);

            using var busy = unreadableFile
                ? new FileStream(Path.Combine(plan.People[0].Source.Folder, "pass.jpg"), FileMode.Open, FileAccess.Read, FileShare.None)
                : null;
            if (!unreadableFile)
            {
                using var connection = _target.LocalDb.OpenConnection();
                using var command = new SqliteCommand("CREATE TRIGGER stop BEFORE INSERT ON advances BEGIN SELECT RAISE(ABORT, 'stop'); END;", connection);
                command.ExecuteNonQuery();
            }

            await Assert.ThrowsAnyAsync<Exception>(() => service.MoveAsync(plan));

            Assert.Equal(before, Snapshot(_target.Root));
            Assert.Equal("mine", Assert.Single(_target.Entries(10)).EmployeeId);
            Assert.Equal("Mine", Assert.Single(_target.Salaries.LoadFirmExpensesOnly(2026, 10)).Name);
            Assert.Empty(_target.Entries(9));
            Assert.Single(_target.LocalDb.GetCustomSalaryFields());
            Assert.Single(_target.Companies.Companies);
            Assert.Equal(0, FirmTransferService.ReadFirms(_source.Root).Single(firm => firm.Name == Moved).HiddenFromYear);
        }

        [Fact]
        public async Task HiddenFirmWithActivePeople_CanBeShownAgain_ButNotHidden()
        {
            var company = _source.Companies.Companies.Single(item => item.Name == Moved);
            _source.Companies.SetCompanyVisible(company, false);
            await WaitForHidden(true);

            var item = new CompanyVisibilityItem(company, _source.Companies);
            Assert.True(item.HasActiveEmployees);
            Assert.False(item.IsHidingBlocked);

            item.IsVisible = true;
            await WaitForHidden(false);
            Assert.True(item.IsHidingBlocked);

            item.IsVisible = false;
            Assert.True(item.IsVisible);
            Assert.True(_source.Companies.IsCompanyVisible(company));
        }

        /// <summary>The firm list is saved in the background.</summary>
        private async Task WaitForHidden(bool hidden)
        {
            bool IsSaved() => FirmTransferService.ReadFirms(_source.Root).Single(firm => firm.Name == Moved).HiddenFromYear > 0 == hidden;
            for (var i = 0; i < 100 && !IsSaved(); i++)
                await Task.Delay(50);
            Assert.True(IsSaved());
        }

        [Fact]
        public async Task SecondFirmWithTheSamePerson_GetsItsOwnProfile()
        {
            var service = _target.CreateTransfer();
            await service.MoveAsync(ReadPlan(service));

            var plan = service.ReadPlan(_source.Root, _source.Companies.Companies.Single(company => company.Name == Other).Id);
            Assert.Equal(string.Empty, plan.Problem);
            await service.MoveAsync(plan);

            var people = _target.Employees.GetEmployeesForFirm(Other);
            Assert.Equal(new[] { "Olena Test", "Stranger Test" }, people.Select(person => person.FullName).OrderBy(name => name));
            Assert.NotEqual("olena", people.Single(person => person.FirstName == "Olena").UniqueId);
        }
    }
}
