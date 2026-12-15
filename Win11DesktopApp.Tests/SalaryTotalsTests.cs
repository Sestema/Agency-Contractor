using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public class SalaryTotalsTests
    {
        private const string Firm = "Test firma s.r.o.";

        private static SalaryEntry Person(decimal hours, decimal rate, decimal deduction, bool paid)
        {
            var entry = new SalaryEntry
            {
                FirmName = Firm, Status = paid ? "paid" : "pending", HoursWorked = hours, HourlyRate = rate,
                CustomValues = new Dictionary<string, decimal> { ["housing"] = deduction },
                FieldDefinitions = new List<CustomSalaryField> { new() { Id = "housing", Name = "Ubytování", Operation = FieldOperation.Subtract } }
            };
            entry.RecalcNet();
            entry.SavedNetSalary = entry.NetSalary;
            return entry;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void PersonInTheMinus_CountsAsZero_AndKeepsTheMinusInTheRow(bool paid)
        {
            var entries = new[] { Person(12, 140, 0, paid), Person(39, 150, 7000, paid) };

            Assert.Equal(-1150m, entries[1].NetSalary);
            Assert.Equal(1680m, entries.SumPayable());
            Assert.Equal(1680m, entries.SumSavedPayable());
            Assert.Equal(1680m, entries.Sum(SalaryTotals.StoredPayable));
            Assert.Equal(-1150m, entries[1].NetSalary);
            Assert.Equal(-1150m, entries[1].SavedNetSalary);
        }

        [Fact]
        public void WithoutMinuses_TotalsAreThePlainSums()
        {
            var entries = new[] { Person(12, 140, 0, true), Person(39, 150, 1000, false), Person(0, 150, 0, false) };

            Assert.Equal(entries.Sum(e => e.NetSalary), entries.SumPayable());
            Assert.Equal(entries.Sum(e => e.SavedNetSalary), entries.SumSavedPayable());
            Assert.Equal(6530m, entries.Sum(SalaryTotals.StoredPayable));
        }

        [Fact]
        public void StoredPayable_NotSavedYet_UsesGrossMinusAdvance()
        {
            Assert.Equal(900m, SalaryTotals.StoredPayable(new SalaryEntry { HoursWorked = 10, HourlyRate = 100, Advance = 100 }));
            Assert.Equal(0m, SalaryTotals.StoredPayable(new SalaryEntry { HoursWorked = 1, HourlyRate = 100, Advance = 500 }));
        }

        [Theory]
        [InlineData(true, 1150)]
        [InlineData(false, 0)]
        public void Debt_IsCarriedToTheNextMonth_OnlyWhenMarkedPaid(bool paid, int expected)
        {
            var root = Path.Combine(Path.GetTempPath(), "AgencySalaryTotalsTests_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                var settings = new AppSettingsService(Path.Combine(root, "settings"), suppressStartupNotifications: true);
                settings.Settings.RootFolderPath = Path.Combine(root, "data");
                Directory.CreateDirectory(settings.Settings.RootFolderPath);
                var folders = new FolderService(settings);
                var salaries = new SalaryDbService(folders);
                var index = new EmployeeIndexDbService(folders);
                var companies = new CompanyService(new TagCatalogService(new DocumentLocalizationService()), settings, new PersistenceService(settings, folders), folders, index);
                var finance = new FinanceService(folders, salaries, new LocalDbService(folders, salaries), companies, index, suppressStartupNotifications: true);

                var folder = Path.Combine(folders.GetEmployeesFolder(Firm), "Ivan_Test - 01.03.2026");
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "employee.json"),
                    JsonSerializer.Serialize(new EmployeeData { UniqueId = "ivan", FirstName = "Ivan", LastName = "Test", StartDate = "01.03.2026" }));

                var ivan = Person(39, 150, 7000, paid);
                ivan.EmployeeId = "ivan";
                ivan.EmployeeFolder = folder;
                ivan.FullName = "Test Ivan";
                salaries.SaveMonthPayments(2026, 11, new[] { ivan }, Array.Empty<FirmExpense>());

                var debt = finance.CalculateCarriedDebtForEntries(new[] { ("row", "ivan", folder, Firm) }, 2026, 12);

                Assert.Equal((decimal)expected, debt["row"]);
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
