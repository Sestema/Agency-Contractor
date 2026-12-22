using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Win11DesktopApp.Services
{
    public sealed record ServerUser(string Login, string Role, bool CanSeeDocuments, bool CanDownload, bool CanUpload, bool CanSeeSalaries, bool IsOwner);
    public sealed record ServerDatabase(string Database, string User, string Password);
    public sealed record ServerWorkspaceInfo(string Name, bool CanWrite, ServerDatabase Db, string? Id = null);
    public sealed record ServerFileHash(string P, long S, long T, string H);
    public sealed record ServerTreeEntry(string P, long S, long T);
    public sealed record ServerTree(string Version, List<ServerTreeEntry> Entries);

    /// <summary>A failed server call; <see cref="MessageKey"/> is the resource key of the text for the user.</summary>
    public sealed class AgencyServerException(string messageKey, Exception? inner = null) : Exception(messageKey, inner)
    {
        public const string LoginNeededKey = "ServerErrorSessionEnded";

        public string MessageKey { get; } = messageKey;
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
        private readonly HttpClient _http;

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

        public async Task<ServerUser> LoginAsync(string login, string password, CancellationToken cancel = default)
        {
            using var content = JsonContent.Create(new { login, password }, options: Json);
            using (await SendAsync(HttpMethod.Post, "api/login", content, isLogin: true, cancel).ConfigureAwait(false)) { }
            return await GetAsync<ServerUser>("api/me", cancel).ConfigureAwait(false);
        }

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

        public async Task LogoutAsync()
        {
            using (await SendAsync(HttpMethod.Post, "api/logout", null, isLogin: false, CancellationToken.None).ConfigureAwait(false)) { }
        }

        public async Task<ServerWorkspaceInfo> GetWorkspaceAsync(CancellationToken cancel = default)
        {
            try
            {
                return await GetAsync<ServerWorkspaceInfo>("api/workspace", cancel).ConfigureAwait(false);
            }
            catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorNoRight")
            {
                throw new AgencyServerException("ServerErrorOwnerOnly", ex);
            }
        }

        /// <summary>Null when the server still has the given version.</summary>
        public async Task<ServerTree?> GetTreeAsync(string knownVersion, CancellationToken cancel = default)
        {
            using var response = await SendAsync(HttpMethod.Get, $"api/workspace/tree?version={Uri.EscapeDataString(knownVersion)}", null, isLogin: false, cancel).ConfigureAwait(false);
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

        // These two are asked from code that reads files in the ordinary, waiting way.
        public byte[] GetWorkspaceFile(string path) => GetBytes($"api/workspace/file?path={Uri.EscapeDataString(path)}");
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

        private async Task<T> GetAsync<T>(string path, CancellationToken cancel)
        {
            using var response = await SendAsync(HttpMethod.Get, path, null, isLogin: false, cancel).ConfigureAwait(false);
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

        private byte[] GetBytes(string path) => Send(HttpMethod.Get, path, null);

        private byte[] Send(HttpMethod method, string path, HttpContent? content)
        {
            try
            {
                using var limit = new CancellationTokenSource(FileTime);
                using var request = new HttpRequestMessage(method, path) { Content = content };
                using var response = _http.Send(request, limit.Token);
                if (!response.IsSuccessStatusCode)
                    throw Failure(response.StatusCode, isLogin: false);
                using var source = response.Content.ReadAsStream();
                using var target = new MemoryStream();
                source.CopyTo(target);
                return target.ToArray();
            }
            catch (Exception ex) when (ex is HttpRequestException or ObjectDisposedException or OperationCanceledException or IOException)
            {
                throw new AgencyServerException("ServerErrorNoConnection", ex);
            }
        }

        // The whole answer is read here, so a broken connection always ends as "no connection".
        private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, bool isLogin, CancellationToken cancel)
        {
            HttpResponseMessage response;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                limit.CancelAfter(AnswerTime);
                using var request = new HttpRequestMessage(method, path) { Content = content };
                response = await _http.SendAsync(request, limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or ObjectDisposedException
                || (ex is OperationCanceledException && !cancel.IsCancellationRequested))
            {
                throw new AgencyServerException("ServerErrorNoConnection", ex);
            }

            if (response.IsSuccessStatusCode)
                return response;

            var status = response.StatusCode;
            response.Dispose();
            throw Failure(status, isLogin);
        }

        private static AgencyServerException Failure(HttpStatusCode status, bool isLogin) =>
            new(status switch
            {
                HttpStatusCode.Unauthorized => isLogin ? "ServerErrorWrongPassword" : AgencyServerException.LoginNeededKey,
                HttpStatusCode.Forbidden => "ServerErrorNoRight",
                HttpStatusCode.NotFound => isLogin ? "ServerErrorNotOurServer" : "ServerErrorNotFound",
                HttpStatusCode.Conflict => "ServerErrorChanged",
                HttpStatusCode.PreconditionFailed => "ServerErrorExists",
                HttpStatusCode.Locked => "ServerErrorFileOpen",
                HttpStatusCode.BadRequest => "ServerErrorBadName",
                HttpStatusCode.UnprocessableEntity => "ServerErrorOldPassword",
                HttpStatusCode.TooManyRequests => "ServerErrorTooManyTries",
                HttpStatusCode.ServiceUnavailable => "ServerErrorNoData",
                _ => "ServerErrorOther",
            });

        public void Dispose() => _http.Dispose();
    }
}
