using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading.Tasks;
using Npgsql;

namespace Win11DesktopApp.Services
{
    /// <summary>
    /// What belongs to the finance of a folder of the server and not to one PC: everybody sees the same, also on the phone.
    /// A folder of this PC keeps it in the settings of the program, as before.
    /// </summary>
    public sealed record ServerFinanceSettings(string Currency, bool ExactHours)
    {
        private const string CurrencyName = "currency", HoursName = "exact_hours";

        /// <summary>Null when the server is older and does not keep them.</summary>
        public static ServerFinanceSettings? Read(DbConnection connection, DbTransaction? transaction = null) =>
            ReadAll(connection, transaction) is { } all ? new(all.GetValueOrDefault(CurrencyName, "CZK"), all.GetValueOrDefault(HoursName) == "true") : null;

        internal static ServerFinanceSettings? Read(AppSettingsService settings)
        {
            using var connection = PostgresConnectionFactory.OpenConnection(settings);
            return Read(connection);
        }

        internal void Keep(AppSettingsService.AppSettings settings)
        {
            settings.SalaryDisplayCurrency = DisplayCurrency.Normalize(Currency);
            settings.SalaryHoursCustomPrecision = ExactHours;
        }

        /// <summary>
        /// Right after the sign-in: a card can be opened before the finance. Never stops the start:
        /// without an answer the last known ones stay.
        /// </summary>
        internal static async Task KeepFromServerAsync(AppSettingsService.AppSettings settings, Func<ServerFinanceSettings?> read, TimeSpan most)
        {
            try
            {
                if (await Task.Run(read).WaitAsync(most) is { } server)
                    server.Keep(settings);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("ServerFinanceSettings.KeepFromServer", ex.Message);
            }
        }

        internal void Save(AppSettingsService settings)
        {
            using var connection = PostgresConnectionFactory.OpenConnection(settings);
            Write(connection, null, onlyMissing: false);
        }

        /// <summary>After a transfer: what was already chosen on the server stays.</summary>
        internal void SaveMissing(DbConnection connection, DbTransaction? transaction)
        {
            if (ReadAll(connection, transaction) != null)
                Write(connection, transaction, onlyMissing: true);
        }

        private void Write(DbConnection connection, DbTransaction? transaction, bool onlyMissing)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO app.finance_settings (name, value) VALUES (@currencyName, @currency), (@hoursName, @hours) ON CONFLICT (name) DO "
                + (onlyMissing ? "NOTHING" : "UPDATE SET value = excluded.value");
            foreach (var (name, value) in new[] { ("currencyName", CurrencyName), ("currency", Currency), ("hoursName", HoursName), ("hours", ExactHours ? "true" : "false") })
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }
            command.ExecuteNonQuery();
        }

        private static Dictionary<string, string>? ReadAll(DbConnection connection, DbTransaction? transaction)
        {
            if (connection is not NpgsqlConnection)
                return null;
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT to_regclass('app.finance_settings') IS NOT NULL"; // an error would break the transaction
                if (command.ExecuteScalar() is not true)
                    return null;
            }
            using var select = connection.CreateCommand();
            select.Transaction = transaction;
            select.CommandText = "SELECT name, value FROM app.finance_settings";
            using var reader = select.ExecuteReader();
            var all = new Dictionary<string, string>();
            while (reader.Read())
                all[reader.GetString(0)] = reader.GetString(1);
            return all;
        }
    }
}
