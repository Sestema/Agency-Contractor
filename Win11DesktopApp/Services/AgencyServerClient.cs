using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Win11DesktopApp.Services
{
    public sealed record ServerUser(string Login, string Role, bool CanSeeDocuments, bool CanDownload, bool CanUpload, bool CanSeeSalaries, bool IsOwner);
    public sealed record ServerDatabase(string Database, string User, string Password, string? Channel = null);
    /// <summary>Channel: where the open programs tell each other what has changed. Person: null for the owner. NeedsVersion: this program is too old for the server and may only look.</summary>
    public sealed record ServerWorkspaceInfo(string Name, bool CanWrite, ServerDatabase Db, string? Id = null, ServerPerson? Person = null, bool Tasks = false, string? NeedsVersion = null);
    /// <summary>Whether programs that are too old may only look, and which PCs still have such a one.</summary>
    public sealed record ServerOldPrograms(bool IsOn, string Needed, int Days, System.Collections.Generic.List<ServerOldPc> Pcs);
    public sealed record ServerOldPc(string Name, string Version, DateTime SeenAt);
    /// <summary>One agency on the server, with its own files and database. Users: who else works there now.</summary>
    public sealed record ServerFolder(string Id, string Name, int Firms, int People, bool IsFirst, IReadOnlyList<string>? Users = null);
    public sealed record ServerTrashedFolder(string Id, string Name, int Firms, int People, DateTime DeletedAt, DateTime UntilAt, int Backups = 0, bool BeforeRestore = false);
    /// <summary>A full copy of the open folder. At is in UTC.</summary>
    public sealed record ServerBackup(string Id, DateTime At, bool ByHand, int Firms, int People, long Bytes);
    public sealed record ServerBackupProblem(DateTime At, string Reason);
    /// <summary>The newest first. Firms and People: what the folder holds now.</summary>
    public sealed record ServerBackupList(int Firms, int People, ServerBackupProblem? Problem, List<ServerBackup> Backups);
    /// <summary>The AI for the phones: whether the server has a key, and how much of the day's limit is used.</summary>
    public sealed record ServerAiState(bool IsOn, int Texts, int Pictures, int TextsADay, int PicturesADay, int Documents, int DocumentsADay, int Computers = 0);
    /// <summary>A person with a phone. Lines: the folders (<see cref="ServerPhoneFolder.Line"/>), null: all. Limits: of these the ones where only some firms are open. Phones: how many are signed in. Times are in UTC.</summary>
    public sealed record ServerPhonePerson(int Id, string Name, string Login, bool IsShared, bool IsActive, string[] Rights, string[]? Lines, string Device,
        DateTime? LastSeen, bool IsOnline, int Phones, DateTime? CodeUntil, ServerPhoneLimit[]? Limits = null,
        bool OnPhone = true, bool OnPc = false, string? Pc = null, DateTime? PcSeen = null, bool IsPcOnline = false, string Icon = "");
    /// <summary>Agencies: whole ones by name, also with the firms that come later; "" are the firms without an agency. Firms: the others, by the id of the firm.</summary>
    public sealed record ServerPhoneLimit(string Line, string[] Agencies, string[] Firms);
    public sealed record ServerPhoneFirm(string Id, string Name, string Agency, bool IsHidden);
    public sealed record ServerPhoneFirms(string Line, List<ServerPhoneFirm> Firms);
    public sealed record ServerPhoneFolder(string Line, string Name);
    /// <summary>Outside: the address of the server for phones that are not at home. Now: the clock of the server. Pcs: the server also lets people in from a PC. Advances: it knows the right to add advances from a phone. Passwords: the owner may choose the password of a person.</summary>
    public sealed record ServerPhoneList(List<ServerPhonePerson> People, List<ServerPhoneFolder> Folders, string Outside, DateTime Now, bool Pcs = false, bool Advances = false, bool Passwords = false, bool Errors = false, bool Tasks = false, bool CandidateDeletes = false);
    /// <summary>The only time the password or the code is seen: the server keeps neither.</summary>
    public sealed record ServerPhoneAccess(int Id, string Login, string? Password, string? Code, DateTime? CodeUntil);
    /// <summary>Name: the person, can be empty; Pc: empty for a phone. Person: the number of an own login, the same on both devices; 0: the shared login.</summary>
    public sealed record ServerNewsPerson(string Key, string Name, string Pc, bool IsPhone, int Person = 0, string Icon = "");
    public sealed record ServerNewsAction(DateTime At, string Who, string Action, string Folder, string What, string File);
    /// <summary>Last: the number to ask from the next time. Access: see <see cref="ServerPerson"/>.</summary>
    public sealed record ServerNews(long Last, List<ServerNewsPerson> Online, List<ServerNewsAction> Actions, string? Access = null, string? Icon = null, string? Tasks = null);
    /// <summary>What went wrong here, without a name or anything typed. Ago: how many seconds ago.</summary>
    public sealed record ServerSentError(string Place, string Text, string Trace, string Version, string System, int Count, long Ago);
    /// <summary>The times are in UTC. Login: who had it; Count: how many times.</summary>
    public sealed record ServerKnownError(long Id, bool IsPhone, string Login, string Device, string System, string Version, string Place, string Text, string Trace, long Count, DateTime FirstAt, DateTime LastAt, bool IsNew);
    /// <summary>Days: how long the server keeps one after it happened last.</summary>
    public sealed record ServerErrorList(int Days, List<ServerKnownError> Errors);
    public sealed record ServerPhoneAction(DateTime At, string Action, string Folder, string What, string File);
    public sealed record ServerFolderList(List<ServerFolder> Folders, List<ServerTrashedFolder> Trash);
    public sealed record ServerFileHash(string P, long S, long T, string H);
    public sealed record ServerTreeEntry(string P, long S, long T);
    public sealed record ServerTree(string Version, List<ServerTreeEntry> Entries);

    /// <summary>A failed server call; <see cref="MessageKey"/> is the resource key of the text for the user.</summary>
    public sealed class AgencyServerException(string messageKey, Exception? inner = null) : Exception(messageKey, inner)
    {
        public const string LoginNeededKey = "ServerErrorSessionEnded";

        public string MessageKey { get; } = messageKey;
        /// <summary>Who works in the folder that cannot be changed now.</summary>
        public IReadOnlyList<string> People { get; init; } = [];
        public bool IsLoginNeeded => MessageKey == LoginNeededKey;
    }

    /// <summary>
    /// Talks to the agency server. The session and everything received live only in memory:
    /// nothing is written to this PC unless the user downloads a file.
    /// </summary>
    public sealed class AgencyServerClient : IDisposable
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private readonly CookieContainer _cookies = new();
        private static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(100);
        private static readonly TimeSpan FileTime = TimeSpan.FromMinutes(15); // a big scan over a slow line
        private static readonly TimeSpan BackupTime = TimeSpan.FromMinutes(30); // the server copies the whole folder before it answers
        private const string FolderHeader = "X-Folder";
        private const string PcHeader = "X-Pc";
        private const string VersionHeader = "X-Version";
        private const string PersonHeader = "X-Person";
        private const string NewsPath = "api/news", IconPath = "api/icon", ErrorsPath = "api/errors", TasksPath = "api/tasks", OldProgramsPath = "api/old-programs";
        private string _person = string.Empty;
        private const string UserAgent = "AgencyContractor"; // Cloudflare may refuse a program that does not say its name
        private static readonly TimeSpan LookTime = TimeSpan.FromSeconds(4);
        private static readonly TimeSpan AgainWithin = TimeSpan.FromSeconds(9); // one connection that did not come in time still gets a second chance
        private readonly HttpClient _http;
        private volatile bool _isLost;

        /// <summary>The waits before the second and the third try of a reading; a test needs none.</summary>
        internal TimeSpan[] Pauses { get; init; } = [TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1200)];

        /// <summary>
        /// A short break of the line should not be seen. Only for what changes nothing: the server may have got the first try of a change.
        /// While the server stays away, every question is asked once, so that nobody waits longer than before.
        /// </summary>
        private bool MayAskAgain(int tries, Stopwatch clock) => !_isLost && tries < Pauses.Length && clock.Elapsed < AgainWithin;

        /// <summary>Cloudflare answers instead of the server, or the server has lost its database.</summary>
        private static bool IsAway(HttpStatusCode status) =>
            status is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout or (>= (HttpStatusCode)520 and <= (HttpStatusCode)530) and not (HttpStatusCode)524;

        /// <summary>The folder of the server that every request is about. Empty with a server that has only one.</summary>
        public string FolderId { get; private set; } = string.Empty;

        /// <summary>Once, before the first question about files or the database.</summary>
        public void UseFolder(string id)
        {
            FolderId = id;
            _http.DefaultRequestHeaders.Remove(FolderHeader);
            _http.DefaultRequestHeaders.Add(FolderHeader, id);
        }

        public AgencyServerClient(Uri address, HttpMessageHandler? handler = null)
        {
            _http = new HttpClient(handler ?? new SocketsHttpHandler
            {
                AllowAutoRedirect = false, // a redirect could carry the password to another place
                AutomaticDecompression = DecompressionMethods.All,
                ConnectTimeout = TimeSpan.FromSeconds(8),
                MaxConnectionsPerServer = 6,
                CookieContainer = _cookies,
            })
            {
                BaseAddress = address,
                Timeout = Timeout.InfiniteTimeSpan, // set for every request below
            };
            _http.DefaultRequestHeaders.Add(PcHeader, Uri.EscapeDataString(Environment.MachineName));
            _http.DefaultRequestHeaders.Add(VersionHeader, Uri.EscapeDataString(AppSettingsService.CurrentAppVersion));
            _http.DefaultRequestHeaders.Add("User-Agent", UserAgent);
        }

        /// <summary>
        /// Reads what the user typed. Plain http is accepted only for the home network,
        /// because over the internet it would show the password to others.
        /// </summary>
        public static bool TryParseAddress(string? text, out Uri? address, out string errorKey)
        {
            address = null;
            errorKey = "ServerErrorAddress";
            text = text?.Trim() ?? string.Empty;
            var hasScheme = text.Contains("://", StringComparison.Ordinal);
            if (!Uri.TryCreate(hasScheme ? text : "http://" + text, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || uri.Host.Length == 0 || uri.UserInfo.Length > 0)
                return false;

            var isLocal = IsLocalHost(uri);
            if (!hasScheme && !isLocal && !Uri.TryCreate("https://" + text, UriKind.Absolute, out uri))
                return false;
            if (uri.Scheme == Uri.UriSchemeHttp && !isLocal)
            {
                errorKey = "ServerErrorNeedsHttps";
                return false;
            }

            address = new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
            errorKey = string.Empty;
            return true;
        }

        private static bool IsLocalHost(Uri uri)
        {
            if (!IPAddress.TryParse(uri.DnsSafeHost, out var ip))
                return !uri.Host.Contains('.') || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase);

            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip))
                return true;
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
                return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;

            var bytes = ip.GetAddressBytes();
            return bytes[0] == 10
                || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                || (bytes[0] == 192 && bytes[1] == 168);
        }

        /// <summary>How much the clock of the server is ahead of this PC, from its last answer.</summary>
        public TimeSpan ClockDifference { get; private set; }
        /// <summary>The clock of this PC; a test sets a wrong one.</summary>
        internal Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

        public async Task<ServerUser> LoginAsync(string login, string password, CancellationToken cancel = default)
        {
            var clock = Stopwatch.StartNew();
            for (var tries = 0; ; tries++)
            {
                try
                {
                    using var content = JsonContent.Create(new { login, password }, options: Json);
                    using (await SendAsync(HttpMethod.Post, "api/login", content, isLogin: true, cancel).ConfigureAwait(false)) { }
                    break;
                }
                catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorNoConnection" && MayAskAgain(tries, clock))
                {
                    await Task.Delay(Pauses[tries], cancel).ConfigureAwait(false);
                }
            }
            return await GetAsync<ServerUser>("api/me", cancel).ConfigureAwait(false);
        }

        /// <summary>Whether our server answers at this address. Needs no sign-in and sends nothing secret.</summary>
        public async Task<bool> IsThereAsync()
        {
            try
            {
                using var response = await SendAsync(HttpMethod.Get, "api/health", null, isLogin: false, CancellationToken.None, time: LookTime).ConfigureAwait(false);
                return Parse<Health>(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false)).Status == "ok";
            }
            catch (AgencyServerException)
            {
                return false;
            }
        }

        private sealed record Health(string? Status);

        /// <summary>This sign-in goes on; every other one with the same login ends.</summary>
        public async Task ChangeAccountAsync(string oldPassword, string newLogin, string? newPassword)
        {
            using var content = JsonContent.Create(new { oldPassword, newLogin, newPassword }, options: Json);
            try
            {
                using (await SendAsync(HttpMethod.Post, "api/account", content, isLogin: false, CancellationToken.None).ConfigureAwait(false)) { }
            }
            catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorChanged")
            {
                throw new AgencyServerException("ServerLoginTaken", ex);
            }
        }

        /// <summary>Null when the server is older and has no AI for the phones.</summary>
        public async Task<ServerAiState?> GetAiAsync(CancellationToken cancel = default)
        {
            try
            {
                return await GetAsync<ServerAiState>("api/ai", cancel).ConfigureAwait(false);
            }
            catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorNotFound")
            {
                return null;
            }
        }

        public Task<ServerAiState> GiveAiAsync(string key, string model) => ChangeAiAsync(HttpMethod.Post, new { key, model });
        public Task<ServerAiState> RemoveAiAsync() => ChangeAiAsync(HttpMethod.Delete, null);

        private async Task<ServerAiState> ChangeAiAsync(HttpMethod method, object? request)
        {
            using var content = request == null ? null : JsonContent.Create(request, options: Json);
            using var response = await SendAsync(method, "api/ai", content, isLogin: false, CancellationToken.None).ConfigureAwait(false);
            return Parse<ServerAiState>(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
        }

        private static readonly TimeSpan AiTime = TimeSpan.FromMinutes(5);
        private sealed record AiProblem(string? Problem);

        /// <summary>
        /// A question to Gemini through the server, which adds the key and the model of the owner. Either the answer as Gemini gave it,
        /// or the word of the problem (Ai.cs on the server).
        /// </summary>
        public async Task<(string Answer, string Problem)> AskAiAsync(string question, bool isPicture, CancellationToken cancel = default)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(AiTime);
            try
            {
                using var content = new StringContent(question, Encoding.UTF8, "application/json");
                using var request = Request(HttpMethod.Post, "api/ai/ask" + (isPicture ? "?picture=true" : ""), content, null);
                using var response = await _http.SendAsync(request, limit.Token).ConfigureAwait(false);
                var text = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                    return (text, string.Empty);
                return (string.Empty, response.StatusCode switch
                {
                    HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway => ProblemIn(text),
                    HttpStatusCode.Forbidden or HttpStatusCode.NotFound => "AiOff",
                    HttpStatusCode.RequestEntityTooLarge => "AiTooBig",
                    (HttpStatusCode)524 => "AiSlow",
                    _ => "AiNetwork",
                });
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                return (string.Empty, "AiSlow");
            }
            catch (Exception ex) when (ex is HttpRequestException or ObjectDisposedException or IOException)
            {
                return (string.Empty, "AiNetwork");
            }
        }

        // Cloudflare answers with a page of its own when the server is off.
        private static string ProblemIn(string text)
        {
            try
            {
                return JsonSerializer.Deserialize<AiProblem>(text, Json)?.Problem ?? "AiNetwork";
            }
            catch (JsonException)
            {
                return "AiNetwork";
            }
        }

        // ---- The people with phones ----

        /// <summary>Null: an older server without them.</summary>
        public async Task<ServerPhoneList?> GetPhonesAsync(CancellationToken cancel = default)
        {
            try
            {
                return await GetAsync<ServerPhoneList>("api/phones", cancel).ConfigureAwait(false);
            }
            catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorNotFound")
            {
                return null;
            }
        }

        /// <summary>The firms of all the folders. Null: an older server, which cannot limit them.</summary>
        public async Task<List<ServerPhoneFirms>?> GetPhoneFirmsAsync()
        {
            try
            {
                return await GetAsync<List<ServerPhoneFirms>>("api/phones/firms", CancellationToken.None).ConfigureAwait(false);
            }
            catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorNotFound")
            {
                return null;
            }
        }

        public async Task<ServerPhoneAccess> AddPhoneAsync(string name, string login, IReadOnlyList<string> rights, IReadOnlyList<string>? lines, IReadOnlyList<ServerPhoneLimit>? limits, bool onPhone = true, bool onPc = false, string? password = null) =>
            Parse<ServerPhoneAccess>(await ChangePhoneAsync(HttpMethod.Post, "", password == null ? new { name, login, rights, lines, limits, onPhone, onPc } : new { name, login, rights, lines, limits, onPhone, onPc, password }).ConfigureAwait(false));
        public Task ChangePhoneAsync(int id, string name, IReadOnlyList<string> rights, IReadOnlyList<string>? lines, IReadOnlyList<ServerPhoneLimit>? limits, bool onPhone = true, bool onPc = false) =>
            ChangePhoneAsync(HttpMethod.Post, $"/{id}", new { name, rights, lines, limits, onPhone, onPc });
        public async Task<ServerPhoneAccess> NewPhoneCodeAsync(int id) => Parse<ServerPhoneAccess>(await ChangePhoneAsync(HttpMethod.Post, $"/{id}/code", null).ConfigureAwait(false));
        public async Task<ServerPhoneAccess> NewPhonePasswordAsync(int id, string? password = null) => Parse<ServerPhoneAccess>(await ChangePhoneAsync(HttpMethod.Post, $"/{id}/password", password == null ? null : new { password }).ConfigureAwait(false));
        public Task SwitchPhoneAsync(int id, bool isOn) => ChangePhoneAsync(HttpMethod.Post, $"/{id}/{(isOn ? "on" : "off")}", null);
        public Task DeletePhoneAsync(int id) => ChangePhoneAsync(HttpMethod.Delete, $"/{id}", null);
        public Task SavePhoneOutsideAsync(string address) => ChangePhoneAsync(HttpMethod.Post, "/outside", new { address });
        public Task<List<ServerPhoneAction>> GetPhoneHistoryAsync(int id) => GetAsync<List<ServerPhoneAction>>($"api/phones/{id}/history", CancellationToken.None);

        private async Task<byte[]> ChangePhoneAsync(HttpMethod method, string path, object? request)
        {
            using var content = request == null ? null : JsonContent.Create(request, options: Json);
            using var response = await SendAsync(method, "api/phones" + path, content, isLogin: false, CancellationToken.None).ConfigureAwait(false);
            return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }

        /// <summary>Who is there now and what was changed from phones after that number. Person: who works here, for the others. Null: an older server.</summary>
        public async Task<ServerNews?> GetNewsAsync(long? after, string person, CancellationToken cancel)
        {
            _person = person;
            try
            {
                return await GetAsync<ServerNews>(after is { } number ? $"{NewsPath}?after={number}" : NewsPath, cancel).ConfigureAwait(false);
            }
            catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorNotFound")
            {
                return null;
            }
        }

        /// <summary>For the person of whom the news were asked last. Empty: without an icon again.</summary>
        public async Task SaveIconAsync(string icon)
        {
            using var content = JsonContent.Create(new { icon });
            using (await SendAsync(HttpMethod.Post, IconPath, content, isLogin: false, CancellationToken.None).ConfigureAwait(false)) { }
        }

        // ---- The tasks of the own team ----

        public Task<TaskBook> GetTasksAsync(CancellationToken cancel) => GetAsync<TaskBook>(TasksPath, cancel);

        public Task AddTaskAsync(NewTeamTask task) => PostTaskAsync(string.Empty, task);

        public Task ChangeTaskAsync(string id, TeamTaskChange change) => PostTaskAsync($"/{id}", change);

        public Task SayInTaskAsync(string id, string wordId, string text) => PostTaskAsync($"/{id}/say", new { id = wordId, text });

        public Task UnsayInTaskAsync(string id, long number) => PostTaskAsync($"/{id}/unsay", new { n = number });

        public Task TaskSeenAsync(string id, long number) => PostTaskAsync($"/{id}/seen", new { n = number });

        /// <summary>The key to put it back within two minutes; empty when that is not possible.</summary>
        public async Task<string> DeleteTaskAsync(string id) => (await PostTaskAsync($"/{id}/delete", null).ConfigureAwait(false)).Undo ?? string.Empty;

        public Task UndoTaskAsync(string key) => PostTaskAsync($"/undo/{key}", null);

        private async Task<TaskAnswer> PostTaskAsync(string path, object? what)
        {
            using var content = what == null ? null : JsonContent.Create(what, options: Json);
            using var response = await SendAsync(HttpMethod.Post, TasksPath + path, content, isLogin: false, CancellationToken.None).ConfigureAwait(false);
            return Parse<TaskAnswer>(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
        }

        private sealed record TaskAnswer(string Id, string? Undo = null);

        public Task SendErrorsAsync(IReadOnlyList<ServerSentError> errors) => PostErrorsAsync(string.Empty, errors);

        /// <summary>Only for the owner. Null: an older server.</summary>
        public async Task<ServerErrorList?> GetErrorsAsync()
        {
            try
            {
                return await GetAsync<ServerErrorList>(ErrorsPath, CancellationToken.None).ConfigureAwait(false);
            }
            catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorNotFound")
            {
                return null;
            }
        }

        /// <summary>Only for the owner. Null: an older server.</summary>
        public async Task<ServerOldPrograms?> GetOldProgramsAsync()
        {
            try
            {
                return await GetAsync<ServerOldPrograms>(OldProgramsPath, CancellationToken.None).ConfigureAwait(false);
            }
            catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorNotFound")
            {
                return null;
            }
        }

        public async Task<ServerOldPrograms> SetOldProgramsAsync(bool isOn)
        {
            using var content = JsonContent.Create(new { isOn }, options: Json);
            using var response = await SendAsync(HttpMethod.Post, OldProgramsPath, content, isLogin: false, CancellationToken.None).ConfigureAwait(false);
            return Parse<ServerOldPrograms>(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
        }

        public Task SeeErrorsAsync(IReadOnlyList<long> ids) => PostErrorsAsync("/seen", ids);

        public Task ClearErrorsAsync() => PostErrorsAsync("/clear", null);

        private async Task PostErrorsAsync(string path, object? what)
        {
            using var content = what == null ? null : JsonContent.Create(what, options: Json);
            using (await SendAsync(HttpMethod.Post, ErrorsPath + path, content, isLogin: false, CancellationToken.None).ConfigureAwait(false)) { }
        }

        public async Task LogoutAsync()
        {
            using (await SendAsync(HttpMethod.Post, "api/logout", null, isLogin: false, CancellationToken.None).ConfigureAwait(false)) { }
        }

        public async Task<ServerWorkspaceInfo> GetWorkspaceAsync(CancellationToken cancel = default, string? folderId = null)
        {
            try
            {
                return await GetAsync<ServerWorkspaceInfo>("api/workspace", cancel, folderId).ConfigureAwait(false);
            }
            catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorNoRight")
            {
                throw new AgencyServerException("ServerErrorOwnerOnly", ex);
            }
        }

        /// <summary>Null when the server is older and has only one folder.</summary>
        public async Task<ServerFolderList?> GetFoldersAsync(CancellationToken cancel = default)
        {
            try
            {
                return await GetAsync<ServerFolderList>("api/folders", cancel).ConfigureAwait(false);
            }
            catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorNotFound")
            {
                return null;
            }
            catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorNoRight")
            {
                throw new AgencyServerException("ServerErrorOwnerOnly", ex);
            }
        }

        // Each gives the number of the folder after it: a cleared folder gets a new one.
        public Task<string> CreateFolderAsync(string name) => ChangeFolderAsync("api/folders", new { name });
        public Task<string> RenameFolderAsync(string id, string name) => ChangeFolderAsync($"api/folders/{id}/rename", new { name });
        public Task<string> RestoreFolderAsync(string id) => ChangeFolderAsync($"api/folders/{id}/restore", new { });
        public Task<string> ClearFolderAsync(string id, string name, string password) => ChangeFolderAsync($"api/folders/{id}/clear", new { name, password });
        public Task<string> DeleteFolderAsync(string id, string name, string password) => ChangeFolderAsync($"api/folders/{id}/delete", new { name, password });
        public Task<string> PurgeFolderAsync(string id, string name, string password, bool backups = false) => ChangeFolderAsync($"api/folders/{id}/purge", new { name, password, backups });

        /// <summary>The copies of the open folder. Null when the server is older and makes none.</summary>
        public async Task<ServerBackupList?> GetBackupsAsync(CancellationToken cancel = default)
        {
            try
            {
                return await GetAsync<ServerBackupList>(BackupsPath, cancel).ConfigureAwait(false);
            }
            catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorNotFound")
            {
                return null;
            }
        }

        public Task<string> MakeBackupAsync() => ChangeFolderAsync(BackupsPath, new { }, BackupTime);

        /// <summary>Everything in the open folder is replaced. Gives its new number.</summary>
        public Task<string> RestoreBackupAsync(string backupId, string password) => ChangeFolderAsync(BackupsPath + "/restore", new { id = backupId, password }, BackupTime);

        private const string BackupsPath = "api/workspace/backups";

        private async Task<string> ChangeFolderAsync(string path, object request, TimeSpan? time = null)
        {
            using var content = JsonContent.Create(request, options: Json);
            try
            {
                using var response = await SendAsync(HttpMethod.Post, path, content, isLogin: false, CancellationToken.None, time: time).ConfigureAwait(false);
                return Parse<ChangedFolder>(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false)).Id;
            }
            catch (AgencyServerException ex)
            {
                var key = ex.MessageKey switch
                {
                    "ServerErrorChanged" => "ServerFolderInUseFmt",
                    "ServerErrorExists" => "ServerFolderTaken",
                    "ServerErrorBadName" => "ServerFolderBadName",
                    "ServerErrorOldPassword" => "ServerFolderWrongPassword",
                    "ServerErrorNotFound" => time == null ? "ServerFolderNotFound" : "ServerBackupNotFound",
                    "ServerErrorNoSpace" when time == null => "ServerErrorOther", // too many folders
                    _ => ex.MessageKey,
                };
                if (key == ex.MessageKey)
                    throw;
                throw new AgencyServerException(key, ex) { People = ex.People };
            }
        }

        private sealed record ChangedFolder(string Id);
        private sealed record FolderUsers(List<string>? People);

        /// <summary>Null when the server still has the given version.</summary>
        public async Task<ServerTree?> GetTreeAsync(string knownVersion, CancellationToken cancel = default, string? folderId = null)
        {
            using var response = await SendAsync(HttpMethod.Get, $"api/workspace/tree?version={Uri.EscapeDataString(knownVersion)}", null, isLogin: false, cancel, folderId).ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.NoContent
                ? null
                : Parse<ServerTree>(await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false));
        }

        /// <summary>Many small files in one answer.</summary>
        public async Task<List<(string Path, byte[] Bytes)>> GetBundleAsync(IEnumerable<string> paths, CancellationToken cancel = default)
        {
            using var content = JsonContent.Create(paths, options: Json);
            using var response = await SendAsync(HttpMethod.Post, "api/workspace/bundle", content, isLogin: false, cancel).ConfigureAwait(false);
            using var zip = new ZipArchive(await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false), ZipArchiveMode.Read);
            var files = new List<(string, byte[])>();
            foreach (var entry in zip.Entries)
            {
                using var source = entry.Open();
                using var target = new MemoryStream();
                source.CopyTo(target);
                files.Add((entry.FullName, target.ToArray()));
            }
            return files;
        }

        public Uri Address => _http.BaseAddress!;

        /// <summary>The part of the address under which Windows Explorer sees the workspace while this sign-in lasts.</summary>
        public async Task<string> GetExplorerFolderAsync(CancellationToken cancel = default)
        {
            using var response = await SendAsync(HttpMethod.Post, "api/workspace/explorer", null, isLogin: false, cancel).ConfigureAwait(false);
            return Parse<ExplorerFolder>(await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false)).Path;
        }

        private sealed record ExplorerFolder(string Path);

        /// <summary>The server moves the employee itself: a person does not see everything that has to go along. Gives the new place.</summary>
        public async Task<string> ArchiveAsync(string id, string firm, string startDate, string endDate) => await MoveEmployeeAsync("archive", new { id, archive = new { firm, startDate, endDate } }).ConfigureAwait(false);
        public async Task<string> RestoreAsync(string id, string firm, string position, string positionNumber, string workAddress, string startDate, string contractSignDate) =>
            await MoveEmployeeAsync("restore", new { id, restore = new { firm, position, positionNumber, workAddress, startDate, contractSignDate } }).ConfigureAwait(false);

        private async Task<string> MoveEmployeeAsync(string what, object request)
        {
            using var content = JsonContent.Create(request, options: Json);
            using var response = await SendAsync(HttpMethod.Post, "api/workspace/" + what, content, isLogin: false, CancellationToken.None).ConfigureAwait(false);
            return Parse<ExplorerFolder>(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false)).Path;
        }

        internal byte[] GetFirmCards() => GetBytes("api/workspace/firms");

        // These two are asked from code that reads files in the ordinary, waiting way.
        public byte[] GetWorkspaceFile(string path, string? folderId = null) => GetBytes($"api/workspace/file?path={Uri.EscapeDataString(path)}", folderId);
        public byte[] GetThumbnail(string path, int width) => GetBytes($"api/workspace/thumbnail?path={Uri.EscapeDataString(path)}&width={width}");

        /// <summary>Saves a file in one step. <paramref name="expected"/>: the version the program knows, "none" for a new file, null for any.</summary>
        /// <param name="changedUtc">The time the file keeps on the server; without it, now.</param>
        public ServerTreeEntry SaveFile(string path, byte[] bytes, string? expected, DateTime? changedUtc = null)
        {
            var address = $"api/workspace/file?path={Uri.EscapeDataString(path)}" + (expected == null ? "" : "&expected=" + expected)
                + (changedUtc is { } time ? "&changed=" + time.Ticks : "");
            return Parse<ServerTreeEntry>(Send(HttpMethod.Put, address, new ByteArrayContent(bytes)));
        }

        public ServerTreeEntry AppendFile(string path, byte[] bytes) =>
            Parse<ServerTreeEntry>(Send(HttpMethod.Put, $"api/workspace/file?append=true&path={Uri.EscapeDataString(path)}", new ByteArrayContent(bytes)));

        public ServerTreeEntry CreateFolder(string path) => Parse<ServerTreeEntry>(Change(new { action = "folder", path }));
        public ServerTreeEntry Move(string path, string target, bool overwrite) => Parse<ServerTreeEntry>(Change(new { action = "move", path, target, overwrite }));
        public ServerTreeEntry Copy(string path, string target, bool overwrite) => Parse<ServerTreeEntry>(Change(new { action = "copy", path, target, overwrite }));
        public void Delete(string path, bool recursive, string? expected = null) => Change(new { action = "delete", path, recursive, expected });

        /// <summary>What is inside the files, without loading them.</summary>
        public async Task<List<ServerFileHash>> GetHashesAsync(IEnumerable<string> paths, CancellationToken cancel)
        {
            using var content = JsonContent.Create(paths, options: Json);
            using var response = await SendAsync(HttpMethod.Post, "api/workspace/hashes", content, isLogin: false, cancel).ConfigureAwait(false);
            return Parse<List<ServerFileHash>>(await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false));
        }

        private byte[] Change(object change) => Send(HttpMethod.Post, "api/workspace/change", new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(change, Json))
        {
            Headers = { ContentType = new("application/json") },
        });

        /// <summary>One connection to the PostgreSQL of the server, inside the web connection.</summary>
        public async Task<WebSocket> OpenDatabaseAsync(CancellationToken cancel)
        {
            var socket = new ClientWebSocket();
            socket.Options.Cookies = _cookies;
            socket.Options.CollectHttpResponseDetails = true;
            socket.Options.SetRequestHeader("User-Agent", UserAgent);
            socket.Options.SetRequestHeader(PcHeader, Uri.EscapeDataString(Environment.MachineName));
            if (FolderId.Length > 0)
                socket.Options.SetRequestHeader(FolderHeader, FolderId);
            var address = new UriBuilder(new Uri(_http.BaseAddress!, "api/db"));
            address.Scheme = address.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
            try
            {
                await socket.ConnectAsync(address.Uri, cancel).ConfigureAwait(false);
                return socket;
            }
            catch (WebSocketException ex)
            {
                var status = socket.HttpStatusCode;
                socket.Dispose();
                throw status == 0 ? new AgencyServerException("ServerErrorNoConnection", ex) : Failure(status, isLogin: false);
            }
        }

        private async Task<T> GetAsync<T>(string path, CancellationToken cancel, string? folderId = null)
        {
            using var response = await SendAsync(HttpMethod.Get, path, null, isLogin: false, cancel, folderId).ConfigureAwait(false);
            return Parse<T>(await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false));
        }

        private static T Parse<T>(byte[] bytes)
        {
            try
            {
                return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new AgencyServerException("ServerErrorNotOurServer");
            }
            catch (JsonException ex)
            {
                throw new AgencyServerException("ServerErrorNotOurServer", ex);
            }
        }

        private byte[] GetBytes(string path, string? folderId = null) => Send(HttpMethod.Get, path, null, folderId);

        private byte[] Send(HttpMethod method, string path, HttpContent? content, string? folderId = null)
        {
            var clock = Stopwatch.StartNew();
            for (var tries = 0; ; tries++)
            {
                try
                {
                    using var limit = new CancellationTokenSource(FileTime);
                    using var request = Request(method, path, content, folderId);
                    using var response = _http.Send(request, limit.Token);
                    if (!IsAway(response.StatusCode))
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            _isLost = false;
                            throw Failure(response.StatusCode, isLogin: false);
                        }
                        using var source = response.Content.ReadAsStream();
                        using var target = new MemoryStream();
                        source.CopyTo(target);
                        _isLost = false;
                        return target.ToArray();
                    }
                    if (method != HttpMethod.Get || !MayAskAgain(tries, clock))
                    {
                        _isLost |= method == HttpMethod.Get;
                        throw Failure(response.StatusCode, isLogin: false);
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or ObjectDisposedException or OperationCanceledException or IOException)
                {
                    if (method != HttpMethod.Get || ex is ObjectDisposedException || !MayAskAgain(tries, clock))
                    {
                        _isLost |= method == HttpMethod.Get;
                        throw new AgencyServerException("ServerErrorNoConnection", ex);
                    }
                }
                Thread.Sleep(Pauses[tries]);
            }
        }

        // The whole answer is read here, so a broken connection always ends as "no connection".
        /// <param name="folderId">Only for this request: another folder of the server than the open one.</param>
        private HttpRequestMessage Request(HttpMethod method, string path, HttpContent? content, string? folderId)
        {
            var request = new HttpRequestMessage(method, path) { Content = content };
            if (folderId != null)
                request.Headers.Add(FolderHeader, folderId); // goes instead of the one that is set for all
            if (_person.Length > 0 && (path.StartsWith(NewsPath, StringComparison.Ordinal) || path.StartsWith(TasksPath, StringComparison.Ordinal) || path == IconPath))
                request.Headers.Add(PersonHeader, Uri.EscapeDataString(_person));
            return request;
        }

        private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, bool isLogin, CancellationToken cancel, string? folderId = null, TimeSpan? time = null)
        {
            HttpResponseMessage response;
            var clock = Stopwatch.StartNew();
            var isReading = method == HttpMethod.Get && time == null; // with its own time it only looks whether the server is there
            for (var tries = 0; ; tries++)
            {
                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    limit.CancelAfter(time ?? AnswerTime);
                    using var request = Request(method, path, content, folderId);
                    response = await _http.SendAsync(request, limit.Token).ConfigureAwait(false);
                    if (!IsAway(response.StatusCode))
                    {
                        _isLost = false;
                        break;
                    }
                    if (!isReading || !MayAskAgain(tries, clock))
                    {
                        _isLost |= isReading;
                        break;
                    }
                    response.Dispose();
                }
                catch (Exception ex) when (ex is HttpRequestException or ObjectDisposedException
                    || (ex is OperationCanceledException && !cancel.IsCancellationRequested))
                {
                    if (!isReading || ex is ObjectDisposedException || !MayAskAgain(tries, clock))
                    {
                        _isLost |= isReading;
                        throw new AgencyServerException("ServerErrorNoConnection", ex);
                    }
                }
                await Task.Delay(Pauses[tries], cancel).ConfigureAwait(false);
            }

            if (response.IsSuccessStatusCode)
            {
                if (response.Headers.Date is { } serverTime)
                    ClockDifference = serverTime - Now();
                return response;
            }

            using (response)
            {
                var people = response.StatusCode == HttpStatusCode.Conflict && (path.StartsWith("api/folders", StringComparison.Ordinal) || path.StartsWith(BackupsPath, StringComparison.Ordinal))
                    ? Parse<FolderUsers>(await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false)).People
                    : null;
                throw Failure(response.StatusCode, isLogin, people);
            }
        }

        private static AgencyServerException Failure(HttpStatusCode status, bool isLogin, IReadOnlyList<string>? people = null) =>
            new(status switch
            {
                HttpStatusCode.Unauthorized => isLogin ? "ServerErrorWrongPassword" : AgencyServerException.LoginNeededKey,
                HttpStatusCode.Forbidden => isLogin ? "ServerErrorNotOnPc" : "ServerErrorNoRight",
                HttpStatusCode.NotFound => isLogin ? "ServerErrorNotOurServer" : "ServerErrorNotFound",
                HttpStatusCode.Conflict => "ServerErrorChanged",
                HttpStatusCode.Gone => "ServerFolderGone",
                HttpStatusCode.PreconditionFailed => "ServerErrorExists",
                HttpStatusCode.Locked => "ServerErrorFileOpen",
                HttpStatusCode.BadRequest => "ServerErrorBadName",
                HttpStatusCode.UnprocessableEntity => "ServerErrorOldPassword",
                HttpStatusCode.FailedDependency => "ServerBackupDamaged",
                HttpStatusCode.InsufficientStorage => "ServerErrorNoSpace",
                HttpStatusCode.TooManyRequests => "ServerErrorTooManyTries",
                HttpStatusCode.ServiceUnavailable => "ServerErrorNoData",
                HttpStatusCode.RequestEntityTooLarge => "ServerErrorTooBig",
                // Cloudflare answers instead of a server that is off or has no internet; 524 is a server that still works on it.
                (HttpStatusCode)524 => "ServerErrorSlow",
                HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout or (>= (HttpStatusCode)520 and <= (HttpStatusCode)530) => "ServerErrorNoConnection",
                _ => "ServerErrorOther",
            })
            { People = people ?? [] };

        public void Dispose() => _http.Dispose();
    }
}
