using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Win11DesktopApp.ViewModels;
using Xunit;

namespace Win11DesktopApp.Tests
{
    /// <summary>The own signed documents end with the work, and an undo makes them valid again.</summary>
    public class CustomDocumentValidityTests : IDisposable
    {
        private const string Firm = "Firma s.r.o.", Other = "Druha s.r.o.";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "AgencyOwnDocsTests_" + Guid.NewGuid().ToString("N"));
        private readonly FolderService _folders;
        private readonly EmployeeService _employees;

        public CustomDocumentValidityTests()
        {
            Directory.CreateDirectory(_root);
            var settings = new AppSettingsService(_root + "-settings", suppressStartupNotifications: true);
            settings.Settings.RootFolderPath = _root;
            _folders = new FolderService(settings);
            _employees = new EmployeeService(settings, new TagCatalogService(new DocumentLocalizationService()), _folders,
                employeeIndexDbService: new EmployeeIndexDbService(_folders), currentProfileService: new CurrentProfileService());
        }

        public void Dispose()
        {
            Directory.Delete(_root, recursive: true);
            if (Directory.Exists(_root + "-settings"))
                Directory.Delete(_root + "-settings", recursive: true);
        }

        private static string In(int days) => DateTime.Today.AddDays(days).ToString("dd.MM.yyyy");

        private static List<FirmHistoryEntry> Ended(string firm, string end) => [new() { FirmName = firm, StartDate = "01.01.2026", EndDate = end }];

        [Theory]
        [InlineData("10.05.2026", Firm, "", true)]          // signed before the work ended
        [InlineData("30.06.2026", Firm, "", false)]         // on the last day: maybe for the next time
        [InlineData("05.07.2026", Firm, "", false)]
        [InlineData("", Firm, "", false)]                   // not known: better one reminder too many
        [InlineData("10.05.2026", Other, "", false)]        // that work has not ended
        [InlineData("10.05.2026", "", "", true)]
        [InlineData("10.05.2026", Firm, "12.05.2026", false)] // added by a new version, or made valid by hand
        public void OldDocumentsOfPeopleWhoCameBack(string signed, string firm, string since, bool expected)
        {
            var document = new CustomSignedDocument { SignDate = signed, FirmName = firm, WatchedSince = since };
            Assert.Equal(expected, CustomDocumentValidity.IsFinished(document, false, Ended(Firm, "30.06.2026")));
            Assert.True(CustomDocumentValidity.IsFinished(document, true, null));
            Assert.False(CustomDocumentValidity.IsFinished(document, false, null));
        }

        private string Add()
        {
            var folder = Path.Combine(_folders.GetEmployeesFolder(Firm), "Jan_Test - 01.03.2026");
            Directory.CreateDirectory(folder);
            Directory.CreateDirectory(_folders.GetEmployeesFolder(Other));
            _folders.EnsureArchiveFolder();
            var data = new EmployeeData
            {
                UniqueId = "jan", FirstName = "Jan", LastName = "Test", StartDate = "01.03.2026", EmployeeType = "visa", PassportExpiry = In(900), InsuranceExpiry = In(900), VisaExpiry = In(900),
                CustomDocuments = [
                    new() { Id = "a", Name = "Smlouva", SignDate = "01.03.2026", ExpiryDate = In(5), FirmName = Firm, WatchedSince = "01.03.2026" },
                    new() { Id = "b", Name = "Dohoda", SignDate = "01.03.2026", ExpiryDate = In(5), FirmName = Firm, IsClosed = true }],
                IgnoredDocuments = new() { ["Smlouva"] = In(3), ["Віза"] = In(3) }
            };
            File.WriteAllText(Path.Combine(folder, "employee.json"), JsonSerializer.Serialize(data));
            return folder;
        }

        private string Finished(string folder)
        {
            _employees.InvalidateEmployeesCache();
            return string.Concat(_employees.LoadEmployeeExpiryDocuments(folder)!.CustomDocuments.OrderBy(item => item.Id).Select(item => item.IsFinished ? '1' : '0'));
        }

        private static EmployeeData Card(string folder) => JsonSerializer.Deserialize<EmployeeData>(File.ReadAllText(Path.Combine(folder, "employee.json")))!;

        [Theory]
        [InlineData(Firm)]
        [InlineData(Other)]
        public async Task FinishedInTheArchive_AndAfterTheReturn(string firm)
        {
            var folder = Add();
            Assert.Equal("01", Finished(folder));

            var archived = (await _employees.ArchiveEmployee(folder, Firm, "30.11.2026")).ArchiveFolder;
            Assert.Equal("11", Finished(archived));
            Assert.Equal([false, true], Card(archived).CustomDocuments.Select(item => item.IsClosed)); // nothing is lost for an undo

            var back = (await _employees.RestoreFromArchive(archived, firm, "10.12.2026", "10.12.2026", "", "", "")).RestoredFolder;
            Assert.Equal("11", Finished(back));
            var card = Card(back);
            Assert.Equal([("Smlouva", "01.03.2026", In(5)), ("Dohoda", "01.03.2026", In(5))], card.CustomDocuments.Select(item => (item.Name, item.SignDate, item.ExpiryDate)));
            Assert.Equal(["Віза"], card.IgnoredDocuments.Keys);

            // A new contract is watched again.
            card.CustomDocuments.Add(new() { Id = "c", Name = "Smlouva", SignDate = "10.12.2026", ExpiryDate = In(5), FirmName = firm, WatchedSince = "10.12.2026" });
            Assert.True(_employees.SaveEmployeeData(back, card));
            Assert.Equal("110", Finished(back));
        }

        [Fact]
        public async Task AnUndoOfTheArchive_MakesThemValidAgain()
        {
            var folder = Add();
            var archived = await _employees.ArchiveEmployee(folder, Firm, "30.11.2026");
            var back = await _employees.UndoArchiveAsync(archived.OperationId);
            Assert.Equal("01", Finished(back.RestoredFolder));
            Assert.Equal(["Smlouva", "Віза"], Card(back.RestoredFolder).IgnoredDocuments.Keys);
        }

        [Fact]
        public void AnUndoOfTheTransfer_MakesThemValidAgain()
        {
            var before = Card(Add());
            var current = Card(_folders.GetEmployeesFolder(Firm) + "/Jan_Test - 01.03.2026");
            CustomDocumentValidity.CloseAll(current);
            Assert.All(current.CustomDocuments, item => Assert.True(item.IsClosed));

            var undone = EmployeeHistoryCleanupService.BuildUndoneProfile(current, before, Firm);
            Assert.Equal([false, true], undone.CustomDocuments.Select(item => item.IsClosed));
            Assert.Equal(In(3), undone.IgnoredDocuments["Smlouva"]);
        }

        [Theory]
        [InlineData("31.12.2026", "31.12.2026", false)]
        [InlineData("31.12.2026", "01.01.2027", true)]
        [InlineData("", "01.01.2027", false)]
        public void TermIsOver_OnlyAfterItsLastDay(string expiry, string today, bool expected) =>
            Assert.Equal(expected, CustomDocumentValidity.IsExpired(
                new CustomSignedDocument { ExpiryDate = expiry },
                System.DateTime.ParseExact(today, "dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture)));

        [Fact]
        public void PackageAsksForANewDocument_UntilAValidOneWithTheSameNameIsThere()
        {
            var old = new CustomSignedDocument { Name = "Pokyn", ExpiryDate = "31.12.2025", IsFinished = true };
            var expired = new CustomSignedDocument { Name = "pokyn ", ExpiryDate = "31.12.2026", IsExpired = true };
            var fresh = new CustomSignedDocument { Name = "Pokyn", ExpiryDate = "31.12.2027" };

            Assert.Same(expired, CustomDocumentValidity.OverWithoutNew([old, expired], "Pokyn"));
            Assert.Null(CustomDocumentValidity.OverWithoutNew([old, expired, fresh], "Pokyn"));
            Assert.Null(CustomDocumentValidity.OverWithoutNew([old, expired], "Smlouva"));
        }
    }
}
