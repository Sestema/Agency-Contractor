using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Services;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public class OtherWorkspaceEmployeeTests : IDisposable
    {
        private readonly string _base = Path.Combine(Path.GetTempPath(), "AgencyOtherWorkspace_" + Guid.NewGuid().ToString("N"));
        private string RootA => Path.Combine(_base, "Agency A");

        public OtherWorkspaceEmployeeTests()
        {
            AddPerson(Path.Combine(RootA, "Firm_One_s.r.o", "Працівники", "Ivan_Petrenko - 01.03.2026"), "Ivan", "Petrenko", firm: "Firm One s.r.o.");
            AddPerson(Path.Combine(RootA, "Firm_Two", "Employees", "Olena_Koval - 01.04.2026"), "Olena", "Koval", firm: null);
            AddPerson(Path.Combine(RootA, "Архів", "Petro_Bilyk - 01.01.2025"), "Petro", "Bilyk", firm: "Firm One s.r.o.", archivedFrom: "Firm One s.r.o.");
            // An older archive entry of a person who works there again.
            AddPerson(Path.Combine(RootA, "Архів", "Ivan_Petrenko - 01.01.2024"), "Ivan", "Petrenko", firm: "Firm Two", archivedFrom: "Firm Two");
            Directory.CreateDirectory(Path.Combine(RootA, "Кандидати", "Someone"));
        }

        public void Dispose()
        {
            if (Directory.Exists(_base))
                Directory.Delete(_base, recursive: true);
        }

        private static void AddPerson(string folder, string first, string last, string? firm, string? archivedFrom = null)
        {
            Directory.CreateDirectory(folder);
            var data = new EmployeeData
            {
                UniqueId = "id-" + last, FirstName = first, LastName = last, PassportNumber = "FX " + last,
                IsArchived = archivedFrom != null, ArchivedFromFirm = archivedFrom ?? string.Empty,
                Files = new EmployeeFiles { Passport = $"{first} {last} - Pass.jpg", Visa = $"{first} {last} - Viza.pdf", Photo = "missing.jpg" }
            };
            if (firm != null)
                data.FirmHistory.Add(new FirmHistoryEntry { FirmName = firm, StartDate = "01.03.2026" });
            File.WriteAllText(Path.Combine(folder, "employee.json"), JsonSerializer.Serialize(data));
            File.WriteAllText(Path.Combine(folder, data.Files.Passport), "passport");
            File.WriteAllText(Path.Combine(folder, data.Files.Visa), "visa");
        }

        private Dictionary<string, (long, DateTime)> Snapshot() => Directory
            .EnumerateFileSystemEntries(RootA, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, path => (File.Exists(path) ? new FileInfo(path).Length : -1, File.GetLastWriteTimeUtc(path)));

        [Fact]
        public void OnlyArchivedPeopleAreOffered_NobodyWhoStillWorksThere()
        {
            var people = OtherWorkspaceEmployeeService.ReadPeople(RootA);

            Assert.Equal(0, people.UnreadableCount);
            var person = Assert.Single(people.People);
            Assert.Equal(("Petro Bilyk", "Firm One s.r.o."), (person.FullName, person.FirmName));
        }

        [Fact]
        public void BrokenProfile_IsCounted_AndOthersAreStillListed()
        {
            var broken = Path.Combine(RootA, "Firm_Two", "Employees", "Broken");
            Directory.CreateDirectory(broken);
            File.WriteAllText(Path.Combine(broken, "employee.json"), "{ not json");

            var people = OtherWorkspaceEmployeeService.ReadPeople(RootA);

            Assert.Equal(1, people.UnreadableCount);
            Assert.Single(people.People);
        }

        [Fact]
        public void ReadingAndCopying_ChangeNothingInTheOtherFolder()
        {
            var before = Snapshot();

            var person = OtherWorkspaceEmployeeService.ReadPeople(RootA).People.Single(p => p.Data.LastName == "Bilyk");
            var files = OtherWorkspaceEmployeeService.CopyDocuments(person, Path.Combine(_base, "temp"));

            Assert.Equal(new[] { "passport", "visa" }, files.Files.Keys.OrderBy(key => key));
            Assert.Equal("passport", File.ReadAllText(files.Files["passport"]));
            Assert.Equal(new[] { OtherWorkspaceEmployeeService.PhotoKey }, files.Missing);
            Assert.Equal(before, Snapshot());
        }

        [Fact]
        public void OnlyPersonalDataIsTaken_TheOldJobStays()
        {
            var source = new EmployeeData
            {
                UniqueId = "old", FirstName = "Ivan", LastName = "Petrenko", Phone = "+420 1", VisaExpiry = "01.01.2028",
                AddressLocal = new EmployeeAddress { City = "Praha" }, PositionTag = "Skladník", HourlySalary = 170m,
                StartDate = "01.03.2026", ContractSignDate = "28.02.2026", EndDate = "30.11.2026", IsArchived = true,
                ArchivedFromFirm = "Firm One", Status = "Dismissed", ProfileNote = "note",
                FirmHistory = new List<FirmHistoryEntry> { new() { FirmName = "Firm One" } },
                CustomDocuments = new List<CustomSignedDocument> { new() { Name = "Smlouva" } }
            };
            var target = new EmployeeData { UniqueId = "new", StartDate = "typed before" };

            OtherWorkspaceEmployeeService.CopyPersonalData(source, target);

            Assert.Equal(("Ivan", "Petrenko", "+420 1", "01.01.2028", "Praha"),
                (target.FirstName, target.LastName, target.Phone, target.VisaExpiry, target.AddressLocal.City));
            Assert.NotSame(source.AddressLocal, target.AddressLocal);
            Assert.Equal(("new", "", "", "", "", "Active", ""),
                (target.UniqueId, target.StartDate, target.ContractSignDate, target.EndDate, target.PositionTag, target.Status, target.ProfileNote));
            Assert.False(target.IsArchived);
            Assert.Equal(0m, target.HourlySalary);
            Assert.Empty(target.FirmHistory);
            Assert.Empty(target.CustomDocuments);
        }

        [Fact]
        public void StaffLogin_CannotReadOtherWorkspaces()
        {
            var rootB = Path.Combine(_base, "Agency B");
            Directory.CreateDirectory(rootB);
            var settings = new AppSettingsService(Path.Combine(_base, "settings"), suppressStartupNotifications: true);
            settings.Settings.RootFolderPath = rootB;
            settings.Settings.Workspaces = new List<AppSettingsService.WorkspaceSetting>
            {
                new() { Path = rootB }, new() { Path = RootA }, new() { Path = Path.Combine(_base, "gone") }
            };
            var profile = new CurrentProfileService();
            var service = new OtherWorkspaceEmployeeService(settings, profile);

            Assert.Equal(RootA, Assert.Single(service.GetOtherWorkspaces()).FolderPath);

            profile.SetCurrentBusinessUser(new AppSettingsService.BusinessUserSetting());
            Assert.Empty(service.GetOtherWorkspaces());
        }
    }
}
