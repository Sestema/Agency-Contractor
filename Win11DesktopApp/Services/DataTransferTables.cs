using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Win11DesktopApp.Services
{
    /// <summary>A row of any table: the names of the columns are the same in SQLite and in PostgreSQL.</summary>
    public sealed class TransferRow(Dictionary<string, object?> values, (int Year, int Month)? month)
    {
        public Dictionary<string, object?> Values { get; } = values;
        public (int Year, int Month)? Month { get; } = month;
        public string Text(string column) => TransferTable.Plain(column, Values.GetValueOrDefault(column)) ?? string.Empty;
    }

    internal enum TransferId { Text, Automatic, PerMonth }

    /// <summary>
    /// How the rows of a table are recognised on the other side. Numbers given by a database are different on both
    /// sides, so a row is known by its content.
    /// </summary>
    internal sealed record TransferTable(
        string Schema, string Name, TransferId Id, string ChangedColumn, Func<TransferRow, string> KeyOf, Func<TransferRow, string> LabelOf, params string[] Ignored)
    {
        public bool IsMonthly => Schema == "salary";
        public string Full => $"{Schema}.{Name}";
        /// <summary>These tables hold a whole path in a folder, and on the server only the part under the workspace.</summary>
        public bool HasWholePaths { get; init; }

        private const char Between = '\u001f';
        private static string Join(TransferRow row, params string[] columns) => string.Join(Between, columns.Select(row.Text));
        private static string Period(TransferRow row) => row.Month is { } m ? $"{m.Month:D2}.{m.Year}" : $"{row.Text("month").PadLeft(2, '0')}.{row.Text("year")}";
        private static string Label(params string[] parts) => string.Join(" · ", parts.Where(part => part.Length > 0));

        public static readonly TransferTable Firms = new("core", "app_database", TransferId.Text, "updated_at", _ => "1", _ => string.Empty);

        public static readonly TransferTable Index = new("app", "employee_index", TransferId.Text, "updated_at",
            row => row.Text("unique_id"), row => row.Text("full_name"), "updated_at", "source_json_utc");

        public static readonly TransferTable Statistics = new("app", "app_statistics", TransferId.Text, "updated_at_utc",
            row => row.Text("machine_key"), row => row.Text("machine_name"), "updated_at_utc");

        /// <summary>The tables whose rows are compared one by one.</summary>
        public static readonly IReadOnlyList<TransferTable> Records =
        [
            new("app", "activity_log", TransferId.Text, "timestamp", row => Join(row, "id"),
                row => Label(row.Text("employee_name"), row.Text("description"))) { HasWholePaths = true },
            new("app", "archive_log", TransferId.Automatic, "timestamp", row => Join(row, "operation_id", "timestamp", "employee_name"),
                row => Label(row.Text("employee_name"), row.Text("firm_name")), "id") { HasWholePaths = true },
            new("app", "employee_history", TransferId.Automatic, "timestamp", row => Join(row, "employee_id", "timestamp", "event_type", "field"),
                row => Label(row.Text("firm_name"), row.Text("action"), row.Text("field")), "id") { HasWholePaths = true },
            new("app", "salary_history", TransferId.Text, "paid_at",
                row => Join(row, "year", "month", "firm_name", row.Text("employee_id").Length > 0 ? "employee_id" : "employee_folder"),
                row => Label(row.Text("full_name"), Period(row), row.Text("firm_name")), "id"),
            new("app", "advances", TransferId.Text, "date", row => Join(row, "id"),
                row => Label(row.Text("employee_name"), row.Text("month"), row.Text("amount"))),
            new("app", "salary_reports", TransferId.Text, "updated_at", row => Join(row, "company_id", "year", "month"),
                row => Label(row.Text("company_name"), Period(row)), "id", "updated_at"),
            new("app", "custom_salary_fields", TransferId.Text, "", row => Join(row, "id"),
                row => Label(row.Text("name"), row.Text("firm_name"))),
            new("app", "accommodations", TransferId.Text, "", row => Join(row, "id"),
                row => Label(row.Text("employee_name"), Period(row))),
            new("salary", "salary_entries", TransferId.PerMonth, "updated_at",
                row => MonthKey(row) + Join(row, "firm_name", row.Text("employee_id").Length > 0 ? "employee_id" : "full_name"),
                row => Label(row.Text("full_name"), Period(row), row.Text("firm_name")),
                "id", "updated_at", "source_year", "source_month", "source_db_path") { HasWholePaths = true },
            new("salary", "salary_expenses", TransferId.Text, "", row => MonthKey(row) + Join(row, "id"),
                row => Label(row.Text("name"), Period(row), row.Text("firm_name")), "source_year", "source_month", "source_db_path"),
        ];

        private static string MonthKey(TransferRow row) => $"{row.Month!.Value.Year}-{row.Month.Value.Month:D2}{Between}";

        /// <summary>The value for comparing: "nothing" is written differently by both databases.</summary>
        internal static string? Plain(string column, object? value)
        {
            var text = value switch
            {
                null or DBNull => null,
                string s => s,
                Guid id => id.ToString("D"),
                long or int or short or byte => System.Convert.ToInt64(value, CultureInfo.InvariantCulture) is var number && number != 0
                    ? number.ToString(CultureInfo.InvariantCulture) : null,
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString(),
            };
            if (string.IsNullOrEmpty(text))
                return null;
            if (column is "tenant_id" or "actor_user_id" or "session_id")
                return Guid.TryParse(text, out var parsed) ? parsed.ToString("D") : null;
            // Every PC has the workspace in another place, so only the folder of the person itself is compared.
            return column == "employee_folder" ? text.TrimEnd('\\', '/').Split('\\', '/')[^1] : text;
        }

        public string HashOf(TransferRow row)
        {
            var text = new StringBuilder();
            foreach (var column in row.Values.Keys.Order(StringComparer.Ordinal))
                if (!Ignored.Contains(column) && column != "by_person" && Plain(column, row.Values[column]) is { } value)
                    text.Append(column).Append('=').Append(value).Append('\0');
            return Hash(text.ToString());
        }

        public static string Hash(string text) => System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 16);

        /// <summary>Gives every row its key. Rows with the same key are numbered in the order of their content.</summary>
        public void AddTo(IDictionary<string, TransferSide> side, IEnumerable<TransferRow> rows)
        {
            foreach (var group in rows.GroupBy(KeyOf, StringComparer.OrdinalIgnoreCase))
            {
                var number = 0;
                foreach (var (row, hash) in group.Select(row => (Row: row, Hash: HashOf(row))).OrderBy(pair => pair.Hash, StringComparer.Ordinal))
                    side[$"r:{Name}:{group.Key}{(number++ == 0 ? "" : "#" + number)}"] =
                        new TransferSide(TransferKind.Record, hash, LabelOf(row), Time(row.Text(ChangedColumn)), row);
            }
        }

        internal static DateTime? Time(string text) =>
            DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var time) ? time.UtcDateTime : null;
    }

    /// <summary>The firms are one JSON text in the database, but every firm is moved on its own.</summary>
    internal static class TransferFirms
    {
        public static JsonObject? Parse(IReadOnlyList<TransferRow> rows) =>
            rows.FirstOrDefault()?.Text("payload_json") is { Length: > 0 } json ? JsonNode.Parse(json) as JsonObject : null;

        public static void AddTo(IDictionary<string, TransferSide> side, JsonObject? database)
        {
            foreach (var firm in List(database))
                side["c:" + IdOf(firm)] = new TransferSide(TransferKind.Firm, TransferTable.Hash(Canonical(firm)),
                    firm["Name"]?.GetValue<string>() ?? string.Empty, TransferTable.Time(firm["LastModified"]?.ToString() ?? string.Empty), firm);
        }

        private static IEnumerable<JsonObject> List(JsonObject? database) =>
            (database?["Companies"] as JsonArray)?.OfType<JsonObject>().Where(firm => IdOf(firm).Length > 0) ?? [];

        private static string IdOf(JsonObject firm) => firm["Id"]?.ToString().ToLowerInvariant() ?? string.Empty;

        /// <summary>The database of the target with the chosen firms of the source.</summary>
        public static JsonObject Apply(JsonObject? target, JsonObject? source, IEnumerable<TransferItem> items)
        {
            if (target == null)
            {
                target = new JsonObject { ["Version"] = source?["Version"]?.DeepClone() ?? "2.0", ["Companies"] = new JsonArray(), ["Settings"] = source?["Settings"]?.DeepClone() ?? new JsonObject() };
                if (target["Settings"] is JsonObject settings && settings.ContainsKey("SelectedCompanyId"))
                    settings["SelectedCompanyId"] = string.Empty; // everybody has their own
            }
            if (target["Companies"] is not JsonArray list)
                target["Companies"] = list = [];

            foreach (var item in items)
            {
                var place = list.ToList().FindIndex(firm => firm is JsonObject known && "c:" + IdOf(known) == item.Key);
                if (item.Source?.Data is not JsonObject firm)
                {
                    if (place >= 0)
                        list.RemoveAt(place);
                }
                else if (place >= 0)
                    list[place] = firm.DeepClone();
                else
                    list.Add(firm.DeepClone());
            }
            return target;
        }

        // The order of the properties and empty values depend on the version of the program.
        private static string Canonical(JsonNode? node, bool isFirm = true) => node switch
        {
            JsonObject item => "{" + string.Concat(item.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Where(p => !isFirm || p.Key != "LastModified")
                .Select(p => (p.Key, Text: Canonical(p.Value, false))).Where(p => p.Text.Length > 0)
                .Select(p => JsonSerializer.Serialize(p.Key) + ":" + p.Text + ",")) + "}" is { Length: > 2 } text ? text : string.Empty,
            JsonArray { Count: > 0 } list => "[" + string.Join(",", list.Select(child => Canonical(child, false))) + "]",
            JsonValue value when value.ToJsonString() is var json && json != "\"\"" => json,
            _ => string.Empty,
        };
    }

    /// <summary>One open database, on the server or a file of the folder, inside one transaction.</summary>
    internal sealed class TransferDatabase(DbConnection connection, DbTransaction? transaction, bool isServer, string folder)
    {
        private const int BatchSize = 200;
        private readonly List<(string Sql, List<(string Name, object Value)> Parameters)> _waiting = [];

        private sealed record Column(string Name, Type Type, bool CanBeNull);

        private string NameOf(TransferTable table) => isServer ? table.Full : table.Name;

        public List<TransferRow> Read(TransferTable table, (int Year, int Month)? month = null)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT * FROM {NameOf(table)}";
            using var reader = command.ExecuteReader();
            var rows = new List<TransferRow>();
            while (reader.Read())
            {
                var values = new Dictionary<string, object?>(reader.FieldCount);
                for (var i = 0; i < reader.FieldCount; i++)
                    values[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(new TransferRow(values, table.IsMonthly && isServer
                    ? (System.Convert.ToInt32(values["source_year"], CultureInfo.InvariantCulture), System.Convert.ToInt32(values["source_month"], CultureInfo.InvariantCulture))
                    : month));
            }
            return rows;
        }

        private List<Column> Columns(TransferTable table)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT * FROM {NameOf(table)} WHERE 1 = 0";
            using var reader = command.ExecuteReader(CommandBehavior.KeyInfo);
            return [.. reader.GetSchemaTable()!.Rows.Cast<DataRow>().Select(row =>
                new Column((string)row["ColumnName"], (Type)row["DataType"], row["AllowDBNull"] is not false))];
        }

        /// <summary>
        /// Deletes first and adds last, so a person who has moved never meets their own old row.
        /// <paramref name="now"/>: the rows of the target as they are inside this transaction.
        /// </summary>
        public void Apply(TransferTable table, IReadOnlyList<TransferRow> now, IEnumerable<(TransferRow? Source, TransferRow? Target)> changes)
        {
            var list = changes.ToList();
            if (list.Count == 0)
                return;

            var columns = Columns(table);
            foreach (var (_, target) in list.Where(change => change.Source == null))
                Add($"DELETE FROM {NameOf(table)} WHERE {Where(table, target!, out var parameters)}", parameters);

            foreach (var (source, target) in list.Where(change => change.Source != null && change.Target != null))
            {
                var parameters = new List<(string, object)>();
                var sets = new List<string>();
                foreach (var column in columns.Where(column => source!.Values.ContainsKey(column.Name) && !IsIdentity(table, column.Name)))
                {
                    sets.Add($"{column.Name} = @v{parameters.Count}");
                    parameters.Add(($"v{parameters.Count}", Fit(table, column, source!)));
                }
                Add($"UPDATE {NameOf(table)} SET {string.Join(", ", sets)} WHERE {Where(table, target!, out var where)}", [.. parameters, .. where]);
            }

            var numbers = new Dictionary<(int, int), long>();
            var ids = now.Select(row => row.Text("id")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (source, _) in list.Where(change => change.Target == null))
            {
                var values = new Dictionary<string, object>();
                foreach (var column in columns.Where(column => source!.Values.ContainsKey(column.Name)))
                    values[column.Name] = Fit(table, column, source!);

                if (table.Id == TransferId.Automatic || (table.Id == TransferId.PerMonth && !isServer))
                    values.Remove("id"); // the database gives the next number
                else if (table.Id == TransferId.Text && table.Ignored.Contains("id") && !ids.Add(source!.Text("id")))
                    values["id"] = Guid.NewGuid().ToString();
                if (table.IsMonthly && isServer)
                {
                    var (year, month) = source!.Month!.Value;
                    values["source_year"] = year;
                    values["source_month"] = month;
                    values["source_db_path"] = $"postgres://salary/{year:D4}-{month:D2}";
                    if (table.Id == TransferId.PerMonth)
                    {
                        if (!numbers.TryGetValue((year, month), out var last))
                            last = now.Where(row => row.Month == (year, month)).Select(row => System.Convert.ToInt64(row.Values["id"], CultureInfo.InvariantCulture)).DefaultIfEmpty().Max();
                        numbers[(year, month)] = ++last;
                        values["id"] = (int)last;
                    }
                }
                Add($"INSERT INTO {NameOf(table)} ({string.Join(", ", values.Keys)}) VALUES ({string.Join(", ", values.Keys.Select((_, i) => "@v" + i))})",
                    [.. values.Values.Select((value, i) => ("v" + i, value))]);
            }
            Send();
        }

        public void SetFolder(TransferTable table, TransferRow row, string folder)
        {
            var sql = Where(table, row, out var parameters);
            Add($"UPDATE {NameOf(table)} SET employee_folder = @f0 WHERE {sql}", [.. parameters, ("f0", folder)]);
            Send();
        }

        public void SaveFirms(JsonObject database, bool exists)
        {
            var json = database.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            var name = NameOf(TransferTable.Firms);
            Add(exists
                    ? $"UPDATE {name} SET payload_json = @json, updated_at = @now WHERE id = 1"
                    : $"INSERT INTO {name} (id, version, payload_json, updated_at) VALUES (1, @version, @json, @now)",
                [.. exists ? Array.Empty<(string, object)>() : [("version", database["Version"]?.ToString() ?? "2.0")],
                    ("json", json), ("now", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture))]);
            Send();
        }

        // What the target row keeps, whatever comes from the other side.
        private static bool IsIdentity(TransferTable table, string column) =>
            column is "id" or "source_year" or "source_month" or "source_db_path"
            || (table == TransferTable.Index && column == "unique_id") || (table == TransferTable.Statistics && column == "machine_key");

        private string Where(TransferTable table, TransferRow row, out List<(string, object)> parameters)
        {
            var key = table == TransferTable.Index ? "unique_id" : table == TransferTable.Statistics ? "machine_key" : "id";
            parameters = [("k0", row.Values[key]!)];
            if (!table.IsMonthly || !isServer)
                return $"{key} = @k0";
            parameters.Add(("k1", row.Month!.Value.Year));
            parameters.Add(("k2", row.Month.Value.Month));
            return $"{key} = @k0 AND source_year = @k1 AND source_month = @k2";
        }

        /// <summary>The value as this column can take it.</summary>
        private object Fit(TransferTable table, Column column, TransferRow row)
        {
            var value = row.Values[column.Name];
            if (column.Type == typeof(Guid))
                return Plain() is { } id ? Guid.Parse(id) : DBNull.Value;
            var isNumber = column.Type == typeof(int) || column.Type == typeof(long);
            if (value is null or DBNull)
                return column.CanBeNull ? DBNull.Value : isNumber ? 0 : string.Empty;
            if (isNumber)
                return System.Convert.ToInt32(value, CultureInfo.InvariantCulture);
            var text = value is Guid ? Plain()! : System.Convert.ToString(value, CultureInfo.InvariantCulture)!;
            return column.Name == "employee_folder" && table.HasWholePaths ? MovePath(text) : text;

            string? Plain() => TransferTable.Plain(column.Name, value);
        }

        /// <summary>On the server a path is kept from the workspace on, in a folder it is whole. A path of another PC stays as it is.</summary>
        internal string MovePath(string path)
        {
            if (path.Length == 0)
                return path;
            if (!isServer)
                return System.IO.Path.IsPathRooted(path) ? path : System.IO.Path.Combine(folder, path);
            var root = folder.TrimEnd('\\', '/') + "\\";
            return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path[root.Length..] : path;
        }

        private void Add(string sql, List<(string, object)> parameters)
        {
            _waiting.Add((sql, parameters));
            if (_waiting.Count >= BatchSize)
                Send();
        }

        // One question for every row would take minutes from another country.
        private void Send()
        {
            if (_waiting.Count == 0)
                return;
            if (connection.CanCreateBatch)
            {
                using var batch = connection.CreateBatch();
                batch.Transaction = transaction;
                foreach (var (sql, parameters) in _waiting)
                {
                    var command = batch.CreateBatchCommand();
                    command.CommandText = sql;
                    foreach (var (name, value) in parameters)
                        command.Parameters.Add(Named(command.CreateParameter(), name, value));
                    batch.BatchCommands.Add(command);
                }
                batch.ExecuteNonQuery();
            }
            else
            {
                foreach (var (sql, parameters) in _waiting)
                {
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = sql;
                    foreach (var (name, value) in parameters)
                        command.Parameters.Add(Named(command.CreateParameter(), name, value));
                    command.ExecuteNonQuery();
                }
            }
            _waiting.Clear();

            static DbParameter Named(DbParameter parameter, string name, object value)
            {
                parameter.ParameterName = name;
                parameter.Value = value;
                return parameter;
            }
        }
    }
}
