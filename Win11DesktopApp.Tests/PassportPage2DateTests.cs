using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Win11DesktopApp.ViewModels;
using Xunit;

namespace Win11DesktopApp.Tests
{
    /// <summary>The date of page 2 of a passport is watched as the one of a visa; an ID card is not counted twice.</summary>
    public class PassportPage2DateTests : IDisposable
    {
        private const string Firm = "Firma s.r.o.";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "AgencyPage2Tests_" + Guid.NewGuid().ToString("N"));
        private readonly FolderService _folders;
        private readonly EmployeeService _employees;

        public PassportPage2DateTests()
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

        private string Add(string name, Action<EmployeeData> edit)
        {
            var folder = Path.Combine(_folders.GetEmployeesFolder(Firm), name + "_Test - 01.03.2026");
            Directory.CreateDirectory(folder);
            var data = new EmployeeData { UniqueId = name, FirstName = name, LastName = "Test", StartDate = "01.03.2026", EmployeeType = "eu_citizen", PassportExpiry = In(900), InsuranceExpiry = In(900), VisaExpiry = In(10) };
            edit(data);
            File.WriteAllText(Path.Combine(folder, "employee.json"), JsonSerializer.Serialize(data));
            return folder;
        }

        [Theory]
        [InlineData("eu_citizen", "", "passport", "page.jpg", true)]
        [InlineData("eu_citizen", "passport_page2_insurance", "passport", "", true)]
        [InlineData("passport_only", "", "passport", "page.jpg", true)]
        [InlineData("eu_citizen", "", "id_card", "page.jpg", false)]
        [InlineData("eu_citizen", "eu_id_card_page2_insurance", "id_card", "page.jpg", false)]
        [InlineData("eu_citizen", "", "passport", "", false)]
        [InlineData("visa", "", "passport", "page.jpg", false)]
        [InlineData("work_permit", "", "passport", "page.jpg", false)]
        [InlineData("eu_citizen", "passport_visa_insurance", "passport", "page.jpg", false)]
        public void OnlyAPassportWithPage2AndNoVisa(string type, string profile, string document, string page, bool expected)
        {
            var data = new EmployeeData { EmployeeType = type, DocumentProfileType = profile, EuDocumentType = document };
            data.Files.PassportPage2 = page;
            Assert.Equal(expected, data.HasPassportPage2WithoutVisa());
        }

        [Fact]
        public void TheDateOfPage2IsAProblem_OfAnIdCardIsNot()
        {
            var page2 = Add("Page", data => data.Files.PassportPage2 = "page.jpg");
            Add("Card", data => { data.EuDocumentType = "id_card"; data.Files.PassportPage2 = "page.jpg"; });
            Add("Old", data => data.Files.Visa = "visa.jpg");
            Add("Later", data => { data.Files.PassportPage2 = "page.jpg"; data.VisaExpiry = In(300); });

            // The first time from the cards, the second time from the index.
            for (var round = 0; round < 2; round++)
            {
                var people = _employees.GetEmployeesForFirm(Firm).ToDictionary(person => person.UniqueId);
                Assert.Equal(4, people.Count);
                Assert.Equal(["Page"], people.Values.Where(person => person.WatchesVisaExpiry).Select(person => person.UniqueId));
                Assert.Equal(["Page"], people.Values.Where(person => !DashboardViewModel.AreEmployeeDocumentsOk(person)).Select(person => person.UniqueId));
                Assert.Equal("soon", DashboardViewModel.BuildDocumentStatusPerson(people["Page"], Firm).Status);
                Assert.Equal("ok", DashboardViewModel.BuildDocumentStatusPerson(people["Card"], Firm).Status);
                Assert.Equal(1, ProblemsViewModel.CountProblemsForCompany(new EmployerCompany { Name = Firm }, _employees));
                _employees.InvalidateEmployeesCache();
            }

            Assert.True(_employees.TryBuildEmployeeSummary(Firm, page2)!.IsVisaExpiryOfPassportPage2);
            // "Remind me later" is kept under the same name as for a visa.
            _employees.SetIgnoredDocument(page2, ProblemsViewModel.DocKeyVisa, In(5));
            _employees.InvalidateEmployeesCache();
            Assert.Equal(0, ProblemsViewModel.CountProblemsForCompany(new EmployerCompany { Name = Firm }, _employees));
        }
    }
}
