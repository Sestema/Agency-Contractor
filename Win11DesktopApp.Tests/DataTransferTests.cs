using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Win11DesktopApp.Services;
using Xunit;
using Directory = System.IO.Directory;
using File = System.IO.File;

namespace Win11DesktopApp.Tests
{
    /// <summary>
    /// The files go to an invented server. Its database is SQLite here, with the same schemas and tables as PostgreSQL.
    /// </summary>
    [Collection("ServerWorkspace")]
    public sealed class DataTransferTests : IDisposable
    {
        private readonly ServerWorkspaceTests.FakeServer _server = new() { CanWrite = true };
        private readonly string _root = Directory.CreateTempSubdirectory("data-transfer-").FullName;
        private readonly AppSettingsService _settings;
        private readonly string _folder;
        private ServerSession? _session;

        public DataTransferTests()
        {
            _settings = new AppSettingsService(Path.Combine(_root, "settings"), suppressStartupNotifications: true);
            _folder = Path.Combine(_root, "Agency");
            MakeDatabases(_folder);
            MakeServerDatabase();
        }

        public void Dispose()
        {
            _session?.Dispose();
            _server.Dispose();
            Directory.Delete(_root, recursive: true);
        }

        private void MakeDatabases(string folder)
        {
            Directory.CreateDirectory(folder);
            var place = new FolderService(_settings, folder);
            var salaries = new SalaryDbService(place);
            new CoreDbService(place).EnsureInitialized();
            new LocalDbService(place, salaries).EnsureInitialized();
            new EmployeeIndexDbService(place).EnsureInitialized();
            salaries.OpenMonthConnection(2026, 1).Dispose();
        }

        private void MakeServerDatabase()
        {
            var model = Path.Combine(_root, "model");
            MakeDatabases(model);
            using var server = OpenServer();
            foreach (var (file, schema) in new[] { ("core.db", "core"), ("app.db", "app"), ("employee_index.db", "app"), (@"Vyplaty\salary_2026_01.db", "salary") })
            {
                var tables = new List<(string Name, string Sql)>();
                using (var source = OpenFile(Path.Combine(model, "SQLite", file)))
                using (var command = source.CreateCommand())
                {
                    command.CommandText = "SELECT name, sql FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('_meta', 'schema_version')";
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                        tables.Add((reader.GetString(0), reader.GetString(1)));
                }
                foreach (var (name, sql) in tables)
                {
                    var body = sql[(sql.IndexOf('(') + 1)..];
                    if (schema == "salary") // on the server all months are in one table
                        body = "source_year INTEGER NOT NULL, source_month INTEGER NOT NULL, source_db_path TEXT NOT NULL, "
                            + body.Replace("INTEGER PRIMARY KEY AUTOINCREMENT", "INTEGER NOT NULL").Replace("TEXT PRIMARY KEY", "TEXT NOT NULL").TrimEnd().TrimEnd(')') + ", PRIMARY KEY (source_year, source_month, id))";
                    Run(server, $"CREATE TABLE {schema}.{name} ({body}");
                }
            }
            Run(server, "CREATE TABLE app.app_statistics (machine_key TEXT PRIMARY KEY, machine_name TEXT NOT NULL, user_name TEXT NOT NULL, total_employees_created INTEGER NOT NULL DEFAULT 0, generated_documents_count INTEGER NOT NULL DEFAULT 0, total_program_run_minutes INTEGER NOT NULL DEFAULT 0, updated_at_utc TEXT NOT NULL)");
        }

        private SqliteConnection OpenServer()
        {
            var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
            connection.Open();
            foreach (var schema in new[] { "core", "app", "salary" })
                Run(connection, $"ATTACH DATABASE '{Path.Combine(_root, $"server-{schema}.db")}' AS {schema}");
            return connection;
        }

        private static SqliteConnection OpenFile(string path)
        {
            var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            connection.Open();
            return connection;
        }

        private static void Run(DbConnection connection, string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        private void OnServer(string sql)
        {
            using var connection = OpenServer();
            Run(connection, sql);
        }

        private void InFolder(string file, string sql)
        {
            using var connection = OpenFile(Path.Combine(_folder, "SQLite", file));
            Run(connection, sql);
        }

        private static string Ask(SqliteConnection connection, string sql)
        {
            using (connection)
            using (var command = connection.CreateCommand())
            {
                command.CommandText = sql;
                using var reader = command.ExecuteReader();
                var rows = new List<string>();
                while (reader.Read())
                    rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i).ToString())));
                return string.Join(";", rows);
            }
        }

        private string AskServer(string sql) => Ask(OpenServer(), sql);
        private string AskFolder(string file, string sql) => Ask(OpenFile(Path.Combine(_folder, "SQLite", file)), sql);

        private string PathOf(string name) => Path.Combine(_folder, name.Replace('/', '\\'));

        private void Save(string name, string text, DateTime? time = null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PathOf(name))!);
            File.WriteAllText(PathOf(name), text);
            if (time != null)
                File.SetLastWriteTimeUtc(PathOf(name), time.Value);
        }

        private async Task<DataTransferService> TransferAsync(bool toServer)
        {
            _session ??= await ServerSession.OpenAsync(new AgencyServerClient(_server.Address), "owner", "x");
            return new DataTransferService(_session, _settings, _folder, toServer, OpenServer);
        }

        private async Task<DataTransferResult> MoveAsync(bool toServer, Action<TransferPlan>? answer = null)
        {
            var transfer = await TransferAsync(toServer);
            var plan = await transfer.CompareAsync();
            if (answer == null)
                Assert.Empty(plan.Conflicts);
            else
                answer(plan);
            return await transfer.ApplyAsync(plan);
        }

        private const string Card = "Firma/Працівники/Test One/employee.json";
        private static readonly DateTime Old = new(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc);

        private void FillFolder()
        {
            Save(Card, "{\"a\":1}", Old);
            Save("Firma/Працівники/Test One/Pas.pdf", "passport", Old);
            Directory.CreateDirectory(PathOf("Firma/Empty"));
            Save("Firma/~$open.docx", "lock");
            Save("error-PC.log", "log");
            InFolder("core.db", """INSERT INTO app_database VALUES (1, '2.0', '{"Version":"2.0","Companies":[{"Id":"F1","Name":"Firma","LastModified":"2025-01-01"}],"Settings":{"SelectedCompanyId":"F1"}}', 'x')""");
            InFolder("app.db", $"INSERT INTO employee_history (employee_id, employee_folder, firm_name, timestamp, event_type, action, field, old_value, new_value, description, actor_name) VALUES ('e1', '{PathOf("Firma/Працівники/Test One")}', 'Firma', '2025-01-02T03:04:05', 'ProfileChanged', 'a', 'Phone', '', '1', '', 'me')");
            InFolder("employee_index.db", "INSERT INTO employee_index (unique_id, full_name, employee_folder, phone) VALUES ('e1', 'Test One', 'Firma\\Працівники\\Test One', '1')");
            InFolder(@"Vyplaty\salary_2026_01.db", $"INSERT INTO salary_entries (id, firm_name, year, month, employee_id, employee_folder, full_name, hours_worked, updated_at) VALUES (7, 'Firma', 2026, 1, 'e1', '{PathOf("Firma/Працівники/Test One")}', 'Test One', '160', '2026-02-01')");
        }

        [Theory]
        [InlineData("a", "a", null, null)]
        [InlineData("a", null, null, TransferChange.New)]
        [InlineData("b", "a", "a", TransferChange.Changed)]
        [InlineData(null, "a", "a", TransferChange.Deleted)]
        [InlineData("a", "b", "a", TransferChange.Stays)]    // changed on the other side
        [InlineData("a", null, "a", TransferChange.Stays)]   // deleted on the other side
        [InlineData(null, "a", null, TransferChange.Stays)]  // the other side has it, nobody knows why: never delete
        [InlineData("a", "b", null, TransferChange.Conflict)]
        [InlineData("b", "c", "a", TransferChange.Conflict)]
        [InlineData("b", null, "a", TransferChange.Conflict)]
        [InlineData(null, "b", "a", TransferChange.Conflict)]
        public void WhatToDo_FollowsFromTheLastTransfer(string? source, string? target, string? known, TransferChange? expected) =>
            Assert.Equal(expected, TransferPlan.Decide(source, target, known));

        [Fact]
        public async Task Everything_GoesToTheServer_AndOnlyChangesComeBack()
        {
            FillFolder();
            var there = await MoveAsync(toServer: true);

            Assert.Empty(there.Failed);
            Assert.Empty(there.After.Items);
            Assert.Equal((2, 3), (there.Files, there.Records));
            Assert.Equal(new[] { Card, "Firma/Працівники/Test One/Pas.pdf" }, _server.Files.Keys.Order());
            Assert.Equal(Old, _server.TimeOf(Card));
            Assert.Equal(@"Firma\Працівники\Test One", AskServer("SELECT employee_folder FROM app.employee_history"));
            Assert.Equal(@"2026|1|1|160|Firma\Працівники\Test One|postgres://salary/2026-01", AskServer("SELECT source_year, source_month, id, hours_worked, employee_folder, source_db_path FROM salary.salary_entries"));
            Assert.Equal($"Test One|{Old:O}", AskServer("SELECT full_name, source_json_utc FROM app.employee_index"));
            Assert.Equal("Firma|", AskServer("SELECT json_extract(payload_json, '$.Companies[0].Name'), json_extract(payload_json, '$.Settings.SelectedCompanyId') FROM core.app_database"));

            // People work on the server.
            _server.Put(Card, Encoding.UTF8.GetBytes("{\"a\":2}"));
            _server.Files["Firma/New/Contract.docx"] = [1, 2, 3];
            _server.Files.TryRemove("Firma/Працівники/Test One/Pas.pdf", out _);
            OnServer("UPDATE salary.salary_entries SET hours_worked = '170', id = 9, updated_at = '2026-02-02'");
            OnServer(@"INSERT INTO salary.salary_entries (source_year, source_month, source_db_path, id, firm_name, year, month, employee_id, employee_folder, full_name, hours_worked) VALUES (2026, 2, 'x', 1, 'Firma', 2026, 2, 'e1', 'Firma\Працівники\Test One', 'Test One', '9')");
            OnServer(@"INSERT INTO app.employee_history (employee_id, employee_folder, firm_name, timestamp, event_type, action, field, old_value, new_value, description, actor_name) VALUES ('e1', 'Firma\Працівники\Test One', 'Firma', '2026-01-02T03:04:05', 'ProfileChanged', 'a', 'Phone', '1', '2', '', 'me')");
            OnServer("UPDATE app.employee_index SET phone = '2'");
            OnServer("""UPDATE core.app_database SET payload_json = '{"Version":"2.0","Companies":[{"Id":"F1","Name":"Firma"},{"Id":"F2","Name":"Second"}],"Settings":{}}'""");

            var back = await MoveAsync(toServer: false);

            Assert.Empty(back.Failed);
            Assert.Empty(back.After.Items);
            Assert.Equal((3, 4), (back.Files, back.Records));
            Assert.Equal("{\"a\":2}", File.ReadAllText(PathOf(Card)));
            Assert.Equal(_server.TimeOf(Card), File.GetLastWriteTimeUtc(PathOf(Card)));
            Assert.True(File.Exists(PathOf("Firma/New/Contract.docx")));
            Assert.False(File.Exists(PathOf("Firma/Працівники/Test One/Pas.pdf")));
            Assert.Equal("7|170", AskFolder(@"Vyplaty\salary_2026_01.db", "SELECT id, hours_worked FROM salary_entries"));
            Assert.Equal(PathOf("Firma/Працівники/Test One"), AskFolder(@"Vyplaty\salary_2026_02.db", "SELECT employee_folder FROM salary_entries"));
            Assert.Equal("1;2", AskFolder("app.db", "SELECT new_value FROM employee_history ORDER BY id"));
            Assert.Equal("2", AskFolder("employee_index.db", "SELECT phone FROM employee_index"));
            // The firm selected in the folder stays.
            Assert.Equal("2|F1", AskFolder("core.db", "SELECT json_array_length(payload_json, '$.Companies'), json_extract(payload_json, '$.Settings.SelectedCompanyId') FROM app_database"));

            // What the folder has lost is in the copy.
            Assert.Equal("passport", File.ReadAllText(Path.Combine(back.BackupFolder, @"Files\Firma\Працівники\Test One\Pas.pdf")));
            Assert.Equal("160", Ask(OpenFile(Path.Combine(back.BackupFolder, @"SQLite\Vyplaty\salary_2026_01.db")), "SELECT hours_worked FROM salary_entries"));
            Assert.True(File.Exists(Path.Combine(back.BackupFolder, "server-database.json.gz")));
        }

        [Fact]
        public async Task ChangedOnBothSides_IsDecidedByTheUser_AndRemembered()
        {
            FillFolder();
            await MoveAsync(toServer: true);
            Save(Card, "{\"folder\":1}");
            _server.Put(Card, Encoding.UTF8.GetBytes("{\"server\":1}"));
            InFolder(@"Vyplaty\salary_2026_01.db", "UPDATE salary_entries SET hours_worked = '1'");
            OnServer("UPDATE salary.salary_entries SET hours_worked = '2'");

            var transfer = await TransferAsync(toServer: true);
            var plan = await transfer.CompareAsync();
            Assert.Equal(2, plan.Conflicts.Count());
            await Assert.ThrowsAsync<InvalidOperationException>(() => transfer.ApplyAsync(plan)); // not without an answer

            foreach (var item in plan.Conflicts)
                item.TakeSource = item.Kind == TransferKind.Record;
            var result = await transfer.ApplyAsync(plan);
            Assert.Equal((0, 1), (result.Files, result.Records));
            Assert.Equal("{\"server\":1}", Encoding.UTF8.GetString(_server.Files[Card]));
            Assert.Equal("1", AskServer("SELECT hours_worked FROM salary.salary_entries"));

            // The kept version goes the other way without asking again.
            await MoveAsync(toServer: false);
            Assert.Equal("{\"server\":1}", File.ReadAllText(PathOf(Card)));
        }

        [Fact]
        public async Task FirstTransfer_NeverDeletesAnything()
        {
            FillFolder();
            _server.Files["Only on the server.pdf"] = [1];
            OnServer("INSERT INTO app.custom_salary_fields (id, name, operation, firm_name, order_index) VALUES ('s', 'n', 1, 'Firma', 0)");

            var result = await MoveAsync(toServer: true, plan =>
            {
                Assert.False(plan.IsDecided); // the file needs an answer
                Assert.Single(plan.LeftoverGroups).Keep = true;
            });

            Assert.True(_server.Files.ContainsKey("Only on the server.pdf"));
            Assert.Equal("s", AskServer("SELECT id FROM app.custom_salary_fields"));

            // It is not asked about again, and the folder gets it.
            var back = await MoveAsync(toServer: false);
            Assert.Equal((1, 1), (back.Files, back.Records));
            Assert.True(File.Exists(PathOf("Only on the server.pdf")));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Import_ToANewServer_AsksNothing_UnlessPeopleAreThere(bool hasPeople)
        {
            FillFolder();
            Save("Faktury/settings.json", "{\"mine\":1}");
            // The program made these at its first start, and somebody tried a firm.
            _server.Files["Faktury/settings.json"] = Encoding.UTF8.GetBytes("{}");
            _server.Files["Faktury/list.json"] = Encoding.UTF8.GetBytes("[]");
            OnServer("""INSERT INTO core.app_database (id, version, payload_json, updated_at) VALUES (1, '2.0', '{"Version":"2.0","Companies":[{"Id":"T","Name":"Try"}],"Settings":{}}', 'x')""");
            if (!hasPeople) // made by the program itself
                _server.Files[".agency-workspace.json"] = Encoding.UTF8.GetBytes("{\"workspace_id\":\"ws_other\"}");
            Save(".agency-workspace.json", "{\"workspace_id\":\"ws_mine\"}");
            if (hasPeople)
                _server.Files["Try/Працівники/A/employee.json"] = Encoding.UTF8.GetBytes("{\"UniqueId\":\"a\"}");

            var asked = false;
            var result = await MoveAsync(toServer: true, plan =>
            {
                asked = !plan.IsDecided;
                foreach (var item in plan.Items.Where(item => item.Change == TransferChange.Conflict))
                    item.TakeSource = true;
                foreach (var group in plan.LeftoverGroups)
                    group.Keep = true;
            });

            Assert.Equal(hasPeople, asked);
            Assert.Contains("ws_mine", Encoding.UTF8.GetString(_server.Files[".agency-workspace.json"]));
            Assert.Empty(result.Failed);
            Assert.Equal("{\"mine\":1}", Encoding.UTF8.GetString(_server.Files["Faktury/settings.json"]));
            Assert.True(_server.Files.ContainsKey("Faktury/list.json"));
            Assert.Equal("2", AskServer("SELECT json_array_length(payload_json, '$.Companies') FROM core.app_database"));
            if (!hasPeople)
                Assert.DoesNotContain(result.After.Items, item => item.Change != TransferChange.Stays);
        }

        [Fact]
        public void OnlyAFolderOfTheProgram_CanBeImported()
        {
            Assert.False(Win11DesktopApp.ViewModels.DataSourceViewModel.IsAgencyFolder(_folder + "\\nothing"));
            FillFolder();
            Assert.True(Win11DesktopApp.ViewModels.DataSourceViewModel.IsAgencyFolder(_folder));
        }

        /// <summary>The server has an old copy: since then the person was moved to the archive in the folder.</summary>
        private void LeaveOldCopyOnServer()
        {
            _server.Files["Firma/Працівники/Test Two/employee.json"] = Encoding.UTF8.GetBytes("{\"UniqueId\":\"e2\"}");
            _server.Files["Firma/Працівники/Test Two/Docs/Visa.pdf"] = Encoding.UTF8.GetBytes("visa");
            Save("Архів/Test Two/employee.json", "{\"UniqueId\":\"e2\",\"EndDate\":\"x\"}");
            Save("Архів/Test Two/Docs/Visa.pdf", "visa");
            InFolder("employee_index.db", "INSERT INTO employee_index (unique_id, full_name, employee_folder) VALUES ('e2', 'Test Two', 'Архів\\Test Two')");
        }

        [Fact]
        public async Task OldFolderOfMovedPerson_IsRemovedFromTheServer()
        {
            FillFolder();
            LeaveOldCopyOnServer();
            var result = await MoveAsync(toServer: true, plan =>
            {
                var old = Assert.Single(plan.LeftoverGroups);
                Assert.Equal(("Firma/Працівники/Test Two", "Архів/Test Two", 0, false), (old.Path, old.MovedTo, old.OnlyHere, old.Keep));
            });

            Assert.Equal((2, 0), (result.Removed, result.Failed.Count));
            Assert.Empty(result.After.Items);
            Assert.DoesNotContain(_server.Files.Keys, name => name.StartsWith("Firma/Працівники/Test Two"));
            Assert.True(_server.Files.ContainsKey("Архів/Test Two/Docs/Visa.pdf"));
        }

        [Fact]
        public async Task LeftoverOfAnEarlierVersion_IsNotBroughtToTheFolder()
        {
            FillFolder();
            LeaveOldCopyOnServer();
            _server.Files["Firma/Працівники/Test Two/Extra.pdf"] = [7];
            await MoveAsync(toServer: true, plan => Assert.Single(plan.LeftoverGroups).Keep = true);
            // The first version did not ask and did not note anything.
            var file = Assert.Single(Directory.GetFiles(Path.Combine(_folder, "SQLite"), "server-transfer-*.json.gz"));
            System.Text.Json.Nodes.JsonNode memory;
            using (var zip = new System.IO.Compression.GZipStream(File.OpenRead(file), System.IO.Compression.CompressionMode.Decompress))
                memory = System.Text.Json.Nodes.JsonNode.Parse(zip)!;
            var known = memory["Known"]!.AsObject();
            foreach (var key in known.Where(pair => pair.Value!.ToString().Length == 0).Select(pair => pair.Key).ToList())
                known.Remove(key);
            using (var zip = new System.IO.Compression.GZipStream(File.Create(file), System.IO.Compression.CompressionLevel.Fastest))
                System.Text.Json.JsonSerializer.Serialize(zip, memory);
            _server.Files["Firma/New.pdf"] = [1]; // this one is really new

            var result = await MoveAsync(toServer: false, plan =>
            {
                var old = Assert.Single(plan.LeftoverGroups);
                Assert.Equal((3, 1), (old.Items.Count, old.OnlyHere));
                Assert.Null(old.Keep); // one file would be lost: the user has to look
                old.Keep = false;
            });

            Assert.Equal((1, 3, true), (result.Files, result.Removed, result.ServerChanged));
            Assert.Empty(result.After.Items);
            Assert.True(File.Exists(PathOf("Firma/New.pdf")));
            Assert.False(Directory.Exists(PathOf("Firma/Працівники/Test Two")));
            Assert.DoesNotContain(_server.Files.Keys, name => name.StartsWith("Firma/Працівники/Test Two"));
        }

        [Fact]
        public async Task NewSalaryMonth_BringsOnlyTheRowsWithSomethingNew()
        {
            FillFolder(); // January: e1 with the rate 0
            InFolder(@"Vyplaty\salary_2026_01.db", "UPDATE salary_entries SET hourly_rate = '180', note = 'n'");
            foreach (var id in new[] { "e2", "e3", "e4", "e5" })
                InFolder(@"Vyplaty\salary_2026_01.db", $"INSERT INTO salary_entries (firm_name, year, month, employee_id, employee_folder, full_name, hourly_rate, note) VALUES ('Firma', 2026, 1, '{id}', '{id}', '{id}', '180', 'n')");
            await MoveAsync(toServer: true);

            var number = 0;
            void Add(string id, string rate, string note, string hours = "0", string custom = "{}", string advance = "0") =>
                OnServer($"INSERT INTO salary.salary_entries (source_year, source_month, source_db_path, id, firm_name, year, month, employee_id, employee_folder, full_name, hourly_rate, note, hours_worked, custom_values, advance, saved_net_salary) VALUES (2026, 2, 'x', {++number}, 'Firma', 2026, 2, '{id}', '{id}', '{id}', '{rate}', '{note}', '{hours}', '{custom}', '{advance}', '-{advance}')");
            Add("e1", "180.0", "n", custom: "{\"f\":0}", advance: "500"); // nothing entered, only the debt was counted
            Add("e2", "180", "n", hours: "8");
            Add("e3", "190", "n");
            Add("e4", "180", "n", custom: "{\"f\":5}");
            Add("e5", "180", "other");
            Add("e6", "160", ""); // a new person with the usual rate
            Add("e7", "170", "");

            var back = await MoveAsync(toServer: false);
            Assert.Equal(5, back.Records);
            Assert.Empty(back.After.Items);
            Assert.Equal("e2;e3;e4;e5;e7", AskFolder(@"Vyplaty\salary_2026_02.db", "SELECT employee_id FROM salary_entries ORDER BY employee_id"));

            // Now something is entered for the first one as well.
            OnServer("UPDATE salary.salary_entries SET hours_worked = '5' WHERE source_month = 2 AND employee_id = 'e1'");
            Assert.Equal(1, (await MoveAsync(toServer: false)).Records);
        }

        [Fact]
        public async Task UntouchedSalaryRow_GivesWayToTheFilledOne()
        {
            FillFolder();
            await MoveAsync(toServer: true);
            new SalaryDbService(new FolderService(_settings, _folder)).OpenMonthConnection(2026, 2).Dispose();
            InFolder(@"Vyplaty\salary_2026_02.db", "INSERT INTO salary_entries (firm_name, year, month, employee_id, employee_folder, full_name) VALUES ('Firma', 2026, 2, 'e1', 'e1', 'Test One')");
            OnServer("INSERT INTO salary.salary_entries (source_year, source_month, source_db_path, id, firm_name, year, month, employee_id, employee_folder, full_name, hours_worked) VALUES (2026, 2, 'x', 1, 'Firma', 2026, 2, 'e1', 'e1', 'Test One', '8')");

            Assert.Equal(1, (await MoveAsync(toServer: false)).Records); // no question
            Assert.Equal("8", AskFolder(@"Vyplaty\salary_2026_02.db", "SELECT hours_worked FROM salary_entries"));
        }

        [Fact]
        public async Task ChangeAfterTheComparison_StopsTheTransfer()
        {
            FillFolder();
            var transfer = await TransferAsync(toServer: true);
            var plan = await transfer.CompareAsync();
            _server.Files["Somebody.pdf"] = [1];

            Assert.Equal("TransferErrorChanged", (await Assert.ThrowsAsync<DataTransferException>(() => transfer.ApplyAsync(plan))).Message);
            Assert.Equal("Somebody.pdf", Assert.Single(_server.Files.Keys));
            Assert.Equal("", AskServer("SELECT id FROM salary.salary_entries"));
        }

        [Fact]
        public async Task FileOpenInWord_IsNamed_AndTheRestIsMoved()
        {
            FillFolder();
            _server.Locked = Card;
            var result = await MoveAsync(toServer: true);

            Assert.Equal((Card, "ServerErrorFileOpen"), Assert.Single(result.Failed));
            Assert.Equal((1, 3), (result.Files, result.Records));
            Assert.Equal("", AskServer("SELECT unique_id FROM app.employee_index")); // the card is not there yet

            _server.Locked = null;
            Assert.Equal((1, 0), (await MoveAsync(toServer: true)) is var again ? (again.Files, again.Records) : default);
            Assert.Equal("e1", AskServer("SELECT unique_id FROM app.employee_index"));
        }

        [Fact]
        public async Task AnotherAgency_IsRefused()
        {
            FillFolder();
            Save(".agency-workspace.json", "{\"workspace_id\":\"one\"}");
            _server.Files[".agency-workspace.json"] = Encoding.UTF8.GetBytes("{\"workspace_id\":\"two\"}");
            _server.Files["Other/Працівники/A/employee.json"] = Encoding.UTF8.GetBytes("{}");

            var transfer = await TransferAsync(toServer: true);
            Assert.Equal("TransferErrorOtherAgency", (await Assert.ThrowsAsync<DataTransferException>(() => transfer.CompareAsync())).Message);
        }
    }
}
