using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Npgsql;
using Win11DesktopApp.Models;

namespace Win11DesktopApp.Services
{
    /// <summary>Somebody has changed or deleted the expense since it was read here, so it was not overwritten.</summary>
    public sealed class ExpenseChangedElsewhereException(bool deleted)
        : InvalidOperationException(ServerWorkspace.Text(deleted ? "FinExpenseDeletedElsewhere" : "FinExpenseChangedElsewhere"));

    /// <summary>An advance was added or deleted elsewhere while the person was being paid here.</summary>
    public sealed class AdvanceChangedElsewhereException(string message) : InvalidOperationException(message);

    public sealed class PostgresFinanceMonthPaymentsStorage : IFinanceMonthPaymentsStorage
    {
        private readonly AppSettingsService _settingsService;
        private readonly object _initLock = new();
        private bool _isInitialized;

        public PostgresFinanceMonthPaymentsStorage(AppSettingsService settingsService)
        {
            _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        }

        public bool MonthDbExists(int year, int month)
        {
            EnsureInitialized();
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT EXISTS (
    SELECT 1 FROM salary.salary_entries WHERE source_year = @year AND source_month = @month
    UNION ALL
    SELECT 1 FROM salary.salary_expenses WHERE source_year = @year AND source_month = @month
);";
            command.Parameters.AddWithValue("year", year);
            command.Parameters.AddWithValue("month", month);
            return command.ExecuteScalar() is bool exists && exists;
        }

        public IEnumerable<(int year, int month, string path)> EnumerateMonthDatabases()
        {
            EnsureInitialized();
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT source_year, source_month
FROM (
    SELECT source_year, source_month FROM salary.salary_entries
    UNION
    SELECT source_year, source_month FROM salary.salary_expenses
) months
ORDER BY source_year, source_month;";

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var year = reader.GetInt32(0);
                var month = reader.GetInt32(1);
                yield return (year, month, $"postgres://salary/{year:D4}-{month:D2}");
            }
        }

        public (List<SalaryEntry> entries, List<FirmExpense> expenses) LoadMonthPayments(int year, int month)
        {
            EnsureInitialized();
            using var connection = OpenConnection();
            var entries = new List<SalaryEntry>();
            var expenses = new List<FirmExpense>();

            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"
SELECT employee_id, employee_folder, full_name, firm_name, hours_worked, hourly_rate, advance,
       saved_net_salary, status, note, color_tag, custom_values, updated_at
FROM salary.salary_entries
WHERE source_year = @year AND source_month = @month
ORDER BY lower(firm_name), COALESCE(updated_at, '') DESC, id DESC, lower(full_name);";
                command.Parameters.AddWithValue("year", year);
                command.Parameters.AddWithValue("month", month);

                using var reader = command.ExecuteReader();
                while (reader.Read())
                    entries.Add(ReadSalaryEntry(reader));
            }

            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"
SELECT id, firm_name, year, month, name, amount
FROM salary.salary_expenses
WHERE source_year = @year AND source_month = @month
ORDER BY firm_name, name;";
                command.Parameters.AddWithValue("year", year);
                command.Parameters.AddWithValue("month", month);

                using var reader = command.ExecuteReader();
                while (reader.Read())
                    expenses.Add(ReadFirmExpense(reader));
            }

            return (entries, expenses);
        }

        public List<FirmExpense> LoadFirmExpensesOnly(int year, int month)
        {
            EnsureInitialized();
            using var connection = OpenConnection();
            var expenses = new List<FirmExpense>();

            using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT id, firm_name, year, month, name, amount
FROM salary.salary_expenses
WHERE source_year = @year AND source_month = @month
ORDER BY firm_name, name;";
            command.Parameters.AddWithValue("year", year);
            command.Parameters.AddWithValue("month", month);

            using var reader = command.ExecuteReader();
            while (reader.Read())
                expenses.Add(ReadFirmExpense(reader));

            return expenses;
        }

        public void SaveMonthPayments(int year, int month, IReadOnlyList<SalaryEntry> entries, IReadOnlyList<FirmExpense> expenses)
            => ReplaceRows(year, month, null, entries, expenses);

        public void UpsertSalaryEntries(int year, int month, IReadOnlyList<SalaryEntry> entries, Action? lastCheck = null)
        {
            if (entries == null || entries.Count == 0)
                return;

            WriteEntries(entries, (connection, transaction) =>
            {
                lastCheck?.Invoke();
                var rowId = GetNextRowId(connection, transaction, year, month);
                foreach (var entry in entries)
                {
                    EnsureSalaryEntryNotStale(connection, transaction, year, month, entry);
                    DeleteSalaryEntry(connection, transaction, year, month, entry);
                    InsertSalaryEntry(connection, transaction, year, month, rowId++, entry);
                }
            });
        }

        public void ReplaceFirmPaymentsForFirm(int year, int month, string firmName, IReadOnlyList<SalaryEntry> entries, IReadOnlyList<FirmExpense> expenses)
            => ReplaceRows(year, month, firmName ?? string.Empty, entries, expenses);

        /// <summary>
        /// Writes a whole month, or one firm of it. Refused when another PC has changed the month since it was loaded.
        /// Expenses are saved one by one as soon as they are typed, so here only the missing ones are added.
        /// </summary>
        private void ReplaceRows(int year, int month, string? firmName, IReadOnlyList<SalaryEntry> entries, IReadOnlyList<FirmExpense> expenses)
        {
            entries ??= Array.Empty<SalaryEntry>();
            WriteEntries(entries, (connection, transaction) =>
            {
                EnsureMonthNotStale(connection, transaction, year, month, firmName, entries);
                DeleteEntryRows(connection, transaction, year, month, firmName);

                var rowId = GetNextRowId(connection, transaction, year, month);
                foreach (var entry in entries)
                    InsertSalaryEntry(connection, transaction, year, month, rowId++, entry);

                foreach (var expense in expenses ?? Array.Empty<FirmExpense>())
                    InsertSalaryExpense(connection, transaction, year, month, expense, keepExisting: true);
            });
        }

        private void WriteEntries(IReadOnlyList<SalaryEntry> entries, Action<NpgsqlConnection, NpgsqlTransaction> write)
        {
            var before = entries.Select(entry => entry.UpdatedAt).ToList();
            try
            {
                EnsureInitialized();
                using var connection = OpenConnection();
                using var transaction = BeginSalaryWrite(connection);
                write(connection, transaction);
                transaction.Commit();
            }
            catch
            {
                // Nothing was written, so the rows on the screen must not look newer than the saved ones.
                for (var i = 0; i < before.Count; i++)
                    entries[i].UpdatedAt = before[i];
                throw;
            }
        }

        /// <summary>
        /// Only one PC at a time writes salary rows; the others wait these few milliseconds. Otherwise two PCs take the
        /// same row number, and the check for a changed row could pass on both. Reading never waits.
        /// </summary>
        private static NpgsqlTransaction BeginSalaryWrite(NpgsqlConnection connection)
        {
            var transaction = connection.BeginTransaction();
            using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('salary-entries', 0));", connection, transaction);
            command.ExecuteNonQuery();
            return transaction;
        }

        public IDisposable HoldWrites()
        {
            EnsureInitialized();
            var connection = OpenConnection();
            try
            {
                return new HeldWrites(connection, BeginSalaryWrite(connection));
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        private sealed class HeldWrites(NpgsqlConnection connection, NpgsqlTransaction transaction) : IDisposable
        {
            // The transaction itself writes nothing: ending it only lets the others go on.
            public void Dispose()
            {
                using (connection)
                    transaction.Dispose();
            }
        }

        public int RemoveEmployeeSalaryEntries(string? employeeId, string? originalFolder, string? deletedFolder)
        {
            var id = employeeId?.Trim() ?? string.Empty;
            var original = NormalizeEmployeePath(originalFolder);
            var deleted = NormalizeEmployeePath(deletedFolder);
            if (string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(original) && string.IsNullOrWhiteSpace(deleted))
                return 0;

            EnsureInitialized();
            using var connection = OpenConnection();
            using var transaction = BeginSalaryWrite(connection);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
DELETE FROM salary.salary_entries
WHERE (@employeeId <> '' AND COALESCE(employee_id, '') <> '' AND lower(employee_id) = lower(@employeeId))
   OR (@originalFolder <> '' AND lower(COALESCE(employee_folder, '')) = lower(@originalFolder))
   OR (@deletedFolder <> '' AND lower(COALESCE(employee_folder, '')) = lower(@deletedFolder));";
            command.Parameters.AddWithValue("employeeId", id);
            command.Parameters.AddWithValue("originalFolder", ServerWorkspace.ToStored(original));
            command.Parameters.AddWithValue("deletedFolder", ServerWorkspace.ToStored(deleted));
            var count = command.ExecuteNonQuery();
            transaction.Commit();
            return count;
        }

        public int RemapEmployeeFolder(string? employeeId, string? fromFolderA, string? fromFolderB, string toFolder)
        {
            var target = NormalizeEmployeePath(toFolder);
            if (string.IsNullOrWhiteSpace(target))
                return 0;

            var id = employeeId?.Trim() ?? string.Empty;
            var fromA = NormalizeEmployeePath(fromFolderA);
            var fromB = NormalizeEmployeePath(fromFolderB);
            if (string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(fromA) && string.IsNullOrWhiteSpace(fromB))
                return 0;

            EnsureInitialized();
            using var connection = OpenConnection();
            using var transaction = BeginSalaryWrite(connection);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
UPDATE salary.salary_entries
SET employee_folder = @toFolder,
    employee_id = CASE
        WHEN @employeeId <> '' AND (COALESCE(employee_id, '') = '' OR lower(employee_id) = lower(@employeeId))
            THEN @employeeId
        ELSE employee_id
    END,
    updated_at = @updatedAt
WHERE (
        (@employeeId <> '' AND COALESCE(employee_id, '') <> '' AND lower(employee_id) = lower(@employeeId))
        OR (@fromFolderA <> '' AND lower(COALESCE(employee_folder, '')) = lower(@fromFolderA))
        OR (@fromFolderB <> '' AND lower(COALESCE(employee_folder, '')) = lower(@fromFolderB))
      )
  AND lower(COALESCE(employee_folder, '')) <> lower(@toFolder);";
            command.Parameters.AddWithValue("toFolder", ServerWorkspace.ToStored(target));
            command.Parameters.AddWithValue("employeeId", id);
            command.Parameters.AddWithValue("fromFolderA", fromA);
            command.Parameters.AddWithValue("fromFolderB", fromB);
            command.Parameters.AddWithValue("updatedAt", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            var count = command.ExecuteNonQuery();
            transaction.Commit();
            return count;
        }

        public void UpsertFirmExpense(int year, int month, FirmExpense expense)
        {
            EnsureInitialized();
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            if (expense.Stored is { } seen)
            {
                var now = LockExpense(connection, transaction, year, month, expense.Id) ?? throw new ExpenseChangedElsewhereException(deleted: true);
                if (now != seen && now != (expense.Name ?? string.Empty, expense.Amount))
                    throw new ExpenseChangedElsewhereException(deleted: false);
            }

            InsertSalaryExpense(connection, transaction, year, month, expense);
            transaction.Commit();
        }

        /// <summary>The expense as it is now. Nobody else can change it until the transaction ends.</summary>
        private static (string Name, decimal Amount)? LockExpense(NpgsqlConnection connection, NpgsqlTransaction transaction, int year, int month, string expenseId)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
SELECT name, amount
FROM salary.salary_expenses
WHERE source_year = @year AND source_month = @month AND id = @id
FOR UPDATE;";
            command.Parameters.AddWithValue("year", year);
            command.Parameters.AddWithValue("month", month);
            command.Parameters.AddWithValue("id", expenseId);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return null;
            return (reader.IsDBNull(0) ? string.Empty : reader.GetString(0), reader.IsDBNull(1) ? 0m : ParseDecimal(reader.GetString(1)));
        }

        public bool DeleteFirmExpense(int year, int month, string expenseId, (string Name, decimal Amount)? seen = null)
        {
            if (string.IsNullOrWhiteSpace(expenseId))
                return false;

            EnsureInitialized();
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            if (seen != null && LockExpense(connection, transaction, year, month, expenseId) is { } now && now != seen)
                throw new ExpenseChangedElsewhereException(deleted: false);

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
DELETE FROM salary.salary_expenses
WHERE source_year = @year AND source_month = @month AND id = @id;";
            command.Parameters.AddWithValue("year", year);
            command.Parameters.AddWithValue("month", month);
            command.Parameters.AddWithValue("id", expenseId);
            var deleted = command.ExecuteNonQuery() > 0;
            transaction.Commit();
            return deleted;
        }

        public void ReplaceFirmExpensesForFirm(int year, int month, string firmName, IReadOnlyList<FirmExpense> expenses)
        {
            EnsureInitialized();
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            using (var deleteCommand = connection.CreateCommand())
            {
                deleteCommand.Transaction = transaction;
                deleteCommand.CommandText = @"
DELETE FROM salary.salary_expenses
WHERE source_year = @year
  AND source_month = @month
  AND lower(firm_name) = lower(@firmName);";
                deleteCommand.Parameters.AddWithValue("year", year);
                deleteCommand.Parameters.AddWithValue("month", month);
                deleteCommand.Parameters.AddWithValue("firmName", firmName ?? string.Empty);
                deleteCommand.ExecuteNonQuery();
            }

            foreach (var expense in expenses ?? Array.Empty<FirmExpense>())
                InsertSalaryExpense(connection, transaction, year, month, expense);

            transaction.Commit();
        }

        public void ReplaceAllFirmExpenses(int year, int month, IReadOnlyList<FirmExpense> expenses)
        {
            EnsureInitialized();
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            using (var deleteCommand = connection.CreateCommand())
            {
                deleteCommand.Transaction = transaction;
                deleteCommand.CommandText = @"
DELETE FROM salary.salary_expenses
WHERE source_year = @year AND source_month = @month;";
                deleteCommand.Parameters.AddWithValue("year", year);
                deleteCommand.Parameters.AddWithValue("month", month);
                deleteCommand.ExecuteNonQuery();
            }

            foreach (var expense in expenses ?? Array.Empty<FirmExpense>())
                InsertSalaryExpense(connection, transaction, year, month, expense);

            transaction.Commit();
        }

        public void UpdateHourlyRateForward(
            string? employeeId,
            string employeeFolder,
            string firmName,
            decimal newRate,
            string fromMonthKey,
            CancellationToken cancellationToken = default)
        {
            EnsureInitialized();
            using var connection = OpenConnection();

            foreach (var monthDb in EnumerateMonthDatabases().ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();

                var monthKey = $"{monthDb.year:D4}-{monthDb.month:D2}";
                if (string.Compare(monthKey, fromMonthKey, StringComparison.Ordinal) <= 0)
                    continue;

                using var transaction = BeginSalaryWrite(connection);
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = @"
UPDATE salary.salary_entries
SET hourly_rate = @hourlyRate,
    updated_at = @updatedAt
WHERE source_year = @sourceYear
  AND source_month = @sourceMonth
  AND lower(firm_name) = lower(@firmName)
  AND (
        (@employeeId <> '' AND COALESCE(employee_id, '') <> '' AND lower(employee_id) = lower(@employeeId))
        OR ((@employeeId = '' OR COALESCE(employee_id, '') = '') AND lower(COALESCE(employee_folder, '')) = lower(@employeeFolder))
      );";
                command.Parameters.AddWithValue("hourlyRate", ToInvariant(newRate));
                command.Parameters.AddWithValue("updatedAt", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                command.Parameters.AddWithValue("sourceYear", monthDb.year);
                command.Parameters.AddWithValue("sourceMonth", monthDb.month);
                command.Parameters.AddWithValue("firmName", firmName ?? string.Empty);
                command.Parameters.AddWithValue("employeeId", employeeId ?? string.Empty);
                command.Parameters.AddWithValue("employeeFolder", ServerWorkspace.ToStored(employeeFolder));
                command.ExecuteNonQuery();
                transaction.Commit();
            }
        }

        public Dictionary<string, Dictionary<string, (decimal netSalary, bool paid)>> GetSavedPaymentsForAllRequests(
            string beforeMonthKey,
            IReadOnlyList<(string requestKey, string firmName, string employeeFolder, string? employeeId)> requests)
        {
            var result = requests.ToDictionary(
                request => request.requestKey,
                _ => new Dictionary<string, (decimal netSalary, bool paid)>(StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);

            if (requests.Count == 0)
                return result;

            EnsureInitialized();
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT source_year, source_month, employee_id, employee_folder, firm_name, saved_net_salary, status
FROM salary.salary_entries
WHERE (source_year::text || '-' || lpad(source_month::text, 2, '0')) < @beforeMonthKey;";
            command.Parameters.AddWithValue("beforeMonthKey", beforeMonthKey);

            var requestIndexes = BuildSavedPaymentRequestIndexes(requests);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var monthKey = $"{reader.GetInt32(0):D4}-{reader.GetInt32(1):D2}";
                var employeeId = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                var employeeFolder = reader.IsDBNull(3) ? string.Empty : ServerWorkspace.FromStored(reader.GetString(3));
                var firmName = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
                var netSalary = reader.IsDBNull(5) ? 0m : ParseDecimal(reader.GetString(5));
                var status = reader.IsDBNull(6) ? string.Empty : reader.GetString(6);
                var paid = IsPaidStatus(status);

                foreach (var requestKey in MatchSavedPaymentRequests(requestIndexes, employeeId, employeeFolder, firmName))
                    result[requestKey][monthKey] = (netSalary, paid);
            }

            return result;
        }

        public Dictionary<string, (decimal netSalary, bool paid)> GetSavedPaymentsForEmployee(
            string employeeFolder,
            string? employeeId,
            string firmName,
            string beforeMonthKey)
        {
            var requestKey = "single";
            var result = GetSavedPaymentsForAllRequests(
                beforeMonthKey,
                new[] { (requestKey, firmName, employeeFolder, employeeId) });

            return result.TryGetValue(requestKey, out var payments)
                ? payments
                : new Dictionary<string, (decimal netSalary, bool paid)>(StringComparer.OrdinalIgnoreCase);
        }

        public FirmFinanceRenameResult RenameFirmReferences(
            string oldName,
            string newName,
            string oldCompanyFolder,
            string newCompanyFolder)
        {
            if (string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName))
            {
                return new FirmFinanceRenameResult();
            }

            EnsureInitialized();
            using var connection = OpenConnection();
            using var transaction = BeginSalaryWrite(connection);

            using (var conflictCommand = connection.CreateCommand())
            {
                conflictCommand.Transaction = transaction;
                conflictCommand.CommandText = @"
SELECT old_row.full_name, old_row.source_year, old_row.source_month
FROM salary.salary_entries old_row
JOIN salary.salary_entries new_row
  ON new_row.source_year = old_row.source_year
 AND new_row.source_month = old_row.source_month
 AND lower(new_row.firm_name) = lower(@newName)
 AND lower(new_row.firm_name) <> lower(@oldName) -- only capital letters change: these are the same rows
 AND (
      (COALESCE(old_row.employee_id, '') <> ''
       AND lower(COALESCE(new_row.employee_id, '')) = lower(old_row.employee_id))
      OR lower(COALESCE(new_row.employee_folder, '')) =
         lower(CASE
           WHEN lower(COALESCE(old_row.employee_folder, '')) = lower(@oldFolder)
             OR (
                  length(COALESCE(old_row.employee_folder, '')) > length(@oldFolder)
                  AND lower(substr(COALESCE(old_row.employee_folder, ''), 1, length(@oldFolder))) = lower(@oldFolder)
                  AND substr(COALESCE(old_row.employee_folder, ''), length(@oldFolder) + 1, 1) = '\'
                )
           THEN @newFolder || substr(old_row.employee_folder, length(@oldFolder) + 1)
           ELSE old_row.employee_folder
         END)
     )
WHERE lower(old_row.firm_name) = lower(@oldName)
LIMIT 1;";
                AddFirmRenameParameters(
                    conflictCommand,
                    oldName,
                    newName,
                    oldCompanyFolder,
                    newCompanyFolder);
                using var reader = conflictCommand.ExecuteReader();
                if (reader.Read())
                {
                    throw new InvalidOperationException(
                        $"Перейменування зупинено: для {reader.GetString(0)} вже існує рядок під новою назвою за {reader.GetInt32(2):D2}.{reader.GetInt32(1):D4}.");
                }
            }

            int entriesRenamed;
            int pathsUpdated;
            using (var countCommand = connection.CreateCommand())
            {
                countCommand.Transaction = transaction;
                countCommand.CommandText = @"
SELECT
  (SELECT COUNT(*)
   FROM salary.salary_entries
   WHERE lower(firm_name) = lower(@oldName)),
  (SELECT COUNT(*)
   FROM salary.salary_entries
   WHERE lower(COALESCE(employee_folder, '')) = lower(@oldFolder)
      OR (
           length(COALESCE(employee_folder, '')) > length(@oldFolder)
           AND lower(substr(COALESCE(employee_folder, ''), 1, length(@oldFolder))) = lower(@oldFolder)
           AND substr(COALESCE(employee_folder, ''), length(@oldFolder) + 1, 1) = '\'
         ));";
                AddFirmRenameParameters(
                    countCommand,
                    oldName,
                    newName,
                    oldCompanyFolder,
                    newCompanyFolder);
                using var reader = countCommand.ExecuteReader();
                reader.Read();
                entriesRenamed = Convert.ToInt32(reader.GetInt64(0), CultureInfo.InvariantCulture);
                pathsUpdated = Convert.ToInt32(reader.GetInt64(1), CultureInfo.InvariantCulture);
            }

            using (var updateEntries = connection.CreateCommand())
            {
                updateEntries.Transaction = transaction;
                updateEntries.CommandText = @"
UPDATE salary.salary_entries
SET firm_name = @newName
WHERE lower(firm_name) = lower(@oldName);";
                AddFirmRenameParameters(
                    updateEntries,
                    oldName,
                    newName,
                    oldCompanyFolder,
                    newCompanyFolder);
                updateEntries.ExecuteNonQuery();
            }

            using (var updatePaths = connection.CreateCommand())
            {
                updatePaths.Transaction = transaction;
                // See the comment on RepairEmployeeFolderPrefixes below: this is an exact
                // prefix + path-separator-boundary match, not a LIKE wildcard match. Folder
                // names routinely contain '_' (space -> underscore) and Postgres additionally
                // treats '\' as its LIKE escape character by default, so a naive
                // "LIKE @oldFolder || '%'" both over-matches unrelated folders (via '_'
                // wildcards) and under-matches real Windows paths (via '\' escaping).
                updatePaths.CommandText = @"
UPDATE salary.salary_entries
SET employee_folder = @newFolder || substr(employee_folder, length(@oldFolder) + 1)
WHERE lower(COALESCE(employee_folder, '')) = lower(@oldFolder)
   OR (
        length(COALESCE(employee_folder, '')) > length(@oldFolder)
        AND lower(substr(COALESCE(employee_folder, ''), 1, length(@oldFolder))) = lower(@oldFolder)
        AND substr(COALESCE(employee_folder, ''), length(@oldFolder) + 1, 1) = '\'
      );";
                AddFirmRenameParameters(
                    updatePaths,
                    oldName,
                    newName,
                    oldCompanyFolder,
                    newCompanyFolder);
                updatePaths.ExecuteNonQuery();
            }

            int expensesRenamed;
            using (var updateExpenses = connection.CreateCommand())
            {
                updateExpenses.Transaction = transaction;
                updateExpenses.CommandText = @"
UPDATE salary.salary_expenses
SET firm_name = @newName
WHERE lower(firm_name) = lower(@oldName);";
                AddFirmRenameParameters(
                    updateExpenses,
                    oldName,
                    newName,
                    oldCompanyFolder,
                    newCompanyFolder);
                expensesRenamed = updateExpenses.ExecuteNonQuery();
            }

            transaction.Commit();
            return new FirmFinanceRenameResult
            {
                EntriesRenamed = entriesRenamed,
                EntryPathsUpdated = pathsUpdated,
                ExpensesRenamed = expensesRenamed
            };
        }

        public IReadOnlyList<string> DiscoverFirmNamesForCompanyFolder(string companyFolder)
        {
            if (string.IsNullOrWhiteSpace(companyFolder))
                return Array.Empty<string>();

            return DiscoverFirmNamesForCompanyFolderPrefixes(new[] { companyFolder });
        }

        public IReadOnlyList<string> DiscoverFirmNamesForCompanyFolderPrefixes(IReadOnlyCollection<string> companyFolderPrefixes)
        {
            if (companyFolderPrefixes == null || companyFolderPrefixes.Count == 0)
                return Array.Empty<string>();

            var normalizedPrefixes = companyFolderPrefixes
                .Where(prefix => !string.IsNullOrWhiteSpace(prefix))
                .Select(prefix => ServerWorkspace.ToStored(prefix.TrimEnd('\\', '/')))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (normalizedPrefixes.Count == 0)
                return Array.Empty<string>();

            EnsureInitialized();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT firm_name, employee_folder
FROM salary.salary_entries;";

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var firmName = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                var employeeFolder = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                if (string.IsNullOrWhiteSpace(firmName))
                    continue;

                if (PostgresEmployeeFolderBelongsToCompanyPrefixes(employeeFolder, normalizedPrefixes))
                    names.Add(firmName);
            }

            return names.ToList();
        }

        private static bool PostgresEmployeeFolderBelongsToCompanyPrefixes(
            string employeeFolder,
            IReadOnlyCollection<string> normalizedCompanyFolderPrefixes)
        {
            if (string.IsNullOrWhiteSpace(employeeFolder) || normalizedCompanyFolderPrefixes.Count == 0)
                return false;

            var normalizedEmployeeFolder = employeeFolder.Replace('/', '\\').TrimEnd('\\');
            foreach (var prefix in normalizedCompanyFolderPrefixes)
            {
                if (normalizedEmployeeFolder.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(normalizedEmployeeFolder, prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            var companyFolder = SalaryDbService.TryExtractCompanyFolderFromEmployeePath(employeeFolder);
            if (string.IsNullOrWhiteSpace(companyFolder))
                return false;

            var normalizedCompanyFolder = companyFolder.Replace('/', '\\').TrimEnd('\\');
            return normalizedCompanyFolderPrefixes.Any(prefix =>
                string.Equals(normalizedCompanyFolder, prefix, StringComparison.OrdinalIgnoreCase));
        }

        public IReadOnlyList<string> DiscoverAllDistinctFirmNames()
        {
            EnsureInitialized();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT DISTINCT firm_name FROM salary.salary_entries;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0))
                {
                    var name = reader.GetString(0);
                    if (!string.IsNullOrWhiteSpace(name))
                        names.Add(name);
                }
            }

            return names.ToList();
        }

        public int RepairEmployeeFolderPrefixes(string oldCompanyFolder, string newCompanyFolder)
        {
            if (string.IsNullOrWhiteSpace(oldCompanyFolder)
                || string.IsNullOrWhiteSpace(newCompanyFolder)
                || string.Equals(oldCompanyFolder, newCompanyFolder, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            EnsureInitialized();
            using var connection = OpenConnection();
            using var transaction = BeginSalaryWrite(connection);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            // Exact prefix + path-separator-boundary match (not LIKE) - see the comment in
            // RenameFirmReferences above for why a LIKE-based match here is unsafe.
            command.CommandText = @"
UPDATE salary.salary_entries
SET employee_folder = @newFolder || substr(employee_folder, length(@oldFolder) + 1)
WHERE lower(COALESCE(employee_folder, '')) = lower(@oldFolder)
   OR (
        length(COALESCE(employee_folder, '')) > length(@oldFolder)
        AND lower(substr(COALESCE(employee_folder, ''), 1, length(@oldFolder))) = lower(@oldFolder)
        AND substr(COALESCE(employee_folder, ''), length(@oldFolder) + 1, 1) = '\'
      );";
            command.Parameters.AddWithValue("oldFolder", ServerWorkspace.ToStored(oldCompanyFolder.TrimEnd('\\', '/')));
            command.Parameters.AddWithValue("newFolder", ServerWorkspace.ToStored(newCompanyFolder.TrimEnd('\\', '/')));
            var updated = command.ExecuteNonQuery();
            transaction.Commit();
            return updated;
        }

        private static void AddFirmRenameParameters(
            NpgsqlCommand command,
            string oldName,
            string newName,
            string oldCompanyFolder,
            string newCompanyFolder)
        {
            command.Parameters.AddWithValue("oldName", oldName);
            command.Parameters.AddWithValue("newName", newName);
            command.Parameters.AddWithValue("oldFolder", ServerWorkspace.ToStored(oldCompanyFolder));
            command.Parameters.AddWithValue("newFolder", ServerWorkspace.ToStored(newCompanyFolder));
        }

        private void EnsureInitialized()
        {
            if (_isInitialized || ServerWorkspace.IsActive)
                return;

            lock (_initLock)
            {
                if (_isInitialized)
                    return;

                using var connection = OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = @"
CREATE SCHEMA IF NOT EXISTS salary;

CREATE TABLE IF NOT EXISTS salary.salary_entries (
    source_year INTEGER NOT NULL,
    source_month INTEGER NOT NULL,
    source_db_path TEXT NOT NULL,
    id INTEGER NOT NULL,
    firm_name TEXT NOT NULL,
    year INTEGER NOT NULL,
    month INTEGER NOT NULL,
    employee_id TEXT,
    employee_folder TEXT,
    full_name TEXT,
    hours_worked TEXT NOT NULL DEFAULT '0',
    hourly_rate TEXT NOT NULL DEFAULT '0',
    advance TEXT NOT NULL DEFAULT '0',
    saved_net_salary TEXT NOT NULL DEFAULT '0',
    status TEXT NOT NULL DEFAULT 'pending',
    note TEXT DEFAULT '',
    color_tag TEXT DEFAULT '',
    custom_values TEXT DEFAULT '{}',
    updated_at TEXT,
    PRIMARY KEY (source_year, source_month, id)
);

CREATE TABLE IF NOT EXISTS salary.salary_expenses (
    source_year INTEGER NOT NULL,
    source_month INTEGER NOT NULL,
    source_db_path TEXT NOT NULL,
    id TEXT NOT NULL,
    firm_name TEXT NOT NULL,
    year INTEGER NOT NULL,
    month INTEGER NOT NULL,
    name TEXT DEFAULT '',
    amount TEXT NOT NULL DEFAULT '0',
    PRIMARY KEY (source_year, source_month, id)
);

CREATE INDEX IF NOT EXISTS idx_pg_salary_entries_firm ON salary.salary_entries(source_year, source_month, firm_name);
CREATE INDEX IF NOT EXISTS idx_pg_salary_entries_employee_id ON salary.salary_entries(employee_id);
CREATE INDEX IF NOT EXISTS idx_pg_salary_expenses_firm ON salary.salary_expenses(source_year, source_month, firm_name);";
                command.ExecuteNonQuery();
                _isInitialized = true;
            }
        }

        /// <param name="firmName">Null: all firms.</param>
        private static void DeleteEntryRows(NpgsqlConnection connection, NpgsqlTransaction transaction, int year, int month, string? firmName)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM salary.salary_entries WHERE source_year = @year AND source_month = @month"
                + (firmName == null ? ";" : " AND lower(firm_name) = lower(@firmName);");
            command.Parameters.AddWithValue("year", year);
            command.Parameters.AddWithValue("month", month);
            if (firmName != null)
                command.Parameters.AddWithValue("firmName", firmName);
            command.ExecuteNonQuery();
        }

        private static void DeleteSalaryEntry(NpgsqlConnection connection, NpgsqlTransaction transaction, int year, int month, SalaryEntry entry)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
DELETE FROM salary.salary_entries
WHERE source_year = @year
  AND source_month = @month
  AND lower(firm_name) = lower(@firmName)
  AND (
        (@employeeId <> '' AND COALESCE(employee_id, '') <> '' AND lower(employee_id) = lower(@employeeId))
        OR lower(COALESCE(employee_folder, '')) = lower(@employeeFolder)
      );";
            command.Parameters.AddWithValue("year", year);
            command.Parameters.AddWithValue("month", month);
            command.Parameters.AddWithValue("firmName", entry.FirmName ?? string.Empty);
            command.Parameters.AddWithValue("employeeId", entry.EmployeeId ?? string.Empty);
            command.Parameters.AddWithValue("employeeFolder", ServerWorkspace.ToStored(entry.EmployeeFolder));
            command.ExecuteNonQuery();
        }

        private static int GetNextRowId(NpgsqlConnection connection, NpgsqlTransaction transaction, int year, int month)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
SELECT COALESCE(MAX(id), 0) + 1
FROM salary.salary_entries
WHERE source_year = @year AND source_month = @month;";
            command.Parameters.AddWithValue("year", year);
            command.Parameters.AddWithValue("month", month);
            var result = command.ExecuteScalar();
            return Convert.ToInt32(result, CultureInfo.InvariantCulture);
        }

        private static void InsertSalaryEntry(NpgsqlConnection connection, NpgsqlTransaction transaction, int year, int month, int rowId, SalaryEntry entry)
        {
            var updatedAt = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
INSERT INTO salary.salary_entries (
    source_year, source_month, source_db_path, id, firm_name, year, month, employee_id, employee_folder, full_name,
    hours_worked, hourly_rate, advance, saved_net_salary, status, note, color_tag, custom_values, updated_at
) VALUES (
    @sourceYear, @sourceMonth, @sourceDbPath, @id, @firmName, @year, @month, @employeeId, @employeeFolder, @fullName,
    @hoursWorked, @hourlyRate, @advance, @savedNetSalary, @status, @note, @colorTag, @customValues, @updatedAt
);";
            command.Parameters.AddWithValue("sourceYear", year);
            command.Parameters.AddWithValue("sourceMonth", month);
            command.Parameters.AddWithValue("sourceDbPath", BuildSourcePath(year, month));
            command.Parameters.AddWithValue("id", rowId);
            command.Parameters.AddWithValue("firmName", entry.FirmName ?? string.Empty);
            command.Parameters.AddWithValue("year", year);
            command.Parameters.AddWithValue("month", month);
            command.Parameters.AddWithValue("employeeId", entry.EmployeeId ?? string.Empty);
            command.Parameters.AddWithValue("employeeFolder", ServerWorkspace.ToStored(entry.EmployeeFolder));
            command.Parameters.AddWithValue("fullName", entry.FullName ?? string.Empty);
            command.Parameters.AddWithValue("hoursWorked", ToInvariant(entry.HoursWorked));
            command.Parameters.AddWithValue("hourlyRate", ToInvariant(entry.HourlyRate));
            command.Parameters.AddWithValue("advance", ToInvariant(entry.Advance));
            command.Parameters.AddWithValue("savedNetSalary", ToInvariant(entry.SavedNetSalary));
            command.Parameters.AddWithValue("status", entry.Status ?? string.Empty);
            command.Parameters.AddWithValue("note", entry.Note ?? string.Empty);
            command.Parameters.AddWithValue("colorTag", entry.ColorTag ?? string.Empty);
            command.Parameters.AddWithValue("customValues", JsonSerializer.Serialize(entry.GetPersistedCustomValues()));
            command.Parameters.AddWithValue("updatedAt", updatedAt);
            command.ExecuteNonQuery();
            entry.UpdatedAt = updatedAt;
        }

        private static void EnsureSalaryEntryNotStale(NpgsqlConnection connection, NpgsqlTransaction transaction, int year, int month, SalaryEntry entry)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
SELECT updated_at
FROM salary.salary_entries
WHERE source_year = @year
  AND source_month = @month
  AND lower(firm_name) = lower(@firmName)
  AND (
        (@employeeId <> '' AND COALESCE(employee_id, '') <> '' AND lower(employee_id) = lower(@employeeId))
        OR lower(COALESCE(employee_folder, '')) = lower(@employeeFolder)
      )
ORDER BY COALESCE(updated_at, '') DESC, id DESC
LIMIT 1;";
            command.Parameters.AddWithValue("year", year);
            command.Parameters.AddWithValue("month", month);
            command.Parameters.AddWithValue("firmName", entry.FirmName ?? string.Empty);
            command.Parameters.AddWithValue("employeeId", entry.EmployeeId ?? string.Empty);
            command.Parameters.AddWithValue("employeeFolder", ServerWorkspace.ToStored(entry.EmployeeFolder));
            var currentUpdatedAt = command.ExecuteScalar() as string ?? string.Empty;
            if (string.IsNullOrWhiteSpace(currentUpdatedAt)
                || string.Equals(currentUpdatedAt, entry.UpdatedAt ?? string.Empty, StringComparison.Ordinal))
            {
                return;
            }

            throw new InvalidOperationException(
                $"Зарплату працівника {entry.FullName} вже змінено на іншому ПК. Оновіть рядок перед збереженням.");
        }

        /// <summary>Every saved row must be among the new ones, in the version that was loaded.</summary>
        private static void EnsureMonthNotStale(NpgsqlConnection connection, NpgsqlTransaction transaction, int year, int month, string? firmName, IReadOnlyList<SalaryEntry> entries)
        {
            var saved = new List<(string Firm, string Id, string Folder, string UpdatedAt)>();
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = @"
SELECT firm_name, COALESCE(employee_id, ''), COALESCE(employee_folder, ''), COALESCE(updated_at, '')
FROM salary.salary_entries
WHERE source_year = @year AND source_month = @month
ORDER BY COALESCE(updated_at, '') DESC, id DESC;";
                command.Parameters.AddWithValue("year", year);
                command.Parameters.AddWithValue("month", month);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    saved.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            }

            var isSame = StringComparer.OrdinalIgnoreCase;
            var byFirm = entries
                .Select(entry => (Entry: entry, Folder: ServerWorkspace.ToStored(entry.EmployeeFolder)))
                .ToLookup(item => item.Entry.FirmName ?? string.Empty, isSame);
            var seen = new HashSet<SalaryEntry>(ReferenceEqualityComparer.Instance);
            foreach (var row in saved.Where(row => firmName == null || isSame.Equals(row.Firm, firmName)))
            {
                var entry = byFirm[row.Firm].FirstOrDefault(item =>
                    (row.Id.Length > 0 && isSame.Equals(row.Id, item.Entry.EmployeeId)) || isSame.Equals(row.Folder, item.Folder)).Entry;
                // The first row of a person is the newest one; an older double does not matter.
                if (entry != null && (!seen.Add(entry) || row.UpdatedAt.Length == 0 || row.UpdatedAt == (entry.UpdatedAt ?? string.Empty)))
                    continue;
                throw new InvalidOperationException(
                    $"Зарплати за {month:D2}.{year:D4} вже змінено на іншому ПК. Відкрийте цей місяць ще раз перед збереженням.");
            }
        }

        private static void InsertSalaryExpense(NpgsqlConnection connection, NpgsqlTransaction transaction, int year, int month, FirmExpense expense, bool keepExisting = false)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
INSERT INTO salary.salary_expenses (
    source_year, source_month, source_db_path, id, firm_name, year, month, name, amount
) VALUES (
    @sourceYear, @sourceMonth, @sourceDbPath, @id, @firmName, @year, @month, @name, @amount
)
ON CONFLICT(source_year, source_month, id) DO UPDATE SET
    firm_name = EXCLUDED.firm_name,
    year = EXCLUDED.year,
    month = EXCLUDED.month,
    name = EXCLUDED.name,
    amount = EXCLUDED.amount
WHERE NOT @keepExisting;";
            command.Parameters.AddWithValue("keepExisting", keepExisting);
            command.Parameters.AddWithValue("sourceYear", year);
            command.Parameters.AddWithValue("sourceMonth", month);
            command.Parameters.AddWithValue("sourceDbPath", BuildSourcePath(year, month));
            command.Parameters.AddWithValue("id", string.IsNullOrWhiteSpace(expense.Id) ? Guid.NewGuid().ToString() : expense.Id);
            command.Parameters.AddWithValue("firmName", expense.FirmName ?? string.Empty);
            command.Parameters.AddWithValue("year", year);
            command.Parameters.AddWithValue("month", month);
            command.Parameters.AddWithValue("name", expense.Name ?? string.Empty);
            command.Parameters.AddWithValue("amount", ToInvariant(expense.Amount));
            command.ExecuteNonQuery();
        }

        private static SalaryEntry ReadSalaryEntry(NpgsqlDataReader reader)
        {
            var customValuesJson = reader.IsDBNull(11) ? "{}" : reader.GetString(11);
            var customValues = JsonSerializer.Deserialize<Dictionary<string, decimal>>(customValuesJson)
                               ?? new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

            return new SalaryEntry
            {
                EmployeeId = reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                EmployeeFolder = reader.IsDBNull(1) ? string.Empty : ServerWorkspace.FromStored(reader.GetString(1)),
                FullName = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                FirmName = reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                HoursWorked = reader.IsDBNull(4) ? 0m : ParseDecimal(reader.GetString(4)),
                HourlyRate = reader.IsDBNull(5) ? 0m : ParseDecimal(reader.GetString(5)),
                Advance = reader.IsDBNull(6) ? 0m : ParseDecimal(reader.GetString(6)),
                SavedNetSalary = reader.IsDBNull(7) ? 0m : ParseDecimal(reader.GetString(7)),
                Status = reader.IsDBNull(8) ? string.Empty : reader.GetString(8),
                Note = reader.IsDBNull(9) ? string.Empty : reader.GetString(9),
                ColorTag = reader.IsDBNull(10) ? string.Empty : reader.GetString(10),
                CustomValues = customValues,
                UpdatedAt = reader.IsDBNull(12) ? string.Empty : reader.GetString(12)
            };
        }

        private static FirmExpense ReadFirmExpense(NpgsqlDataReader reader)
        {
            var expense = new FirmExpense
            {
                Id = reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                FirmName = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                Year = reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                Month = reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                Name = reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                Amount = reader.IsDBNull(5) ? 0m : ParseDecimal(reader.GetString(5))
            };
            expense.Stored = (expense.Name, expense.Amount);
            return expense;
        }

        private NpgsqlConnection OpenConnection()
            => PostgresConnectionFactory.OpenConnection(_settingsService);

        private static string BuildSourcePath(int year, int month) => $"postgres://salary/{year:D4}-{month:D2}";

        private static string NormalizeEmployeePath(string? path)
            => (path ?? string.Empty).Replace('/', '\\').Trim().TrimEnd('\\');

        private static string ToInvariant(decimal value) => value.ToString(CultureInfo.InvariantCulture);

        private sealed class SavedPaymentRequestIndexes
        {
            public Dictionary<string, List<string>> ByEmployeeId { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, List<string>> ByEmployeeFolder { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> FirmByRequest { get; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private static SavedPaymentRequestIndexes BuildSavedPaymentRequestIndexes(
            IReadOnlyList<(string requestKey, string firmName, string employeeFolder, string? employeeId)> requests)
        {
            var indexes = new SavedPaymentRequestIndexes();
            foreach (var request in requests)
            {
                indexes.FirmByRequest[request.requestKey] = request.firmName ?? string.Empty;

                if (!string.IsNullOrWhiteSpace(request.employeeId))
                    AddIndex(indexes.ByEmployeeId, request.employeeId, request.requestKey);

                AddIndex(indexes.ByEmployeeFolder, request.employeeFolder, request.requestKey);
            }

            return indexes;
        }

        private static IEnumerable<string> MatchSavedPaymentRequests(
            SavedPaymentRequestIndexes indexes,
            string employeeId,
            string employeeFolder,
            string firmName)
        {
            var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(employeeId)
                && indexes.ByEmployeeId.TryGetValue(employeeId, out var byId))
            {
                foreach (var requestKey in byId)
                    matched.Add(requestKey);
            }

            if (indexes.ByEmployeeFolder.TryGetValue(employeeFolder ?? string.Empty, out var byFolder))
            {
                foreach (var requestKey in byFolder)
                    matched.Add(requestKey);
            }

            foreach (var requestKey in matched)
            {
                if (indexes.FirmByRequest.TryGetValue(requestKey, out var requestFirm)
                    && string.Equals(requestFirm, firmName, StringComparison.OrdinalIgnoreCase))
                {
                    yield return requestKey;
                }
            }
        }

        private static void AddIndex(Dictionary<string, List<string>> index, string? key, string requestKey)
        {
            key ??= string.Empty;
            if (!index.TryGetValue(key, out var list))
            {
                list = new List<string>();
                index[key] = list;
            }

            list.Add(requestKey);
        }

        private static bool IsPaidStatus(string status)
            => string.Equals(status, "paid", StringComparison.OrdinalIgnoreCase)
               || string.Equals(status, "оплачено", StringComparison.OrdinalIgnoreCase);

        private static decimal ParseDecimal(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return 0m;

            if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
                return parsed;

            LoggingService.LogWarning("PostgresFinanceMonthPaymentsStorage.ParseDecimal", $"Failed to parse decimal value '{value}'. Using 0.");
            return 0m;
        }
    }
}
