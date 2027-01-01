using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Npgsql;
using IO = System.IO;

namespace Win11DesktopApp.Services
{
    /// <summary>
    /// The connected agency server. While it is open, the whole program works with one made-up folder path:
    /// files under it come from the server (WorkspaceIO.cs) and the databases are the server's PostgreSQL.
    /// </summary>
    public static class ServerWorkspace
    {
        /// <summary>
        /// Never exists on the disk. So anything that would miss the server finds nothing, instead of quietly
        /// working with files on this PC.
        /// </summary>
        public static readonly string BasePath = IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgencyContractor", "ServerWorkspace");

        private static readonly string TempBase = IO.Path.Combine(IO.Path.GetTempPath(), "AgencyContractorServer");

        public static ServerSession? Current { get; private set; }
        public static bool IsActive => Current != null;
        /// <summary>Null for the owner and for a folder: then nothing is closed.</summary>
        public static ServerPerson? Person => Current?.Person;
        public static bool IsViewOnly => Current is { CanWrite: false };
        /// <summary>The version the server wants, when this program is too old to change anything there.</summary>
        public static string? NeedsVersion => IsViewOnly ? Current?.NeedsVersion : null;
        public static ServerFiles Files => (Current ?? throw new IOException(Text("ServerErrorNoConnection"))).Files;

        /// <summary>Today for a date the program fills in itself. On a PC with a wrong date it is the day of the server.</summary>
        public static DateTime Today => (DateTime.Now + (Current?.WrongClock ?? TimeSpan.Zero)).Date;

        /// <summary>Stands for a folder of the server in the list where a PC folder has its path.</summary>
        public static string PathOfFolder(string id) => IO.Path.Combine(BasePath, id);

        internal static string TempFolder => IO.Path.Combine(TempBase, Environment.ProcessId.ToString());

        public static bool IsServerPath(string? path)
        {
            if (path == null || path.Length < BasePath.Length)
                return false;
            if (path.Contains('/') || path.Contains(".."))
            {
                try { path = IO.Path.GetFullPath(path); }
                catch (ArgumentException) { return false; }
            }
            return path.StartsWith(BasePath, StringComparison.OrdinalIgnoreCase)
                && (path.Length == BasePath.Length || path[BasePath.Length] == '\\');
        }

        /// <summary>
        /// For tables that keep whole paths. The made-up path is different for every Windows user, so on the server
        /// only the part under it is kept. Changes nothing for a folder.
        /// </summary>
        public static string ToStored(string? path) =>
            Current is { } session && IsServerPath(path) ? IO.Path.GetRelativePath(session.Root, path!) : path ?? string.Empty;

        public static string FromStored(string? path) =>
            Current is { } session && !string.IsNullOrWhiteSpace(path) && !IO.Path.IsPathRooted(path) ? IO.Path.Combine(session.Root, path) : path ?? string.Empty;

        /// <summary>The same path for a file on this PC, a temporary read-only copy for a server file.</summary>
        public static string LocalPath(string path) => IsServerPath(path) ? Files.LocalCopy(path) : path;

        /// <summary>
        /// For parts that can write only a real file: Word, Excel and PDF libraries. They get a file of this PC, and
        /// when they are done it is saved to the server. For an ordinary path they get the path itself.
        /// </summary>
        public static string MakeFile(string path, Func<string, string> make)
        {
            if (!IsServerPath(path))
                return make(path);

            var copy = Files.EditableCopy(path, empty: true);
            try
            {
                var made = make(copy); // the ending of the name may change
                var target = IO.Path.Combine(IO.Path.GetDirectoryName(path)!, IO.Path.GetFileName(made));
                Files.Write(target, IO.File.ReadAllBytes(made), replace: true);
                return target;
            }
            finally
            {
                IO.Directory.Delete(IO.Path.GetDirectoryName(copy)!, recursive: true);
            }
        }

        /// <summary>For an editor that keeps its file open: a copy that can be changed, later saved with <see cref="SaveCopy"/>.</summary>
        public static string EditableCopy(string path) => IsServerPath(path) ? Files.EditableCopy(path, empty: false) : path;

        public static void SaveCopy(string copy, string path)
        {
            if (IsServerPath(path))
                Files.Write(path, IO.File.ReadAllBytes(copy));
        }

        public static void Open(ServerSession session)
        {
            DeleteOldCopies();
            Current = session;
        }

        public static void Close()
        {
            if (Current == null)
                return;
            Current.Dispose();
            Current = null;
            DeleteOldCopies();
        }

        // Also the ones left by a run that crashed.
        private static void DeleteOldCopies()
        {
            if (!IO.Directory.Exists(TempBase))
                return;
            foreach (var folder in IO.Directory.EnumerateDirectories(TempBase))
            {
                if (folder != TempFolder && int.TryParse(IO.Path.GetFileName(folder), out var id) && IsRunning(id))
                    continue;
                try
                {
                    ServerFiles.DeleteFolder(folder);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LoggingService.LogWarning("ServerWorkspace.DeleteOldCopies", ex.Message); // still open in Word: next start
                }
            }
        }

        private static bool IsRunning(int processId)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                using var self = Process.GetCurrentProcess();
                return process.ProcessName == self.ProcessName;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        internal static string Text(string key) => Application.Current?.TryFindResource(key) as string ?? key;
    }

    /// <summary>One signed-in connection: the files, the way to PostgreSQL and the check that the server is still there.</summary>
    public sealed class ServerSession : IDisposable
    {
        private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(10);
        private const int FoldersEvery = 6; // the list of the folders changes rarely

        private readonly AgencyServerClient _client;
        private readonly TcpListener _databaseDoor = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private ServerWorkspaceInfo _info;
        private int _hasProblem;

        private ServerSession(AgencyServerClient client, ServerWorkspaceInfo info)
        {
            _client = client;
            _info = info;
            Root = IO.Path.Combine(ServerWorkspace.BasePath, SafeName(info.Name));
            Files = new ServerFiles(client, Root, ServerWorkspace.TempFolder, ReportProblem);
        }

        public string Root { get; }
        public ServerFiles Files { get; }
        public bool CanWrite => _info.CanWrite;
        internal string? NeedsVersion => _info.NeedsVersion;
        /// <summary>Empty when the server is older than the transfer of data.</summary>
        public string ServerId => _info.Id ?? string.Empty;
        internal AgencyServerClient Client => _client;
        public ServerPerson? Person => _info.Person;
        /// <summary>False when the server is older than the tasks.</summary>
        public bool HasTasks => _info.Tasks;
        /// <summary>Empty when the server is older.</summary>
        internal string NewsChannel => _info.Db.Channel ?? string.Empty;

        /// <summary>The owner has changed what is open. The server obeys it already; here the windows learn it.</summary>
        internal async Task RenewPersonAsync(CancellationToken cancel)
        {
            _info = await _client.GetWorkspaceAsync(cancel).ConfigureAwait(false);
            await Files.RefreshAsync(cancel).ConfigureAwait(false);
        }

        /// <summary>How far the clock of this PC is behind the server; null when it is right. A few hours may be only the time zone.</summary>
        public TimeSpan? WrongClock => _client.ClockDifference.Duration() > TimeSpan.FromHours(12) ? _client.ClockDifference : null;

        /// <summary>Empty when the server is older and has only one folder.</summary>
        public string FolderId => _client.FolderId;
        public string FolderName => Folders.FirstOrDefault(folder => folder.Id == FolderId)?.Name ?? _info.Name;
        public IReadOnlyList<ServerFolder> Folders { get; private set; } = [];
        public IReadOnlyList<ServerTrashedFolder> TrashedFolders { get; private set; } = [];
        public bool HasFolders => FolderId.Length > 0;

        /// <summary>The name of the folder this PC worked with, when it is no longer on the server and another one was opened.</summary>
        public string? MissingFolder { get; private set; }

        /// <summary>Comes from any thread.</summary>
        public event Action? FoldersChanged;

        /// <summary>
        /// The server stopped answering or the sign-in ended. Raised once, until <see cref="ReconnectAsync"/> works.
        /// The argument is the resource key of the message. Comes from any thread.
        /// </summary>
        public event Action<string>? ProblemFound;

        /// <summary>Signs in and loads the list of files. The client then belongs to the session.</summary>
        /// <param name="folderId">The folder this PC worked with last time.</param>
        /// <param name="folderName">Its name: a cleared folder has another number.</param>
        /// <param name="newFolder">The name of a folder to make when the server has none. Without it nothing is made.</param>
        public static async Task<ServerSession> OpenAsync(AgencyServerClient client, string login, string password, string folderId = "", string folderName = "", string newFolder = "")
        {
            var user = await client.LoginAsync(login, password).ConfigureAwait(false);
            var list = await client.GetFoldersAsync().ConfigureAwait(false);
            if (list is { Folders.Count: 0 })
            {
                if (!user.IsOwner)
                    throw new AgencyServerException("ServerErrorNoFolderForYou");
                if (newFolder.Length == 0)
                    throw new AgencyServerException("ServerErrorNoFolder");
                await client.CreateFolderAsync(newFolder).ConfigureAwait(false);
                list = await client.GetFoldersAsync().ConfigureAwait(false);
            }
            string? missing = null;
            if (list != null)
            {
                var known = list.Folders.Find(folder => folder.Id == folderId)
                    ?? list.Folders.Find(folder => string.Equals(folder.Name, folderName, StringComparison.OrdinalIgnoreCase));
                var chosen = known ?? list.Folders.Find(folder => folder.IsFirst) ?? list.Folders.FirstOrDefault()
                    ?? throw new AgencyServerException("ServerErrorNoData");
                client.UseFolder(chosen.Id);
                missing = known == null && folderName.Length > 0 ? folderName : null;
            }
            var session = new ServerSession(client, await client.GetWorkspaceAsync().ConfigureAwait(false)) { MissingFolder = missing };
            session.Take(list);
            await session.Files.RefreshAsync().ConfigureAwait(false);
            session._databaseDoor.Start();
            _ = session.AcceptDatabaseConnectionsAsync();
            _ = session.WatchAsync();
            return session;
        }

        /// <summary>Tries again after a problem; with a password it also signs in again.</summary>
        public async Task ReconnectAsync(string login, string? password)
        {
            if (!string.IsNullOrEmpty(password))
                await _client.LoginAsync(login, password).ConfigureAwait(false);
            _info = await _client.GetWorkspaceAsync().ConfigureAwait(false);
            await Files.RefreshAsync().ConfigureAwait(false);
            Interlocked.Exchange(ref _hasProblem, 0);
        }

        /// <summary>For Npgsql: the door on this PC that leads to the PostgreSQL of the server.</summary>
        public string DatabaseConnectionString(int timeout, int commandTimeout, bool pooling, int? keepAlive) =>
            new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1",
                Port = ((IPEndPoint)_databaseDoor.LocalEndpoint).Port,
                Database = _info.Db.Database,
                Username = _info.Db.User,
                Password = _info.Db.Password,
                SslMode = SslMode.Disable, // this part never leaves the PC; the rest is protected by the web connection
                Timeout = timeout,
                CommandTimeout = commandTimeout,
                Pooling = pooling,
                KeepAlive = keepAlive ?? 0,
            }.ConnectionString;

        /// <summary>The file or folder on the server as Windows Explorer opens it. Works until the sign-out.</summary>
        public async Task<string> ExplorerPathAsync(string path)
        {
            try
            {
                return ServerExplorer.NetworkPath(_client.Address, await _client.GetExplorerFolderAsync().ConfigureAwait(false), Files.NearestPlace(path));
            }
            catch (AgencyServerException ex)
            {
                ReportProblem(ex);
                throw;
            }
        }

        /// <summary>Asks for the list again: other PCs change it too.</summary>
        public async Task RefreshFoldersAsync(CancellationToken cancel = default)
        {
            if (HasFolders)
                Take(await _client.GetFoldersAsync(cancel).ConfigureAwait(false));
        }

        private void Take(ServerFolderList? list)
        {
            if (list == null)
                return;
            Folders = list.Folders;
            TrashedFolders = list.Trash;
            FoldersChanged?.Invoke();
        }

        /// <summary>This folder was cleared from here, and the program restarts now. Until then nothing asks for a new sign-in.</summary>
        internal void Leave() => Interlocked.Exchange(ref _hasProblem, 1);

        private async Task WatchAsync()
        {
            try
            {
                for (var turn = 1; ; turn++)
                {
                    await Task.Delay(RefreshInterval, _stop.Token).ConfigureAwait(false);
                    if (Volatile.Read(ref _hasProblem) != 0)
                        continue;
                    try
                    {
                        await Files.RefreshAsync(_stop.Token).ConfigureAwait(false);
                        if (turn % FoldersEvery == 0)
                            await RefreshFoldersAsync(_stop.Token).ConfigureAwait(false);
                    }
                    catch (AgencyServerException ex)
                    {
                        ReportProblem(ex);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void ReportProblem(AgencyServerException problem)
        {
            if (_stop.IsCancellationRequested
                || !(problem.IsLoginNeeded || problem.MessageKey is "ServerErrorNoConnection" or "ServerErrorNotOurServer" or "ServerFolderGone")
                || Interlocked.Exchange(ref _hasProblem, 1) != 0)
                return;
            LoggingService.LogWarning("ServerSession", problem.MessageKey);
            ProblemFound?.Invoke(problem.MessageKey);
        }

        private async Task AcceptDatabaseConnectionsAsync()
        {
            try
            {
                while (true)
                    _ = CarryAsync(await _databaseDoor.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }

        private async Task CarryAsync(TcpClient program)
        {
            using var _ = program;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            try
            {
                program.NoDelay = true;
                using var server = await _client.OpenDatabaseAsync(stop.Token).ConfigureAwait(false);
                await using var stream = program.GetStream();
                var up = SendAsync(stream, server, stop.Token);
                var down = ReceiveAsync(server, stream, stop.Token);
                await Task.WhenAny(up, down).ConfigureAwait(false);
                await stop.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(up, down).ConfigureAwait(false);
            }
            catch (AgencyServerException ex)
            {
                ReportProblem(ex);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or WebSocketException or SocketException or ObjectDisposedException)
            {
                // One side closed. Npgsql reports it to the caller itself.
            }
        }

        private static async Task SendAsync(NetworkStream from, WebSocket to, CancellationToken cancel)
        {
            var buffer = new byte[16 * 1024];
            int count;
            while ((count = await from.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
                await to.SendAsync(buffer.AsMemory(0, count), WebSocketMessageType.Binary, true, cancel).ConfigureAwait(false);
        }

        private static async Task ReceiveAsync(WebSocket from, NetworkStream to, CancellationToken cancel)
        {
            var buffer = new byte[16 * 1024];
            while (true)
            {
                var part = await from.ReceiveAsync(buffer.AsMemory(), cancel).ConfigureAwait(false);
                if (part.MessageType == WebSocketMessageType.Close)
                    return;
                await to.WriteAsync(buffer.AsMemory(0, part.Count), cancel).ConfigureAwait(false);
            }
        }

        private static string SafeName(string name)
        {
            var safe = string.Concat(name.Select(c => IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim(' ', '.');
            return safe.Length == 0 ? "Server" : safe;
        }

        public void Dispose()
        {
            if (_stop.IsCancellationRequested)
                return;
            _stop.Cancel();
            _databaseDoor.Stop();
            NpgsqlConnection.ClearAllPools();
            try
            {
                Task.Run(_client.LogoutAsync).Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
                // The server ends the session itself after 12 hours.
            }
            _client.Dispose();
        }
    }
}
