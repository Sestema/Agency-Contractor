using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public class SalaryDbServiceTests : IDisposable
    {
        private readonly string _testRootPath;
        private readonly AppSettingsService _appSettingsService;
        private readonly FolderService _folderService;
        private readonly SalaryDbService _salaryDbService;

        public SalaryDbServiceTests()
        {
            _testRootPath = Path.Combine(Path.GetTempPath(), "AgencyContractorSalaryDbTests_" + Guid.NewGuid());
            Directory.CreateDirectory(_testRootPath);

            _appSettingsService = new AppSettingsService();
            _appSettingsService.Settings.RootFolderPath = _testRootPath;
            _folderService = new FolderService(_appSettingsService);
            _salaryDbService = new SalaryDbService(_folderService);
        }

        [Fact]
        public void ReplaceMonthData_ShouldCreateMonthDatabase()
        {
            var entries = new List<SalaryEntry>
            {
                new()
                {
                    EmployeeId = "emp-1",
                    EmployeeFolder = @"C:\Employees\John",
                    FullName = "John Doe",
                    FirmName = "Firm A",
                    HoursWorked = 160m,
                    HourlyRate = 120m,
                    Advance = 2000m,
                    SavedNetSalary = 17200m,
                    Status = "paid"
                }
            };

            var expenses = new List<FirmExpense>
            {
                new()
                {
                    Id = "exp-1",
                    FirmName = "Firm A",
                    Year = 2026,
                    Month = 3,
                    Name = "Fuel",
                    Amount = 1200.50m
                }
            };

            _salaryDbService.ReplaceMonthData(2026, 3, entries, expenses);

            Assert.True(File.Exists(_salaryDbService.GetMonthDbPath(2026, 3)));
        }

        [Fact]
        public void MonthDbExists_ShouldRefreshIndex_WhenMonthFileAppearsAfterInitialMiss()
        {
            Assert.False(_salaryDbService.MonthDbExists(2026, 12));

            var folder = _salaryDbService.SalaryDbFolder;
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "salary_2026_12.db"), string.Empty);

            Assert.True(_salaryDbService.MonthDbExists(2026, 12));
        }

        [Fact]
        public void GetMonthValidationSnapshot_ShouldReturnImportedCountsAndTotals()
        {
            var entries = new List<SalaryEntry>
            {
                new()
                {
                    EmployeeId = "emp-1",
                    EmployeeFolder = @"C:\Employees\John",
                    FullName = "John Doe",
                    FirmName = "Firm A",
                    HoursWorked = 160m,
                    HourlyRate = 120m,
                    Advance = 2000m,
                    SavedNetSalary = 17200m,
                    Status = "paid",
                    CustomValues = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["bonus"] = 1500m
                    }
                },
                new()
                {
                    EmployeeId = "emp-2",
                    EmployeeFolder = @"C:\Employees\Jane",
                    FullName = "Jane Doe",
                    FirmName = "Firm B",
                    HoursWorked = 150m,
                    HourlyRate = 110m,
                    Advance = 1000m,
                    SavedNetSalary = 15500m,
                    Status = "pending"
                }
            };

            var expenses = new List<FirmExpense>
            {
                new() { Id = "exp-1", FirmName = "Firm A", Year = 2026, Month = 4, Name = "Fuel", Amount = 500m },
                new() { Id = "exp-2", FirmName = "Firm B", Year = 2026, Month = 4, Name = "Hotel", Amount = 700m }
            };

            _salaryDbService.ReplaceMonthData(2026, 4, entries, expenses);

            var snapshot = _salaryDbService.GetMonthValidationSnapshot(2026, 4);

            Assert.Equal(2, snapshot.EntryCount);
            Assert.Equal(2, snapshot.ExpenseCount);
            Assert.Equal(32700m, snapshot.SavedNetSalaryTotal);
            Assert.Equal(1, snapshot.StatusCounts["paid"]);
            Assert.Equal(1, snapshot.StatusCounts["pending"]);
        }

        [Fact]
        public void ReplaceMonthData_ShouldOverwriteExistingMonthData()
        {
            _salaryDbService.ReplaceMonthData(2026, 5,
                new List<SalaryEntry>
                {
                    new()
                    {
                        EmployeeFolder = @"C:\Employees\One",
                        FirmName = "Firm A",
                        FullName = "One User",
                        SavedNetSalary = 100m,
                        Status = "pending"
                    }
                },
                new List<FirmExpense>());

            _salaryDbService.ReplaceMonthData(2026, 5,
                new List<SalaryEntry>
                {
                    new()
                    {
                        EmployeeFolder = @"C:\Employees\Two",
                        FirmName = "Firm B",
                        FullName = "Two User",
                        SavedNetSalary = 250m,
                        Status = "paid"
                    }
                },
                new List<FirmExpense>());

            var snapshot = _salaryDbService.GetMonthValidationSnapshot(2026, 5);

            Assert.Equal(1, snapshot.EntryCount);
            Assert.Equal(250m, snapshot.SavedNetSalaryTotal);
            Assert.DoesNotContain(snapshot.StatusCounts, pair => pair.Key.Equals("pending", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(1, snapshot.StatusCounts["paid"]);
        }

        [Fact]
        public void SaveMonthPayments_ShouldMergeChangedRows_WithoutDeletingOtherEmployees()
        {
            _salaryDbService.ReplaceMonthData(2026, 12,
                new List<SalaryEntry>
                {
                    new()
                    {
                        EmployeeId = "emp-a",
                        EmployeeFolder = @"C:\Employees\A",
                        FirmName = "Firm A",
                        FullName = "Employee A",
                        HoursWorked = 0m,
                        HourlyRate = 100m,
                        SavedNetSalary = 0m,
                        Status = "pending"
                    },
                    new()
                    {
                        EmployeeId = "emp-b",
                        EmployeeFolder = @"C:\Employees\B",
                        FirmName = "Firm A",
                        FullName = "Employee B",
                        HoursWorked = 8m,
                        HourlyRate = 150m,
                        SavedNetSalary = 1200m,
                        Status = "paid"
                    }
                },
                new List<FirmExpense>());

            var (loadedBeforeSave, _) = _salaryDbService.LoadMonthPayments(2026, 12);
            var changedA = loadedBeforeSave.Single(entry => entry.EmployeeId == "emp-a");
            changedA.HoursWorked = 10m;
            changedA.SavedNetSalary = 1000m;

            _salaryDbService.SaveMonthPayments(2026, 12,
                new List<SalaryEntry> { changedA },
                new List<FirmExpense>());

            var (entries, _) = _salaryDbService.LoadMonthPayments(2026, 12);

            Assert.Equal(2, entries.Count);
            Assert.Contains(entries, entry => entry.EmployeeId == "emp-a" && entry.HoursWorked == 10m && entry.SavedNetSalary == 1000m);
            Assert.Contains(entries, entry => entry.EmployeeId == "emp-b" && entry.HoursWorked == 8m && entry.SavedNetSalary == 1200m);
        }

        [Fact]
        public void SaveMonthPayments_ShouldRemoveOldFolderDuplicate_ForSameEmployeeIdAndFirm()
        {
            _salaryDbService.ReplaceMonthData(2026, 5,
                new List<SalaryEntry>
                {
                    new()
                    {
                        EmployeeId = "emp-a",
                        EmployeeFolder = @"C:\Employees\OldA",
                        FirmName = "Firm A",
                        FullName = "Employee A",
                        HoursWorked = 0m,
                        HourlyRate = 100m,
                        SavedNetSalary = 0m,
                        Status = "pending"
                    }
                },
                new List<FirmExpense>());

            var (loadedBeforeSave, _) = _salaryDbService.LoadMonthPayments(2026, 5);
            var changedA = loadedBeforeSave.Single(entry => entry.EmployeeId == "emp-a");
            changedA.EmployeeFolder = @"C:\Employees\NewA";
            changedA.HoursWorked = 233m;
            changedA.SavedNetSalary = 23300m;

            _salaryDbService.SaveMonthPayments(2026, 5,
                new List<SalaryEntry> { changedA },
                new List<FirmExpense>());

            var (entries, _) = _salaryDbService.LoadMonthPayments(2026, 5);

            var employeeEntries = entries.Where(entry => entry.EmployeeId == "emp-a" && entry.FirmName == "Firm A").ToList();
            var entry = Assert.Single(employeeEntries);
            Assert.Equal(@"C:\Employees\NewA", entry.EmployeeFolder);
            Assert.Equal(233m, entry.HoursWorked);
            Assert.Equal(23300m, entry.SavedNetSalary);
        }

        [Fact]
        public void LoadMonthPayments_ShouldReturnNewestDuplicateFirst_ForLegacyDuplicateRows()
        {
            _salaryDbService.ReplaceMonthData(2026, 5,
                new List<SalaryEntry>
                {
                    new()
                    {
                        EmployeeId = "emp-a",
                        EmployeeFolder = @"C:\Employees\OldA",
                        FirmName = "Firm A",
                        FullName = "Employee A",
                        HoursWorked = 0m,
                        HourlyRate = 100m,
                        SavedNetSalary = 0m,
                        Status = "pending"
                    }
                },
                new List<FirmExpense>());

            using (var connection = new SqliteConnection($"Data Source={_salaryDbService.GetMonthDbPath(2026, 5)};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = @"
INSERT INTO salary_entries (
    firm_name, year, month, employee_id, employee_folder, full_name,
    hours_worked, hourly_rate, advance, saved_net_salary, status, note, color_tag, custom_values, updated_at
) VALUES (
    @firmName, 2026, 5, @employeeId, @employeeFolder, @fullName,
    @hoursWorked, @hourlyRate, '0', @savedNetSalary, 'pending', '', '', '{}', @updatedAt
);";
                command.Parameters.AddWithValue("@firmName", "Firm A");
                command.Parameters.AddWithValue("@employeeId", "emp-a");
                command.Parameters.AddWithValue("@employeeFolder", @"C:\Employees\NewA");
                command.Parameters.AddWithValue("@fullName", "Employee A");
                command.Parameters.AddWithValue("@hoursWorked", "233");
                command.Parameters.AddWithValue("@hourlyRate", "100");
                command.Parameters.AddWithValue("@savedNetSalary", "23300");
                command.Parameters.AddWithValue("@updatedAt", "2099-05-07T18:25:38.0000000Z");
                command.ExecuteNonQuery();
            }

            var (entries, _) = _salaryDbService.LoadMonthPayments(2026, 5);

            var employeeEntries = entries.Where(entry => entry.EmployeeId == "emp-a" && entry.FirmName == "Firm A").ToList();
            Assert.Equal(2, employeeEntries.Count);
            Assert.Equal(@"C:\Employees\NewA", employeeEntries[0].EmployeeFolder);
            Assert.Equal(233m, employeeEntries[0].HoursWorked);
        }

        [Fact]
        public void GetSavedPaymentsForEmployee_ShouldFallbackToFolder_WhenDbRowEmployeeIdIsEmpty()
        {
            _salaryDbService.ReplaceMonthData(2026, 6,
                new List<SalaryEntry>
                {
                    new()
                    {
                        EmployeeId = string.Empty,
                        EmployeeFolder = @"C:\Employees\John",
                        FirmName = "Firm A",
                        FullName = "John Doe",
                        SavedNetSalary = 1234m,
                        Status = "paid"
                    }
                },
                new List<FirmExpense>());

            var result = _salaryDbService.GetSavedPaymentsForEmployee(
                @"C:\Employees\John",
                "emp-123",
                "Firm A",
                "2026-07");

            var month = Assert.Single(result);
            Assert.Equal("2026-06", month.Key);
            Assert.Equal(1234m, month.Value.netSalary);
            Assert.True(month.Value.paid);
        }

        [Fact]
        public void ParseDecimal_WhenValueIsInvalid_ShouldLogWarning_AndReturnZero()
        {
            // Not in the folder of this test: it is deleted, and then every line written by the other tests waits and tries again.
            LoggingService.Initialize(Path.Combine(Path.GetTempPath(), "AgencyContractorTestLogs"));
            var parseMethod = typeof(SalaryDbService).GetMethod("ParseDecimal", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(parseMethod);

            var result = (decimal)parseMethod!.Invoke(null, new object?[] { "not-a-number" })!;

            Assert.Equal(0m, result);
            Assert.Contains(LoggingService.GetRecentEntries(), entry =>
                entry.Module == "SalaryDbService.ParseDecimal"
                && entry.Severity == "WARN"
                && entry.Message.Contains("not-a-number", StringComparison.Ordinal));
        }

        [Fact]
        public void UpdateHourlyRateForward_ShouldFallbackToFolder_WhenDbRowEmployeeIdIsEmpty()
        {
            _salaryDbService.ReplaceMonthData(2026, 7,
                new List<SalaryEntry>
                {
                    new()
                    {
                        EmployeeId = string.Empty,
                        EmployeeFolder = @"C:\Employees\John",
                        FirmName = "Firm A",
                        FullName = "John Doe",
                        HourlyRate = 50m,
                        SavedNetSalary = 1000m,
                        Status = "pending"
                    }
                },
                new List<FirmExpense>());

            _salaryDbService.UpdateHourlyRateForward(
                "emp-123",
                @"C:\Employees\John",
                "Firm A",
                77m,
                "2026-06");

            var (entries, _) = _salaryDbService.LoadMonthPayments(2026, 7);
            var updated = Assert.Single(entries);
            Assert.Equal(77m, updated.HourlyRate);
        }

        [Fact]
        public void UpsertFirmExpense_ShouldInsertOrUpdateSingleExpense()
        {
            _salaryDbService.ReplaceMonthData(2026, 8, new List<SalaryEntry>(), new List<FirmExpense>());

            _salaryDbService.UpsertFirmExpense(2026, 8, new FirmExpense
            {
                Id = "exp-1",
                FirmName = "Firm A",
                Year = 2026,
                Month = 8,
                Name = "Fuel",
                Amount = 100m
            });

            _salaryDbService.UpsertFirmExpense(2026, 8, new FirmExpense
            {
                Id = "exp-1",
                FirmName = "Firm A",
                Year = 2026,
                Month = 8,
                Name = "Fuel Updated",
                Amount = 250m
            });

            var (_, expenses) = _salaryDbService.LoadMonthPayments(2026, 8);
            var stored = Assert.Single(expenses);
            Assert.Equal("exp-1", stored.Id);
            Assert.Equal("Fuel Updated", stored.Name);
            Assert.Equal(250m, stored.Amount);
        }

        [Fact]
        public void DeleteFirmExpense_ShouldRemoveOnlyMatchingExpense()
        {
            _salaryDbService.ReplaceMonthData(2026, 9,
                new List<SalaryEntry>(),
                new List<FirmExpense>
                {
                    new() { Id = "exp-1", FirmName = "Firm A", Year = 2026, Month = 9, Name = "Fuel", Amount = 100m },
                    new() { Id = "exp-2", FirmName = "Firm B", Year = 2026, Month = 9, Name = "Hotel", Amount = 200m }
                });

            var deleted = _salaryDbService.DeleteFirmExpense(2026, 9, "exp-1");

            Assert.True(deleted);
            var (_, expenses) = _salaryDbService.LoadMonthPayments(2026, 9);
            var remaining = Assert.Single(expenses);
            Assert.Equal("exp-2", remaining.Id);
        }

        [Fact]
        public void ReplaceFirmExpensesForFirm_ShouldAffectOnlyTargetFirm()
        {
            _salaryDbService.ReplaceMonthData(2026, 10,
                new List<SalaryEntry>(),
                new List<FirmExpense>
                {
                    new() { Id = "exp-a1", FirmName = "Firm A", Year = 2026, Month = 10, Name = "Fuel", Amount = 100m },
                    new() { Id = "exp-b1", FirmName = "Firm B", Year = 2026, Month = 10, Name = "Hotel", Amount = 200m }
                });

            _salaryDbService.ReplaceFirmExpensesForFirm(2026, 10, "Firm A",
                new List<FirmExpense>
                {
                    new() { Id = "exp-a2", FirmName = "Firm A", Year = 2026, Month = 10, Name = "Parking", Amount = 300m }
                });

            var (_, expenses) = _salaryDbService.LoadMonthPayments(2026, 10);
            Assert.Equal(2, expenses.Count);
            Assert.Contains(expenses, e => e.Id == "exp-a2" && e.FirmName == "Firm A");
            Assert.Contains(expenses, e => e.Id == "exp-b1" && e.FirmName == "Firm B");
            Assert.DoesNotContain(expenses, e => e.Id == "exp-a1");
        }

        [Fact]
        public void RemapCustomFieldIdAcrossMonths_ShouldMoveStoredCustomValuesToLegacyId()
        {
            _salaryDbService.ReplaceMonthData(2026, 11,
                new List<SalaryEntry>
                {
                    new()
                    {
                        EmployeeId = "emp-1",
                        EmployeeFolder = @"C:\Employees\John",
                        FullName = "John Doe",
                        FirmName = "Firm A",
                        SavedNetSalary = 1000m,
                        Status = "paid",
                        CustomValues = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["sqlite-id"] = 333m
                        }
                    }
                },
                new List<FirmExpense>());

            var updatedRows = _salaryDbService.RemapCustomFieldIdAcrossMonths("sqlite-id", "legacy-id");

            Assert.Equal(1, updatedRows);

            var (entries, _) = _salaryDbService.LoadMonthPayments(2026, 11);
            var entry = Assert.Single(entries);
            Assert.True(entry.CustomValues.ContainsKey("legacy-id"));
            Assert.Equal(333m, entry.CustomValues["legacy-id"]);
            Assert.False(entry.CustomValues.ContainsKey("sqlite-id"));
        }

        [Fact]
        public void RenameFirmReferences_ShouldRenameEveryMonth_IncludingPaidRows()
        {
            var oldFolder = Path.Combine(_testRootPath, "Firm A");
            var newFolder = Path.Combine(_testRootPath, "Firm B");
            _salaryDbService.ReplaceMonthData(
                2026,
                5,
                new List<SalaryEntry>
                {
                    new()
                    {
                        EmployeeId = "emp-paid",
                        EmployeeFolder = Path.Combine(oldFolder, "Employees", "Paid"),
                        FirmName = "Firm A",
                        FullName = "Paid Employee",
                        HoursWorked = 160m,
                        SavedNetSalary = 16000m,
                        Status = "paid"
                    }
                },
                new List<FirmExpense>
                {
                    new() { Id = "old-expense", FirmName = "Firm A", Year = 2026, Month = 5, Amount = 100m }
                });
            _salaryDbService.ReplaceMonthData(
                2026,
                6,
                new List<SalaryEntry>
                {
                    new()
                    {
                        EmployeeId = "emp-pending",
                        EmployeeFolder = Path.Combine(oldFolder, "Employees", "Pending"),
                        FirmName = "Firm A",
                        FullName = "Pending Employee",
                        HoursWorked = 80m,
                        SavedNetSalary = 8000m,
                        Status = "pending"
                    },
                    new()
                    {
                        EmployeeId = "emp-paid-current",
                        EmployeeFolder = Path.Combine(oldFolder, "Employees", "PaidCurrent"),
                        FirmName = "Firm A",
                        FullName = "Paid Current Employee",
                        HoursWorked = 120m,
                        SavedNetSalary = 12000m,
                        Status = "paid"
                    }
                },
                new List<FirmExpense>
                {
                    new() { Id = "new-expense", FirmName = "Firm A", Year = 2026, Month = 6, Amount = 200m }
                });

            var result = _salaryDbService.RenameFirmReferences(
                "Firm A",
                "Firm B",
                oldFolder,
                newFolder);

            var (mayEntries, mayExpenses) = _salaryDbService.LoadMonthPayments(2026, 5);
            var historical = Assert.Single(mayEntries);
            Assert.Equal("Firm B", historical.FirmName);
            Assert.Equal("paid", historical.Status);
            Assert.Equal(16000m, historical.SavedNetSalary);
            Assert.StartsWith(newFolder, historical.EmployeeFolder, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("Firm B", Assert.Single(mayExpenses).FirmName);

            var (juneEntries, juneExpenses) = _salaryDbService.LoadMonthPayments(2026, 6);
            Assert.Contains(juneEntries, entry =>
                entry.EmployeeId == "emp-pending"
                && entry.FirmName == "Firm B"
                && entry.HoursWorked == 80m
                && entry.EmployeeFolder.StartsWith(newFolder, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(juneEntries, entry =>
                entry.EmployeeId == "emp-paid-current"
                && entry.FirmName == "Firm B"
                && entry.HoursWorked == 120m
                && entry.EmployeeFolder.StartsWith(newFolder, StringComparison.OrdinalIgnoreCase));
            Assert.Equal("Firm B", Assert.Single(juneExpenses).FirmName);
            Assert.Equal(2, result.DatabasesUpdated);
            Assert.Equal(3, result.EntriesRenamed);
            Assert.Equal(3, result.EntryPathsUpdated);
            Assert.False(string.IsNullOrWhiteSpace(result.BackupFolderPath));
        }

        [Fact]
        public void RenameFirmReferences_ShouldRemoveEmptyNewNameDuplicate()
        {
            var oldFolder = Path.Combine(_testRootPath, "Firm A");
            var newFolder = Path.Combine(_testRootPath, "Firm B");
            _salaryDbService.ReplaceMonthData(
                2026,
                6,
                new List<SalaryEntry>
                {
                    new()
                    {
                        EmployeeId = "emp-1",
                        EmployeeFolder = Path.Combine(oldFolder, "Employees", "One"),
                        FirmName = "Firm A",
                        FullName = "Employee One",
                        HoursWorked = 100m,
                        SavedNetSalary = 10000m,
                        Status = "pending"
                    },
                    new()
                    {
                        EmployeeId = "emp-1",
                        EmployeeFolder = Path.Combine(newFolder, "Employees", "One"),
                        FirmName = "Firm B",
                        FullName = "Employee One",
                        HourlyRate = 100m,
                        Status = "pending"
                    }
                },
                new List<FirmExpense>());

            var result = _salaryDbService.RenameFirmReferences(
                "Firm A",
                "Firm B",
                oldFolder,
                newFolder);

            var (entries, _) = _salaryDbService.LoadMonthPayments(2026, 6);
            var entry = Assert.Single(entries);
            Assert.Equal("Firm B", entry.FirmName);
            Assert.Equal(100m, entry.HoursWorked);
            Assert.Equal(10000m, entry.SavedNetSalary);
            Assert.Equal(1, result.EmptyDuplicatesRemoved);
        }

        [Fact]
        public void RenameFirmReferences_ShouldRejectTwoNonEmptyRows_AndRestoreDatabase()
        {
            var oldFolder = Path.Combine(_testRootPath, "Firm A");
            var newFolder = Path.Combine(_testRootPath, "Firm B");
            _salaryDbService.ReplaceMonthData(
                2026,
                6,
                new List<SalaryEntry>
                {
                    new()
                    {
                        EmployeeId = "emp-1",
                        EmployeeFolder = Path.Combine(oldFolder, "Employees", "One"),
                        FirmName = "Firm A",
                        FullName = "Employee One",
                        HoursWorked = 100m,
                        SavedNetSalary = 10000m,
                        Status = "pending"
                    },
                    new()
                    {
                        EmployeeId = "emp-1",
                        EmployeeFolder = Path.Combine(newFolder, "Employees", "One"),
                        FirmName = "Firm B",
                        FullName = "Employee One",
                        HoursWorked = 20m,
                        SavedNetSalary = 2000m,
                        Status = "pending"
                    }
                },
                new List<FirmExpense>());

            var exception = Assert.Throws<InvalidOperationException>(() =>
                _salaryDbService.RenameFirmReferences(
                    "Firm A",
                    "Firm B",
                    oldFolder,
                    newFolder));

            Assert.Contains("два непорожні", exception.Message, StringComparison.OrdinalIgnoreCase);
            var (entries, _) = _salaryDbService.LoadMonthPayments(2026, 6);
            Assert.Equal(2, entries.Count);
            Assert.Contains(entries, entry => entry.FirmName == "Firm A" && entry.HoursWorked == 100m);
            Assert.Contains(entries, entry => entry.FirmName == "Firm B" && entry.HoursWorked == 20m);
        }

        [Fact]
        public void DiscoverAndRepair_ShouldRecoverOrphanFirmNameAfterFolderRename()
        {
            var oldFolder = Path.Combine(_testRootPath, "Firm A");
            var newFolder = Path.Combine(_testRootPath, "Firm B");
            _salaryDbService.ReplaceMonthData(
                2026,
                4,
                new List<SalaryEntry>
                {
                    new()
                    {
                        EmployeeId = "emp-orphan",
                        EmployeeFolder = Path.Combine(oldFolder, "Employees", "Halyna"),
                        FirmName = "Firm A",
                        FullName = "Halyna Sylymonka",
                        HoursWorked = 260m,
                        SavedNetSalary = 41600m,
                        Status = "paid"
                    }
                },
                new List<FirmExpense>());

            var discoveredBefore = _salaryDbService.DiscoverFirmNamesForCompanyFolder(newFolder);
            Assert.Empty(discoveredBefore);

            var repaired = _salaryDbService.RepairEmployeeFolderPrefixes(oldFolder, newFolder);
            Assert.Equal(1, repaired);

            var discoveredAfter = _salaryDbService.DiscoverFirmNamesForCompanyFolder(newFolder);
            Assert.Contains("Firm A", discoveredAfter);

            var (entries, _) = _salaryDbService.LoadMonthPayments(2026, 4);
            var entry = Assert.Single(entries);
            Assert.Equal("Firm A", entry.FirmName);
            Assert.Equal(260m, entry.HoursWorked);
            Assert.StartsWith(newFolder, entry.EmployeeFolder, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void DiscoverFirmNamesForCompanyFolderPrefixes_ShouldFindAliasOnCurrentFolderPath()
        {
            var currentFolder = Path.Combine(_testRootPath, "Holz_Schiller_s.r.o.");
            var historicalFolder = Path.Combine(_testRootPath, "Holz_Schiller_s.r.o._(Klatovy)");
            _salaryDbService.ReplaceMonthData(
                2026,
                5,
                new List<SalaryEntry>
                {
                    new()
                    {
                        EmployeeId = "emp-domanskyi",
                        EmployeeFolder = Path.Combine(currentFolder, "Employees", "Ihor Domanskyi"),
                        FirmName = "Holz Schiller s.r.o. (Klatovy)",
                        FullName = "Ihor Domanskyi",
                        HoursWorked = 135m,
                        SavedNetSalary = 4505m,
                        Status = "paid"
                    }
                },
                new List<FirmExpense>());

            var discovered = _salaryDbService.DiscoverFirmNamesForCompanyFolderPrefixes(
                new[] { currentFolder, historicalFolder });

            Assert.Contains("Holz Schiller s.r.o. (Klatovy)", discovered);
        }

        [Fact]
        public void TryExtractCompanyFolderFromEmployeePath_ShouldReturnCompanyRoot()
        {
            var companyFolder = Path.Combine(_testRootPath, "Holz_Schiller_s.r.o.");
            var employeeFolder = Path.Combine(companyFolder, "Employees", "Ihor Domanskyi");

            var extracted = SalaryDbService.TryExtractCompanyFolderFromEmployeePath(employeeFolder);

            Assert.Equal(companyFolder, extracted);
        }

        public void Dispose()
        {
            // The log is one for all tests. Left in a deleted folder, it makes every later record wait and try again.
            if (LoggingService.GetLogPath().StartsWith(_testRootPath, StringComparison.OrdinalIgnoreCase))
                typeof(LoggingService).GetField("_logPath", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);
            try { Directory.Delete(_testRootPath, true); } catch { }
        }
    }
}
