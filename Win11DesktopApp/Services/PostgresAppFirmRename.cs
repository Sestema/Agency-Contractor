using System;
using System.Collections.Generic;
using System.IO;
using Npgsql;

namespace Win11DesktopApp.Services
{
    /// <summary>
    /// Renames firm references in Postgres app.* tables that LocalDbService.RenameCurrentFirmReferences
    /// updates in SQLite mode (advances, accommodations, custom fields, salary reports, folder paths).
    /// </summary>
    internal static class PostgresAppFirmRename
    {
        public static int Rename(
            AppSettingsService settingsService,
            FolderService folderService,
            string oldName,
            string newName,
            string oldCompanyFolder,
            string newCompanyFolder)
        {
            if (settingsService == null)
                throw new ArgumentNullException(nameof(settingsService));
            if (folderService == null)
                throw new ArgumentNullException(nameof(folderService));
            if (string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName))
                return 0;

            var oldAbsolute = NormalizeFolder(oldCompanyFolder);
            var newAbsolute = NormalizeFolder(newCompanyFolder);
            var oldRelative = ToPortablePath(folderService, oldCompanyFolder);
            var newRelative = ToPortablePath(folderService, newCompanyFolder);

            using var connection = PostgresConnectionFactory.OpenConnection(settingsService);
            using var transaction = connection.BeginTransaction();

            if (!ServerWorkspace.IsActive) // the server makes its tables itself and lets the program change only the rows
                EnsureAppSchema(connection, transaction);

            var updated = 0;
            updated += RenameTextColumn(connection, transaction, "app.custom_salary_fields", "firm_name", oldName, newName);
            updated += RenameTextColumn(connection, transaction, "app.advances", "company_id", oldName, newName);
            updated += RenameTextColumn(connection, transaction, "app.accommodations", "company_id", oldName, newName);
            foreach (var table in new[] { "app.salary_history", "app.activity_log", "app.archive_log", "app.employee_history" })
                updated += RenameTextColumn(connection, transaction, table, "firm_name", oldName, newName);
            updated += RenameSalaryReports(connection, transaction, oldName, newName);

            foreach (var table in new[]
                     {
                         "app.salary_history",
                         "app.advances",
                         "app.activity_log",
                         "app.archive_log",
                         "app.employee_history",
                         "app.accommodations"
                     })
            {
                updated += RenamePathColumn(
                    connection,
                    transaction,
                    table,
                    "employee_folder",
                    oldAbsolute,
                    newAbsolute,
                    oldRelative,
                    newRelative);
            }

            transaction.Commit();
            LoggingService.LogInfo(
                "PostgresAppFirmRename",
                $"Renamed firm app references '{oldName}' -> '{newName}'. rows={updated}.");
            return updated;
        }

        private static void EnsureAppSchema(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "CREATE SCHEMA IF NOT EXISTS app;";
            command.ExecuteNonQuery();
        }

        private static int RenameSalaryReports(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            string oldName,
            string newName)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            const string condition = "lower(company_id) = lower(@oldName) OR lower(COALESCE(company_name, '')) = lower(@oldName)";
            command.CommandText = $@"
UPDATE app.salary_reports
SET company_id = @newName,
    company_name = @newName
WHERE ({condition})";
            command.Parameters.AddWithValue("oldName", oldName);
            command.Parameters.AddWithValue("newName", newName);
            return Update(command, "app.salary_reports", condition);
        }

        private static int RenameTextColumn(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            string table,
            string column,
            string oldValue,
            string newValue)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            var condition = $"lower({column}) = lower(@oldValue)";
            command.CommandText = $@"
UPDATE {table}
SET {column} = @newValue
WHERE ({condition})";
            command.Parameters.AddWithValue("oldValue", oldValue);
            command.Parameters.AddWithValue("newValue", newValue);
            return Update(command, table, condition);
        }

        private static int RenamePathColumn(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            string table,
            string column,
            string oldAbsolute,
            string newAbsolute,
            string oldRelative,
            string newRelative)
        {
            if (string.IsNullOrWhiteSpace(oldAbsolute) && string.IsNullOrWhiteSpace(oldRelative))
                return 0;

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            // Same boundary-safe prefix remap as LocalDbService / salary rename (no LIKE).
            var condition = $@"lower(replace(COALESCE({column}, ''), '/', '\')) = lower(@oldAbsolute)
   OR (
        length(replace(COALESCE({column}, ''), '/', '\')) > length(@oldAbsolute)
        AND lower(substr(replace(COALESCE({column}, ''), '/', '\'), 1, length(@oldAbsolute))) = lower(@oldAbsolute)
        AND substr(replace(COALESCE({column}, ''), '/', '\'), length(@oldAbsolute) + 1, 1) = '\'
      )
   OR lower(replace(COALESCE({column}, ''), '/', '\')) = lower(@oldRelative)
   OR (
        length(replace(COALESCE({column}, ''), '/', '\')) > length(@oldRelative)
        AND lower(substr(replace(COALESCE({column}, ''), '/', '\'), 1, length(@oldRelative))) = lower(@oldRelative)
        AND substr(replace(COALESCE({column}, ''), '/', '\'), length(@oldRelative) + 1, 1) = '\'
      )";
            command.CommandText = $@"
UPDATE {table}
SET {column} = CASE
    WHEN lower(replace(COALESCE({column}, ''), '/', '\')) = lower(@oldAbsolute)
      OR (
           length(replace(COALESCE({column}, ''), '/', '\')) > length(@oldAbsolute)
           AND lower(substr(replace(COALESCE({column}, ''), '/', '\'), 1, length(@oldAbsolute))) = lower(@oldAbsolute)
           AND substr(replace(COALESCE({column}, ''), '/', '\'), length(@oldAbsolute) + 1, 1) = '\'
         )
    THEN @newAbsolute || substr(replace(COALESCE({column}, ''), '/', '\'), length(@oldAbsolute) + 1)
    WHEN lower(replace(COALESCE({column}, ''), '/', '\')) = lower(@oldRelative)
      OR (
           length(replace(COALESCE({column}, ''), '/', '\')) > length(@oldRelative)
           AND lower(substr(replace(COALESCE({column}, ''), '/', '\'), 1, length(@oldRelative))) = lower(@oldRelative)
           AND substr(replace(COALESCE({column}, ''), '/', '\'), length(@oldRelative) + 1, 1) = '\'
         )
    THEN @newRelative || substr(replace(COALESCE({column}, ''), '/', '\'), length(@oldRelative) + 1)
    ELSE {column}
END
WHERE ({condition})";
            command.Parameters.AddWithValue("oldAbsolute", oldAbsolute ?? string.Empty);
            command.Parameters.AddWithValue("newAbsolute", newAbsolute ?? string.Empty);
            command.Parameters.AddWithValue("oldRelative", oldRelative ?? string.Empty);
            command.Parameters.AddWithValue("newRelative", newRelative ?? string.Empty);
            return Update(command, table, condition);
        }

        /// <summary>
        /// Changes the rows. A row that is already there under the new name stays as it is, like in the folder mode,
        /// and does not stop the others. After an error PostgreSQL goes on only from a savepoint.
        /// </summary>
        private static int Update(NpgsqlCommand command, string table, string condition)
        {
            var transaction = command.Transaction!;
            transaction.Save("rename");
            try
            {
                return command.ExecuteNonQuery();
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedColumn)
            {
                transaction.Rollback("rename");
                return 0;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                transaction.Rollback("rename");
            }

            var update = command.CommandText;
            command.CommandText = $"SELECT ctid::text FROM {table} WHERE ({condition})";
            var rows = new List<string>();
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                    rows.Add(reader.GetString(0));

            command.CommandText = update + " AND ctid = @row::tid";
            var place = command.Parameters.Add("row", NpgsqlTypes.NpgsqlDbType.Text);
            var updated = 0;
            foreach (var row in rows)
            {
                place.Value = row;
                transaction.Save("rename");
                try
                {
                    updated += command.ExecuteNonQuery();
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
                {
                    transaction.Rollback("rename");
                }
            }
            LoggingService.LogWarning("PostgresAppFirmRename", $"{table}: {rows.Count - updated} row(s) are already there under the new name.");
            return updated;
        }

        private static string NormalizeFolder(string folder)
            => string.IsNullOrWhiteSpace(folder)
                ? string.Empty
                : folder.Replace('/', '\\').TrimEnd('\\');

        private static string ToPortablePath(FolderService folderService, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            try
            {
                var root = folderService.RootPath;
                if (string.IsNullOrWhiteSpace(root))
                    return NormalizeFolder(path);

                var full = Path.GetFullPath(path);
                var rootFull = Path.GetFullPath(root);
                if (full.StartsWith(rootFull.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase)
                    || string.Equals(full, rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    return NormalizeFolder(Path.GetRelativePath(rootFull, full));
                }

                return NormalizeFolder(full);
            }
            catch
            {
                return NormalizeFolder(path);
            }
        }
    }
}
