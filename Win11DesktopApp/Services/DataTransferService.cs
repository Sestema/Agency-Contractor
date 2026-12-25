using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Npgsql;
using IO = System.IO;

namespace Win11DesktopApp.Services
{
    /// <summary>The transfer cannot start or go on; <see cref="Exception.Message"/> is the resource key of the text for the user.</summary>
    public sealed class DataTransferException(string messageKey, Exception? inner = null) : Exception(messageKey, inner);

    public sealed record DataTransferProgress(string StepKey, int Done, int Total);

    /// <param name="Failed">What could not be moved, with the reason.</param>
    /// <param name="After">Both sides compared again after the transfer.</param>
    public sealed record DataTransferResult(int Files, int Records, IReadOnlyList<(string Label, string Reason)> Failed, TransferPlan After, string BackupFolder)
    {
        /// <summary>Leftovers that are gone now, on whichever side they were.</summary>
        public int Removed { get; init; }
        public bool ServerChanged { get; init; }
    }

    /// <summary>
    /// Brings what is new and changed from a folder of this PC to the server, or back: files and databases together.
    /// Nothing is deleted for good: what the folder loses goes to its Backup folder, what the server loses to its history.
    /// </summary>
    public sealed partial class DataTransferService
    {
        private const string FirmPassport = FolderService.WorkspacePassportFileName;
        private const long HashPartBytes = 64L * 1024 * 1024;
        private const int HashPartFiles = 100;

        private readonly ServerSession _session;
        private readonly AgencyServerClient _client;
        private readonly Func<DbConnection> _connectToServer;
        private readonly string _folder;
        private readonly bool _toServer;
        private readonly FolderService _folderService;
        private readonly AppSettingsService _settings;
        private Memory _memory;
        private HashSet<string> _leftovers = [];
        private bool _isFirst;

        public DataTransferService(ServerSession session, AppSettingsService settings, string folder, bool toServer, Func<DbConnection>? connectToServer = null)
        {
            _session = session;
            _client = session.Client;
            _folder = IO.Path.GetFullPath(folder).TrimEnd('\\', '/');
            _toServer = toServer;
            _settings = settings;
            _folderService = new FolderService(settings, _folder);
            _connectToServer = connectToServer ?? (() => new NpgsqlConnection(session.DatabaseConnectionString(20, 300, pooling: false, keepAlive: 30)));
            _memory = new Memory([], [], []);
        }

        private string SqliteFolder => IO.Path.Combine(_folder, "SQLite");
        private string MemoryFile => DataTransferFolder.MemoryFile(_folder, _session.ServerId);

        /// <summary>
        /// How both sides were after the last transfer. It lies in the folder, so it is the same for every PC, and an old
        /// copy of the folder comes back together with its own memory. The hashes save reading unchanged files again.
        /// </summary>
        private sealed record Memory(Dictionary<string, string> Known, Dictionary<string, StampedHash> Local, Dictionary<string, StampedHash> Remote);

        private sealed record StampedHash(string Stamp, string Hash);

        // ---- Comparing ----

        public async Task<TransferPlan> CompareAsync(IProgress<DataTransferProgress>? progress = null, CancellationToken cancel = default)
        {
            Check();
            _memory = await Task.Run(LoadMemory, cancel).ConfigureAwait(false);
            _isFirst = _memory.Known.Count == 0;
            // Present at the last transfer, but nobody was asked about it.
            _leftovers = _memory.Known.Count == 0 ? [] : _memory.Local.Keys.Concat(_memory.Remote.Keys).Select(path => "f:" + path)
                .Where(key => !_memory.Known.ContainsKey(key)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return await MakePlanAsync(progress, cancel).ConfigureAwait(false);
        }

        private void Check()
        {
            if (_session.ServerId.Length == 0)
                throw new DataTransferException("TransferErrorOldServer");
            if (_toServer && !_session.CanWrite)
                throw new DataTransferException("ServerViewOnlyError");
            if (!IO.Directory.Exists(_folder))
                throw new DataTransferException("TransferErrorNoFolder");
            if (_toServer && !DataTransferFolder.HasData(_folder))
                throw new DataTransferException("TransferErrorNoFolder");
            if (DataTransferFolder.HasPending(_folder))
                throw new DataTransferException("TransferErrorPending");
        }

        private async Task<TransferPlan> MakePlanAsync(IProgress<DataTransferProgress>? progress, CancellationToken cancel)
        {
            var local = new Dictionary<string, TransferSide>(StringComparer.OrdinalIgnoreCase);
            var remote = new Dictionary<string, TransferSide>(StringComparer.OrdinalIgnoreCase);

            progress?.Report(new("TransferStepFiles", 0, 0));
            var (localFiles, localFolders) = await Task.Run(ListLocal, cancel).ConfigureAwait(false);
            var tree = await _client.GetTreeAsync(string.Empty, cancel).ConfigureAwait(false) ?? throw new AgencyServerException("ServerErrorNotOurServer");
            await CheckSameAgencyAsync(tree, cancel).ConfigureAwait(false);
            var remoteFiles = tree.Entries.Where(entry => entry.S >= 0 && !IsSkipped(entry.P)).Select(entry => new FileEntry(entry.P, entry.S, entry.T)).ToList();

            foreach (var folder in localFolders)
                local["d:" + folder] = new TransferSide(TransferKind.Folder, "folder", folder, null);
            foreach (var entry in tree.Entries.Where(entry => entry.S < 0 && !IsSkipped(entry.P)))
                remote["d:" + entry.P] = new TransferSide(TransferKind.Folder, "folder", entry.P, null);

            var total = localFiles.Count + remoteFiles.Count;
            var done = 0;
            void Count(int more) => progress?.Report(new("TransferStepFiles", Interlocked.Add(ref done, more), total));
            var remoteHashes = HashRemoteAsync(remoteFiles, Count, cancel);
            var localHashes = Task.Run(() => HashLocal(localFiles, Count, cancel), cancel);
            await Task.WhenAll(remoteHashes, localHashes).ConfigureAwait(false);
            _memory = _memory with { Local = localHashes.Result, Remote = remoteHashes.Result };
            AddFiles(local, localFiles, localHashes.Result);
            AddFiles(remote, remoteFiles, remoteHashes.Result);

            progress?.Report(new("TransferStepRecords", 0, 0));
            await Task.WhenAll(
                Task.Run(() => ReadLocalTables(local), cancel),
                Task.Run(() => ReadServerTables(remote), cancel)).ConfigureAwait(false);

            return await Task.Run(() =>
            {
                var known = new Dictionary<string, string>(_memory.Known, StringComparer.OrdinalIgnoreCase);
                if (_toServer && known.Count == 0 && IsNewServer(remoteFiles))
                {
                    foreach (var (key, side) in remote.Where(pair => local.ContainsKey(pair.Key) || pair.Key.StartsWith("f:Faktury/", StringComparison.OrdinalIgnoreCase)))
                        known[key] = local.ContainsKey(key) ? side.Hash : TransferPlan.Unasked;
                    _memory = _memory with { Known = new(known, StringComparer.OrdinalIgnoreCase) }; // the same after the transfer
                }
                foreach (var (key, hash) in TransferSalary.LeaveOut(local, remote, known, DefaultRate))
                    known[key] = hash;
                var plan = _toServer ? TransferPlan.Make(local, remote, known, _leftovers.Contains) : TransferPlan.Make(remote, local, known, _leftovers.Contains);
                plan.LeftoverGroups = TransferLeftover.Find(plan,
                    (inSource, folder) => CardIn(inSource == _toServer, folder)?["UniqueId"]?.ToString(),
                    (inSource, person) => FolderOf(inSource == _toServer ? _server : _local, person));
                plan.Moves = TransferMove.Find(plan, People(_toServer ? _local : _server), People(_toServer ? _server : _local), FolderIn);
                return plan;
            }, cancel).ConfigureAwait(false);
        }

        /// <summary>
        /// Nobody works there yet. The program itself makes a few empty files at its first start (settings and lists of
        /// the invoices): those give way to the ones of the folder without a question.
        /// </summary>
        private bool IsNewServer(List<FileEntry> files) =>
            _server.Rows[TransferTable.Index.Name].Count == 0
            && HasNoPeople(files.Select(file => file.Path)) && !files.Any(file => file.Path.StartsWith("Faktury/Documents/", StringComparison.OrdinalIgnoreCase));

        private static bool HasNoPeople(IEnumerable<string> paths) => !DataTransferFolder.HasPeople(paths);

        private List<TransferPerson> People(Tables side) =>
            [.. side.Rows[TransferTable.Index.Name].Select(row => new TransferPerson(row.Text("unique_id"), row.Text("full_name"), FolderIn(row)))];

        private string? FolderOf(Tables side, string person) =>
            side.Rows[TransferTable.Index.Name].FirstOrDefault(row => row.Text("unique_id").Equals(person, StringComparison.OrdinalIgnoreCase)) is { } found ? FolderIn(found) : null;

        /// <summary>The folder of a person in the workspace, from the list of people of either side.</summary>
        private string FolderIn(TransferRow row)
        {
            var folder = System.Convert.ToString(row.Values.GetValueOrDefault("employee_folder"), CultureInfo.InvariantCulture) ?? string.Empty;
            var root = _folder + "\\";
            return (folder.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? folder[root.Length..] : folder).Replace('\\', '/').Trim('/');
        }

        private JsonObject? CardIn(bool isLocal, string folder)
        {
            try
            {
                var bytes = isLocal ? IO.File.ReadAllBytes(LocalPath(folder + "/employee.json")) : _client.GetWorkspaceFile(folder + "/employee.json");
                return JsonNode.Parse(new IO.MemoryStream(bytes)) as JsonObject;
            }
            catch (Exception ex) when (ex is JsonException or IO.IOException or UnauthorizedAccessException or AgencyServerException { MessageKey: "ServerErrorNotFound" })
            {
                LoggingService.LogWarning("DataTransfer.CardIn", ex.Message);
                return null;
            }
        }

        /// <summary>As the salary table does it for a person without an earlier month.</summary>
        private decimal DefaultRate(bool isLocal, string person) =>
            FolderOf(isLocal ? _local : _server, person) is { } folder && CardIn(isLocal, folder)?["HourlySalary"] is JsonValue value
                && value.TryGetValue<decimal>(out var rate) && rate > 0 ? rate : 160;

        private static void AddFiles(Dictionary<string, TransferSide> side, List<FileEntry> files, Dictionary<string, StampedHash> hashes)
        {
            foreach (var file in files)
                side["f:" + file.Path] = new TransferSide(TransferKind.File, hashes[file.Path].Hash, file.Path, new DateTime(file.Ticks, DateTimeKind.Utc), file);
        }

        private sealed record FileEntry(string Path, long Size, long Ticks)
        {
            public string Stamp => $"{Size}.{Ticks}";
        }

        /// <summary>Databases and copies have their own way, and the rest is only a trace of Windows, Word and the program.</summary>
        internal static bool IsSkipped(string path)
        {
            var parts = path.Split('/');
            var name = parts[^1];
            return parts[0].ToLowerInvariant() is "sqlite" or "backup" or "backups" or "logs"
                || parts.Any(part => part is "@eaDir" or "#recycle")
                || name.ToLowerInvariant() is "thumbs.db" or "desktop.ini" or ".ds_store" or FirmPassport
                || name.StartsWith("~$", StringComparison.Ordinal)
                || IO.Path.GetExtension(name).ToLowerInvariant() is ".tmp" or ".lock"
                || (parts.Length == 1 && name.EndsWith(".log", StringComparison.OrdinalIgnoreCase));
        }

        private (List<FileEntry> Files, List<string> Folders) ListLocal()
        {
            var files = new List<FileEntry>();
            var folders = new List<string>();
            Walk(new IO.DirectoryInfo(_folder), string.Empty);
            return (files, folders);

            void Walk(IO.DirectoryInfo folder, string prefix)
            {
                foreach (var item in folder.EnumerateFileSystemInfos())
                {
                    var path = prefix + item.Name;
                    if (IsSkipped(path))
                        continue;
                    if (item is IO.FileInfo file)
                        files.Add(new FileEntry(path, file.Length, file.LastWriteTimeUtc.Ticks));
                    else if (item.LinkTarget == null) // a link could lead out of the workspace
                    {
                        folders.Add(path);
                        Walk((IO.DirectoryInfo)item, path + "/");
                    }
                }
            }
        }

        private Dictionary<string, StampedHash> HashLocal(List<FileEntry> files, Action<int> count, CancellationToken cancel)
        {
            var hashes = new ConcurrentDictionary<string, StampedHash>(StringComparer.OrdinalIgnoreCase);
            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancel }, file =>
            {
                if (_memory.Local.TryGetValue(file.Path, out var kept) && kept.Stamp == file.Stamp)
                    hashes[file.Path] = kept;
                else
                {
                    try
                    {
                        using var source = new IO.FileStream(LocalPath(file.Path), IO.FileMode.Open, IO.FileAccess.Read, IO.FileShare.ReadWrite | IO.FileShare.Delete, 1 << 20);
                        hashes[file.Path] = new StampedHash(file.Stamp, System.Convert.ToHexString(SHA256.HashData(source)));
                    }
                    catch (Exception ex) when (ex is IO.IOException or UnauthorizedAccessException)
                    {
                        LoggingService.LogWarning("DataTransfer.HashLocal", ex.Message);
                        throw new DataTransferException("TransferErrorFileBusy", ex);
                    }
                }
                count(1);
            });
            return new(hashes, StringComparer.OrdinalIgnoreCase);
        }

        private async Task<Dictionary<string, StampedHash>> HashRemoteAsync(List<FileEntry> files, Action<int> count, CancellationToken cancel)
        {
            var hashes = new ConcurrentDictionary<string, StampedHash>(StringComparer.OrdinalIgnoreCase);
            var parts = new List<List<FileEntry>>();
            long size = 0;
            foreach (var file in files)
            {
                if (_memory.Remote.TryGetValue(file.Path, out var kept) && kept.Stamp == file.Stamp)
                {
                    hashes[file.Path] = kept;
                    count(1);
                    continue;
                }
                if (parts.Count == 0 || parts[^1].Count >= HashPartFiles || size + file.Size > HashPartBytes)
                {
                    parts.Add([]);
                    size = 0;
                }
                parts[^1].Add(file);
                size += file.Size;
            }

            await Parallel.ForEachAsync(parts, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = cancel }, async (part, stop) =>
            {
                foreach (var hash in await _client.GetHashesAsync(part.Select(file => file.Path), stop).ConfigureAwait(false))
                    hashes[hash.P] = new StampedHash($"{hash.S}.{hash.T}", hash.H);
                if (part.Any(file => hashes.GetValueOrDefault(file.Path)?.Stamp != file.Stamp))
                    throw new DataTransferException("TransferErrorChanged"); // somebody works on the server right now
                count(part.Count);
            }).ConfigureAwait(false);
            return new(hashes, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Two agencies must never be mixed, however alike the names are.</summary>
        private async Task CheckSameAgencyAsync(ServerTree tree, CancellationToken cancel)
        {
            var local = IO.Path.Combine(_folder, FirmPassport);
            if (!IO.File.Exists(local) || !tree.Entries.Any(entry => entry.P == FirmPassport))
                return;
            var (here, there) = (DataTransferFolder.AgencyIn(await IO.File.ReadAllBytesAsync(local, cancel).ConfigureAwait(false)),
                DataTransferFolder.AgencyIn(await Task.Run(() => _client.GetWorkspaceFile(FirmPassport), cancel).ConfigureAwait(false)));
            if (here != null && there != null && !string.Equals(here, there, StringComparison.OrdinalIgnoreCase)
                && !(_toServer && _isFirst && HasNoPeople(tree.Entries.Select(entry => entry.P)))) // a new server takes the passport of the folder
                throw new DataTransferException("TransferErrorOtherAgency");
        }

        // ---- Tables ----

        private sealed class Tables
        {
            public JsonObject? Firms { get; set; }
            public Dictionary<string, List<TransferRow>> Rows { get; } = [];
        }

        private Tables _local = new(), _server = new();

        private void ReadServerTables(Dictionary<string, TransferSide> side)
        {
            using var connection = Open(_connectToServer());
            _server = ReadAll(new TransferDatabase(connection, null, isServer: true, _folder));
            AddRecords(side, _server);
        }

        private static Tables ReadAll(TransferDatabase database)
        {
            var tables = new Tables { Firms = TransferFirms.Parse(database.Read(TransferTable.Firms)) };
            foreach (var table in TransferTable.Records.Append(TransferTable.Index).Append(TransferTable.Statistics))
                tables.Rows[table.Name] = database.Read(table);
            return tables;
        }

        private void ReadLocalTables(Dictionary<string, TransferSide> side)
        {
            var tables = new Tables();
            foreach (var table in TransferTable.Records.Append(TransferTable.Index).Append(TransferTable.Statistics))
                tables.Rows[table.Name] = [];
            foreach (var (file, month) in LocalDatabases().Where(place => IO.File.Exists(place.File)))
            {
                using var connection = OpenLocal(file);
                var names = TableNames(connection);
                var database = new TransferDatabase(connection, null, isServer: false, _folder);
                foreach (var table in TablesOf(file, month).Where(table => names.Contains(table.Name)))
                {
                    var rows = database.Read(table, month);
                    if (table == TransferTable.Firms)
                        tables.Firms = TransferFirms.Parse(rows);
                    else
                        tables.Rows[table.Name].AddRange(rows);
                }
            }
            _local = tables;
            AddRecords(side, tables);
        }

        private static void AddRecords(Dictionary<string, TransferSide> side, Tables tables)
        {
            TransferFirms.AddTo(side, tables.Firms);
            foreach (var table in TransferTable.Records)
                table.AddTo(side, tables.Rows[table.Name]);
        }

        private static HashSet<string> TableNames(DbConnection connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
            using var reader = command.ExecuteReader();
            var names = new HashSet<string>();
            while (reader.Read())
                names.Add(reader.GetString(0));
            return names;
        }

        private string CoreFile => IO.Path.Combine(SqliteFolder, "core.db");
        private string AppFile => IO.Path.Combine(SqliteFolder, "app.db");
        private string IndexFile => IO.Path.Combine(SqliteFolder, "employee_index.db");
        private string StatisticsFile => IO.Path.Combine(SqliteFolder, "Statistics", "app_statistics.db");

        private IEnumerable<TransferTable> TablesOf(string file, (int, int)? month) =>
            month != null ? TransferTable.Records.Where(table => table.IsMonthly)
            : file == CoreFile ? [TransferTable.Firms]
            : file == AppFile ? TransferTable.Records.Where(table => !table.IsMonthly)
            : file == IndexFile ? [TransferTable.Index]
            : [TransferTable.Statistics];

        private List<(string File, (int Year, int Month)? Month)> LocalDatabases()
        {
            var files = new List<(string, (int, int)?)> { (CoreFile, null), (AppFile, null), (IndexFile, null), (StatisticsFile, null) };
            var salaries = IO.Path.Combine(SqliteFolder, "Vyplaty");
            if (!IO.Directory.Exists(salaries))
                return files;

            var service = new SalaryDbService(_folderService);
            var months = IO.Directory.EnumerateFiles(salaries, "salary_*.db").Select(path => MonthName().Match(IO.Path.GetFileName(path)))
                .Where(match => match.Success)
                .Select(match => (Year: int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), Month: int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)))
                .Distinct().Order();
            foreach (var (year, month) in months)
            {
                try
                {
                    files.Add((service.ResolveMonthDbPath(year, month), (year, month)));
                }
                catch (InvalidOperationException ex)
                {
                    LoggingService.LogWarning("DataTransfer.Months", ex.Message);
                    throw new DataTransferException("TransferErrorTwoMonths", ex); // a copy made by OneDrive: which one is right?
                }
            }
            return files;
        }

        [GeneratedRegex(@"^salary_(\d{4})_(\d{2}).*\.db$", RegexOptions.IgnoreCase)]
        private static partial Regex MonthName();

        private static SqliteConnection OpenLocal(string file)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 15 }.ToString());
            Open(connection);
            return connection;
        }

        private static T Open<T>(T connection) where T : DbConnection
        {
            try
            {
                connection.Open();
                return connection;
            }
            catch (DbException ex)
            {
                connection.Dispose();
                throw new DataTransferException(connection is SqliteConnection ? "TransferErrorDatabaseBusy" : "ServerErrorNoConnection", ex);
            }
        }

        // ---- Moving ----

        /// <summary>
        /// First the files, then all records in one step. After a broken connection it can simply be started again:
        /// what is already equal is not moved twice.
        /// </summary>
        public async Task<DataTransferResult> ApplyAsync(TransferPlan plan, IProgress<DataTransferProgress>? progress = null, CancellationToken cancel = default)
        {
            if (!plan.IsDecided)
                throw new InvalidOperationException("Not every conflict has an answer.");
            Check();

            // The user may have looked at the list for an hour.
            var now = await MakePlanAsync(progress, cancel).ConfigureAwait(false);
            if (now.Items.Count != plan.Items.Count || now.Items.Zip(plan.Items).Any(pair => pair.First.Key != pair.Second.Key
                    || pair.First.Source?.Hash != pair.Second.Source?.Hash || pair.First.Target?.Hash != pair.Second.Target?.Hash))
                throw new DataTransferException("TransferErrorChanged");
            foreach (var (item, answered) in now.Items.Zip(plan.Items)) // also what goes along with a person
                item.TakeSource = answered.TakeSource;
            var kept = plan.Leftovers.ToDictionary(item => item.Key, item => item.Keep, StringComparer.OrdinalIgnoreCase);
            foreach (var item in now.Leftovers)
                item.Keep = kept.GetValueOrDefault(item.Key);
            if (!now.IsDecided)
                throw new DataTransferException("TransferErrorChanged");

            var backup = IO.Path.Combine(_folder, "Backup", $"Transfer {DateTime.Now:yyyy-MM-dd HH-mm-ss}");
            await Task.Run(() => MakeBackup(backup), cancel).ConfigureAwait(false);

            // First of all: from now on both sides are the same agency, also when the transfer breaks off.
            await Task.Run(MovePassport, cancel).ConfigureAwait(false);
            if (!_toServer) // an empty folder is known for ours from the first moment, so a broken transfer can go on
                await Task.Run(() => new CoreDbService(_folderService).EnsureInitialized(), cancel).ConfigureAwait(false);

            var failed = new ConcurrentDictionary<string, (string Label, string Reason)>(StringComparer.OrdinalIgnoreCase);
            await MoveFilesAsync(now, backup, failed, progress, cancel).ConfigureAwait(false);

            progress?.Report(new("TransferStepRecords", 0, 0));
            await Task.Run(() => MoveRecords(now, failed), CancellationToken.None).ConfigureAwait(false);
            await Task.Run(MoveFinanceSettings, CancellationToken.None).ConfigureAwait(false);

            // Moved files are read again on both sides, not taken on trust.
            foreach (var item in now.Applied.Where(item => item.Kind == TransferKind.File))
            {
                _memory.Local.Remove(item.Label);
                _memory.Remote.Remove(item.Label);
            }
            var after = await MakePlanAsync(progress, CancellationToken.None).ConfigureAwait(false);
            var left = after.Items.ToDictionary(item => item.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var item in now.Applied.Where(item => item.Kind != TransferKind.Folder && left.ContainsKey(item.Key)))
                failed.TryAdd(item.Key, (item.Label, "TransferErrorStillDifferent"));

            _memory = _memory with { Known = TransferPlan.Remember(now, after, _memory.Known) };
            await Task.Run(SaveMemory, CancellationToken.None).ConfigureAwait(false);

            foreach (var item in now.Items.Where(item => item.IsRemovedFromSource && left.ContainsKey(item.Key)))
                failed.TryAdd(item.Key, (item.Label, "TransferErrorStillDifferent"));

            var removed = now.Leftovers.Where(item => item.Keep == false && !failed.ContainsKey(item.Key)).ToList();
            var moved = now.Applied.Where(item => item.Kind != TransferKind.Folder && !failed.ContainsKey(item.Key)).Except(removed).ToList();
            return new DataTransferResult(moved.Count(item => item.Kind == TransferKind.File), moved.Count(item => item.Kind != TransferKind.File),
                [.. failed.Values.OrderBy(item => item.Label, StringComparer.CurrentCultureIgnoreCase)], after, backup)
            {
                Removed = removed.Count,
                ServerChanged = _toServer || removed.Count > 0,
            };
        }

        /// <summary>The currency and the hours. Not data, so a trouble with them does not stop the transfer.</summary>
        private void MoveFinanceSettings()
        {
            try
            {
                if (_toServer && _settings.UiOf(_folder) == null)
                    return;
                using var connection = Open(_connectToServer());
                if (_toServer && _settings.UiOf(_folder) is { } look)
                    new ServerFinanceSettings(look.SalaryDisplayCurrency, look.SalaryHoursCustomPrecision).SaveMissing(connection, null);
                else if (ServerFinanceSettings.Read(connection) is { } server)
                    _settings.StartUiOf(_folder, server.Currency, server.ExactHours);
            }
            catch (Exception ex) when (ex is DbException or DataTransferException)
            {
                LoggingService.LogWarning("DataTransfer.MoveFinanceSettings", ex.Message);
            }
        }

        /// <summary>The comparison was allowed only for the same agency or a new server, so nothing foreign is replaced here.</summary>
        private void MovePassport()
        {
            var passport = IO.Path.Combine(_folder, FirmPassport);
            try
            {
                if (_toServer && IO.File.Exists(passport))
                    _client.SaveFile(FirmPassport, IO.File.ReadAllBytes(passport), null);
                else if (!_toServer && !IO.File.Exists(passport))
                    IO.File.WriteAllBytes(passport, _client.GetWorkspaceFile(FirmPassport));
            }
            catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorNotFound") { } // nobody has one
        }

        /// <summary>The databases of both sides as they were. The replaced files are added one by one.</summary>
        private void MakeBackup(string backup)
        {
            try
            {
                foreach (var (file, _) in LocalDatabases().Where(place => IO.File.Exists(place.File)))
                {
                    var target = IO.Path.Combine(backup, "SQLite", IO.Path.GetRelativePath(SqliteFolder, file));
                    IO.Directory.CreateDirectory(IO.Path.GetDirectoryName(target)!);
                    using var source = OpenLocal(file);
                    using var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target, Pooling = false }.ToString());
                    copy.Open();
                    source.BackupDatabase(copy);
                }

                IO.Directory.CreateDirectory(backup);
                using var zip = new GZipStream(IO.File.Create(IO.Path.Combine(backup, "server-database.json.gz")), CompressionLevel.Optimal);
                JsonSerializer.Serialize(zip, new
                {
                    firms = _server.Firms,
                    tables = _server.Rows.ToDictionary(table => table.Key, table => table.Value.Select(row => row.Values)),
                });
            }
            catch (Exception ex) when (ex is IO.IOException or UnauthorizedAccessException or SqliteException)
            {
                throw new DataTransferException("TransferErrorBackup", ex); // without a copy nothing is changed
            }
        }

        private string LocalPath(string path)
        {
            var full = IO.Path.GetFullPath(IO.Path.Combine(_folder, path.Replace('/', '\\')));
            return full.StartsWith(_folder + "\\", StringComparison.OrdinalIgnoreCase) && !path.Contains(':')
                ? full
                : throw new IO.IOException("The name leads out of the folder: " + path);
        }

        private async Task MoveFilesAsync(TransferPlan plan, string backup, ConcurrentDictionary<string, (string, string)> failed, IProgress<DataTransferProgress>? progress, CancellationToken cancel)
        {
            var folders = plan.Applied.Where(item => item.Kind == TransferKind.Folder).ToList();
            var removed = plan.LeftoverGroups.Where(group => group.IsFolder && group.Items[0].Keep == false).ToList();
            folders.RemoveAll(item => removed.Any(group => group.Covers(item.Label)));
            var files = plan.Items.Where(item => item.Kind == TransferKind.File && (item.IsApplied || item.IsRemovedFromSource)).ToList();
            var done = 0;
            progress?.Report(new("TransferStepMoving", 0, files.Count));

            foreach (var item in folders.Where(item => item.Source != null).OrderBy(item => item.Label.Length))
                Try(item, () =>
                {
                    if (_toServer)
                        _client.CreateFolder(item.Label);
                    else
                        IO.Directory.CreateDirectory(LocalPath(item.Label));
                });

            await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancel }, (item, _) =>
            {
                Try(item, () =>
                {
                    var change = item.IsRemovedFromSource ? new TransferItem { Key = item.Key, Change = TransferChange.Deleted, Target = item.Source } : item;
                    if (_toServer != item.IsRemovedFromSource)
                        SendFile(change);
                    else
                        TakeFile(change, backup);
                });
                progress?.Report(new("TransferStepMoving", Interlocked.Increment(ref done), files.Count));
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

            // A folder that still holds something, or was not empty for another reason, stays.
            var empty = folders.Where(item => item.Source == null).Select(item => (item.Label, OnServer: _toServer))
                .Concat(removed.SelectMany(group => (group.InSource ? plan.Source : plan.Target).Values
                    .Where(side => side.Kind == TransferKind.Folder && group.Covers(side.Label)).Select(side => (side.Label, OnServer: group.InSource != _toServer))));
            foreach (var (label, onServer) in empty.OrderByDescending(item => item.Label.Length))
            {
                try
                {
                    if (onServer)
                        _client.Delete(label, recursive: false);
                    else
                        IO.Directory.Delete(LocalPath(label));
                }
                catch (Exception ex) when (ex is IO.IOException or UnauthorizedAccessException or AgencyServerException { MessageKey: "ServerErrorExists" or "ServerErrorNotFound" or "ServerErrorFileOpen" })
                {
                    LoggingService.LogWarning("DataTransfer.DeleteFolder", ex.Message);
                }
            }

            void Try(TransferItem item, Action move)
            {
                try
                {
                    move();
                }
                catch (AgencyServerException ex) when (ex.MessageKey is "ServerErrorBadName" or "ServerErrorFileOpen" or "ServerErrorChanged" or "ServerErrorExists" or "ServerErrorNotFound" or "ServerErrorOther")
                {
                    failed[item.Key] = (item.Label, ex.MessageKey);
                }
                catch (Exception ex) when (ex is IO.IOException or UnauthorizedAccessException)
                {
                    LoggingService.LogWarning("DataTransfer.MoveFile", ex.Message);
                    failed[item.Key] = (item.Label, "TransferErrorFileBusy");
                }
            }
        }

        private void SendFile(TransferItem item)
        {
            var known = item.Target?.Data as FileEntry;
            if (item.Source == null)
            {
                _client.Delete(known!.Path, recursive: false, known.Stamp);
                return;
            }
            var bytes = IO.File.ReadAllBytes(LocalPath(item.Label));
            if (System.Convert.ToHexString(SHA256.HashData(bytes)) != item.Source.Hash)
                throw new AgencyServerException("ServerErrorChanged");
            _client.SaveFile(known?.Path ?? item.Label, bytes, known?.Stamp ?? "none", item.Source.ChangedUtc);
        }

        private void TakeFile(TransferItem item, string backup)
        {
            var known = item.Target?.Data as FileEntry;
            var path = LocalPath(known?.Path ?? item.Label);
            var temp = path + ".transfer.tmp";
            try
            {
                if (item.Source != null)
                {
                    var bytes = _client.GetWorkspaceFile(item.Label);
                    if (System.Convert.ToHexString(SHA256.HashData(bytes)) != item.Source.Hash)
                        throw new AgencyServerException("ServerErrorChanged");
                    IO.Directory.CreateDirectory(IO.Path.GetDirectoryName(path)!);
                    IO.File.WriteAllBytes(temp, bytes);
                    IO.File.SetLastWriteTimeUtc(temp, item.Source.ChangedUtc!.Value);
                }

                var file = new IO.FileInfo(path);
                if ((file.Exists ? $"{file.Length}.{file.LastWriteTimeUtc.Ticks}" : null) != known?.Stamp)
                    throw new AgencyServerException("ServerErrorChanged");
                if (known != null)
                {
                    var kept = IO.Path.Combine(backup, "Files", known.Path.Replace('/', '\\'));
                    IO.Directory.CreateDirectory(IO.Path.GetDirectoryName(kept)!);
                    IO.File.Copy(path, kept, overwrite: true);
                }
                if (item.Source != null)
                    IO.File.Move(temp, path, overwrite: true);
                else
                    IO.File.Delete(path);
            }
            finally
            {
                IO.File.Delete(temp);
            }
        }

        private void MoveRecords(TransferPlan plan, ConcurrentDictionary<string, (string, string)> failed)
        {
            var items = plan.Applied.Where(item => item.Kind is TransferKind.Record or TransferKind.Firm).ToList();
            try
            {
                if (_toServer)
                    MoveRecordsToServer(plan, items, failed);
                else
                    MoveRecordsToFolder(plan, items, failed);
            }
            catch (DbException ex)
            {
                LoggingService.LogError("DataTransfer.MoveRecords", ex);
                throw new DataTransferException(ex is SqliteException { SqliteErrorCode: 5 or 6 } ? "TransferErrorDatabaseBusy" : "TransferErrorRecords", ex);
            }
        }

        private void MoveRecordsToServer(TransferPlan plan, List<TransferItem> items, ConcurrentDictionary<string, (string, string)> failed)
        {
            using var connection = Open(_connectToServer());
            using var transaction = connection.BeginTransaction();
            if (connection is NpgsqlConnection)
            {
                using var command = connection.CreateCommand(); // nobody else writes until the end; reading goes on
                command.Transaction = transaction;
                command.CommandText = $"LOCK TABLE {string.Join(", ", TransferTable.Records.Append(TransferTable.Firms).Append(TransferTable.Index).Append(TransferTable.Statistics).Select(table => table.Full))} IN SHARE ROW EXCLUSIVE MODE";
                command.ExecuteNonQuery();
            }
            var database = new TransferDatabase(connection, transaction, isServer: true, _folder);
            var now = ReadAll(database);
            Write(_ => database, items, now, _local, plan, failed);
            transaction.Commit();
        }

        private void MoveRecordsToFolder(TransferPlan plan, List<TransferItem> items, ConcurrentDictionary<string, (string, string)> failed)
        {
            // Tables of an older version, or a month the folder has never had.
            var salaries = new SalaryDbService(_folderService);
            new CoreDbService(_folderService).EnsureInitialized();
            new LocalDbService(_folderService, salaries).EnsureInitialized();
            new EmployeeIndexDbService(_folderService).EnsureInitialized();
            foreach (var (year, month) in items.Select(item => (item.Source?.Data as TransferRow)?.Month).OfType<(int, int)>().Distinct())
                salaries.OpenMonthConnection(year, month).Dispose();

            var open = new List<(string File, (int Year, int Month)? Month, SqliteConnection Connection, SqliteTransaction Transaction, TransferDatabase Database)>();
            try
            {
                var now = new Tables();
                foreach (var table in TransferTable.Records.Append(TransferTable.Index).Append(TransferTable.Statistics))
                    now.Rows[table.Name] = [];
                foreach (var (file, month) in LocalDatabases().Where(place => IO.File.Exists(place.File)))
                {
                    var connection = OpenLocal(file);
                    var transaction = connection.BeginTransaction(); // from here nobody else can write to this file
                    var database = new TransferDatabase(connection, transaction, isServer: false, _folder);
                    open.Add((file, month, connection, transaction, database));
                    foreach (var table in TablesOf(file, month))
                    {
                        var rows = database.Read(table, month);
                        if (table == TransferTable.Firms)
                            now.Firms = TransferFirms.Parse(rows);
                        else
                            now.Rows[table.Name].AddRange(rows);
                    }
                }

                Write(place => open.FirstOrDefault(file => file.Month == place.Month && TablesOf(file.File, file.Month).Contains(place.Table)).Database, items, now, _server, plan, failed);
                foreach (var file in open)
                    file.Transaction.Commit();
                foreach (var file in open)
                {
                    using var command = file.Connection.CreateCommand(); // OneDrive then has one whole file to carry
                    command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                    command.ExecuteNonQuery();
                }
            }
            finally
            {
                foreach (var file in open)
                {
                    file.Transaction.Dispose();
                    file.Connection.Dispose();
                }
            }
        }

        private void Write(Func<(TransferTable Table, (int, int)? Month), TransferDatabase?> databaseOf, List<TransferItem> items, Tables now, Tables source, TransferPlan plan, ConcurrentDictionary<string, (string, string)> failed)
        {
            // The target as it is now, inside the transaction. It must still be what was compared.
            var current = new Dictionary<string, TransferSide>(StringComparer.OrdinalIgnoreCase);
            AddRecords(current, now);
            if (items.Any(item => current.GetValueOrDefault(item.Key)?.Hash != item.Target?.Hash))
                throw new DataTransferException("TransferErrorChanged");

            var firms = items.Where(item => item.Kind == TransferKind.Firm).ToList();
            if (firms.Count > 0)
                databaseOf((TransferTable.Firms, null))!.SaveFirms(TransferFirms.Apply(now.Firms, source.Firms, firms), exists: now.Firms != null);

            foreach (var table in TransferTable.Records)
                foreach (var part in items.Where(item => item.Key.StartsWith($"r:{table.Name}:", StringComparison.Ordinal))
                    .GroupBy(item => table.IsMonthly ? (((item.Source ?? item.Target)!.Data as TransferRow)!.Month) : null))
                {
                    // On the server all months are in one table.
                    databaseOf((table, part.Key))!.Apply(table, [.. now.Rows[table.Name].Where(row => row.Month == part.Key)],
                        part.Select(item => (item.Source?.Data as TransferRow, current.GetValueOrDefault(item.Key)?.Data as TransferRow)));
                }

            var people = IndexChanges(now, source, plan, failed);
            databaseOf((TransferTable.Index, null))!.Apply(TransferTable.Index, [], people);
            FollowMovedPeople(databaseOf, items, now, source, people);
            databaseOf((TransferTable.Statistics, null))?.Apply(TransferTable.Statistics, [], StatisticsChanges(now, source));
        }

        /// <summary>
        /// Salaries, advances and housing also hold the folder of the person. As when the program itself archives somebody,
        /// they have to show the place where the person is now, whoever of the two sides was right.
        /// </summary>
        private void FollowMovedPeople(Func<(TransferTable Table, (int, int)? Month), TransferDatabase?> databaseOf, List<TransferItem> items, Tables now, Tables source, List<(TransferRow? Source, TransferRow? Target)> people)
        {
            var before = now.Rows[TransferTable.Index.Name].ToDictionary(row => row.Text("unique_id"), StringComparer.OrdinalIgnoreCase);
            var taken = people.Where(change => change.Source != null).Select(change => change.Source!.Text("unique_id")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var moved = new List<(string Id, string From, string To)>();
            foreach (var row in source.Rows[TransferTable.Index.Name])
            {
                var id = row.Text("unique_id");
                if (id.Length == 0 || !before.TryGetValue(id, out var old) || FolderIn(row) is not { Length: > 0 } there || FolderIn(old) is not { Length: > 0 } here || here.Equals(there, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (taken.Contains(id))
                    moved.Add((id, here, there));
                else if (here.Split('/')[^1].Equals(there.Split('/')[^1], StringComparison.OrdinalIgnoreCase))
                    moved.Add((id, there, here));
            }
            if (moved.Count == 0)
                return;

            foreach (var table in TransferTable.Records.Where(table => table.Name is "salary_entries" or "salary_history" or "advances" or "accommodations"))
            {
                var months = !table.IsMonthly || _toServer ? [null]
                    : now.Rows[table.Name].Select(row => row.Month).Concat(items.Where(item => item.Key.StartsWith($"r:{table.Name}:", StringComparison.Ordinal))
                        .Select(item => ((item.Source ?? item.Target)!.Data as TransferRow)!.Month)).Distinct().ToList();
                foreach (var month in months)
                {
                    if (databaseOf((table, month)) is not { } database)
                        continue;
                    var rows = database.Read(table, month);
                    var places = rows.Select(row => (row.Month, row.Text("firm_name"), FolderIn(row).ToUpperInvariant())).ToHashSet();
                    foreach (var row in rows)
                    {
                        var folder = FolderIn(row);
                        var person = row.Text("employee_id");
                        var (id, from, to) = moved.Find(move => person.Length > 0 ? person.Equals(move.Id, StringComparison.OrdinalIgnoreCase) : folder.Equals(move.From, StringComparison.OrdinalIgnoreCase));
                        if (to == null || !folder.Equals(from, StringComparison.OrdinalIgnoreCase)
                            || (table.IsMonthly && !places.Add((row.Month, row.Text("firm_name"), to.ToUpperInvariant())))) // one row for a person in a month
                            continue;
                        var isWhole = !_toServer && (table.HasWholePaths || IO.Path.IsPathRooted(System.Convert.ToString(row.Values["employee_folder"], CultureInfo.InvariantCulture)));
                        database.SetFolder(table, row, isWhole ? LocalPath(to) : to.Replace('/', '\\'));
                    }
                }
            }
        }

        /// <summary>The list of people is made from their cards, so its rows simply follow the cards.</summary>
        private List<(TransferRow?, TransferRow?)> IndexChanges(Tables now, Tables source, TransferPlan plan, ConcurrentDictionary<string, (string, string)> failed)
        {
            var moved = plan.Applied.Where(item => item.Kind == TransferKind.File && !failed.ContainsKey(item.Key)).ToDictionary(item => item.Key, StringComparer.OrdinalIgnoreCase);
            TransferSide? CardInTarget(string key) => moved.TryGetValue(key, out var item) ? item.Source : plan.Target.GetValueOrDefault(key);
            string CardOf(TransferRow row) => $"f:{FolderIn(row)}/employee.json";

            var changes = new List<(TransferRow?, TransferRow?)>();
            var table = TransferTable.Index;
            var present = now.Rows[table.Name].ToDictionary(row => row.Text("unique_id"), StringComparer.OrdinalIgnoreCase);
            foreach (var row in source.Rows[table.Name])
            {
                var key = CardOf(row);
                if (plan.Source.GetValueOrDefault(key) is not { } card || CardInTarget(key) is not { } there || there.Hash != card.Hash)
                    continue; // the target has another card, and its own row for it
                present.Remove(row.Text("unique_id"), out var old);
                if (old != null && table.HashOf(old) == table.HashOf(row) && !moved.ContainsKey(key))
                    continue;
                var values = new Dictionary<string, object?>(row.Values) { ["source_json_utc"] = there.ChangedUtc!.Value.ToString("O", CultureInfo.InvariantCulture) };
                changes.Add((new TransferRow(values, null), old));
            }
            foreach (var row in present.Values.Where(row => CardInTarget(CardOf(row)) == null && plan.Target.ContainsKey(CardOf(row))))
                changes.Add((null, row)); // the card has gone in this transfer
            return changes;
        }

        // Every PC counts its own work: the later count is the right one.
        private static List<(TransferRow?, TransferRow?)> StatisticsChanges(Tables now, Tables source)
        {
            var table = TransferTable.Statistics;
            var present = now.Rows[table.Name].ToDictionary(table.KeyOf, StringComparer.OrdinalIgnoreCase);
            return [.. source.Rows[table.Name]
                .Select(row => (Row: row, Old: present.GetValueOrDefault(table.KeyOf(row))))
                .Where(pair => pair.Old == null || string.CompareOrdinal(pair.Row.Text(table.ChangedColumn), pair.Old.Text(table.ChangedColumn)) > 0)
                .Select(pair => ((TransferRow?)pair.Row, pair.Old))];
        }

        // ---- Memory ----

        private Memory LoadMemory()
        {
            try
            {
                if (IO.File.Exists(MemoryFile))
                {
                    using var zip = new GZipStream(IO.File.OpenRead(MemoryFile), CompressionMode.Decompress);
                    if (JsonSerializer.Deserialize<Memory>(zip) is { Known: not null, Local: not null, Remote: not null } memory)
                        return new Memory(new(memory.Known, StringComparer.OrdinalIgnoreCase), new(memory.Local, StringComparer.OrdinalIgnoreCase), new(memory.Remote, StringComparer.OrdinalIgnoreCase));
                }
            }
            catch (Exception ex) when (ex is IO.IOException or UnauthorizedAccessException or JsonException or IO.InvalidDataException)
            {
                LoggingService.LogWarning("DataTransfer.LoadMemory", ex.Message); // like the first time: the user is asked about every difference
            }
            var none = StringComparer.OrdinalIgnoreCase;
            return new Memory(new(none), new(none), new(none));
        }

        private void SaveMemory()
        {
            var temp = MemoryFile + ".tmp";
            IO.Directory.CreateDirectory(SqliteFolder);
            using (var zip = new GZipStream(IO.File.Create(temp), CompressionLevel.Fastest))
                JsonSerializer.Serialize(zip, _memory);
            IO.File.Move(temp, MemoryFile, overwrite: true);
        }
    }
}
