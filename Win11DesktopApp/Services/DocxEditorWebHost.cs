using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Win11DesktopApp.Services
{
    public sealed class DocxEditorWebHost : IDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private const string DocumentHost = "https://app-editor.local/document/";

        private readonly Dictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
        private readonly Dictionary<int, string?[]> _saveChunks = new();
        private WebView2? _webView;
        private CoreWebView2Environment? _environment;
        private string? _editorFolder;
        private ServedDocument? _served;
        private ServedDocument? _servedImage;
        private int _nextRequestId = 1;
        private bool _ready;
        private bool _disposed;

        public event Action? Ready;
        public event Action? DocumentLoaded;
        public event Action<string>? DocumentLoadFailed;
        public event Action? DocumentChanged;
        public event Action? SaveRequested;
        /// <summary>The page asks for the agency stamp or signature ("stamp" / "signature").</summary>
        public event Action<string>? AgencyImageRequested;

        public bool IsReady => _ready;

        public async Task InitializeAsync(WebView2 webView)
        {
            _webView = webView ?? throw new ArgumentNullException(nameof(webView));

            var userData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AgencyContractor", "WebView2", "DocxEditor");
            Directory.CreateDirectory(userData);

            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: userData);
            await webView.EnsureCoreWebView2Async(environment);
            _environment = environment;

            var editorFolder = Path.Combine(AppContext.BaseDirectory, "WebPanel", "docx-editor");
            if (!File.Exists(Path.Combine(editorFolder, "index.html")))
                throw new FileNotFoundException("DOCX editor web assets were not found.", editorFolder);
            _editorFolder = editorFolder;

            var core = webView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.SetVirtualHostNameToFolderMapping(
                "app-editor.local",
                editorFolder,
                CoreWebView2HostResourceAccessKind.Allow);
            core.AddWebResourceRequestedFilter(
                DocumentHost + "*",
                CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.WebMessageReceived += OnWebMessageReceived;

            try
            {
                await core.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache);
                await core.CallDevToolsProtocolMethodAsync("Network.setCacheDisabled", "{\"cacheDisabled\":true}");
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("DocxEditorWebHost.DisableCache", ex.Message);
            }

            var indexStamp = File.GetLastWriteTimeUtc(Path.Combine(editorFolder, "index.html")).Ticks;
            core.Navigate($"https://app-editor.local/index.html?v={indexStamp}");
        }

        public void SendInit(string locale, IReadOnlyList<string> tags)
        {
            var fonts = WindowsEditorFontCatalog.Load();
            Post(new
            {
                type = "init",
                locale,
                tags,
                fonts = fonts.Select(font => new
                {
                    id = font.Id,
                    family = font.Family,
                    weight = font.Weight,
                    style = font.Style,
                    chunks = ChunkCount(font.Base64)
                })
            });

            foreach (var font in fonts)
            {
                var count = ChunkCount(font.Base64);
                for (var index = 0; index < count; index++)
                {
                    var start = index * MessageChunkChars;
                    var length = Math.Min(MessageChunkChars, font.Base64.Length - start);
                    Post(new { type = "fontChunk", id = font.Id, index, data = font.Base64.Substring(start, length) });
                }
            }
        }

        public void LoadDocument(byte[]? docxBytes)
        {
            if (docxBytes == null || docxBytes.Length == 0)
            {
                _served = null;
                LoggingService.LogWarning("DocxEditorWebHost.LoadDocument", "Refusing to open an empty document.");
                DocumentLoadFailed?.Invoke("The editor received an empty document.");
                return;
            }

            // A large postMessage is cut after the first piece. The page downloads the whole file instead.
            var copy = new byte[docxBytes.Length];
            Buffer.BlockCopy(docxBytes, 0, copy, 0, docxBytes.Length);
            var url = DocumentHost + Guid.NewGuid().ToString("N") + ".docx";
            PublishDocumentFile(url, copy);
            _served = new ServedDocument(url, copy);
            LoggingService.LogInfo("DocxEditorWebHost.LoadDocument", $"Offering {copy.Length} bytes at {url}");
            Post(new { type = "loadUrl", url, size = copy.Length });
        }

        public void InsertText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return;
            Post(new { type = "insertText", text });
        }

        /// <summary>
        /// Puts the agency picture at the caret, in front of the text. The page downloads it, like a
        /// document, because a large message would be cut.
        /// </summary>
        public void InsertAgencyImage(string kind, byte[] png, double widthPoints, double heightPoints, string title, string description)
        {
            if (png == null || png.Length == 0)
                return;
            var url = DocumentHost + Guid.NewGuid().ToString("N") + ".png";
            _servedImage = new ServedDocument(url, png);
            PublishImageFile(url, png);
            Post(new { type = "insertAgencyImage", kind, url, widthPoints, heightPoints, title, description });
        }

        public async Task<byte[]?> SaveAsync()
        {
            var result = await RequestAsync("save");
            if (result.ValueKind != JsonValueKind.String)
                return null;
            var base64 = result.GetString();
            return string.IsNullOrEmpty(base64) ? null : Convert.FromBase64String(base64);
        }

        public async Task<string?> GetPlainTextAsync()
        {
            var result = await RequestAsync("plainText");
            return result.ValueKind == JsonValueKind.String ? result.GetString() : string.Empty;
        }

        /// <summary>The text the user selected in the editor, or an empty string.</summary>
        public async Task<string> GetSelectedTextAsync()
        {
            var result = await RequestAsync("selectedText");
            return result.ValueKind == JsonValueKind.String ? result.GetString() ?? string.Empty : string.Empty;
        }

        /// <summary>
        /// Pictures of the document as the editor shows it: the editor is scrolled screen by screen and each
        /// screen is captured (at most <paramref name="maxShots"/>), then the scroll goes back where it was.
        /// </summary>
        public async Task<List<byte[]>> CapturePagesAsync(int maxShots = 6)
        {
            var shots = new List<byte[]>();
            var core = _webView?.CoreWebView2;
            if (core == null)
                return shots;

            const string FindScroller = """
                (() => {
                  let best = null, area = 0;
                  for (const e of document.querySelectorAll('*')) {
                    const s = getComputedStyle(e).overflowY;
                    if ((s === 'auto' || s === 'scroll') && e.scrollHeight > e.clientHeight + 20 && e.clientHeight > 200) {
                      const a = e.clientWidth * e.clientHeight;
                      if (a > area) { area = a; best = e; }
                    }
                  }
                  const t = best || document.scrollingElement;
                  window.__acShot = t;
                  return { top: t.scrollTop, height: t.clientHeight, total: t.scrollHeight };
                })()
                """;
            try
            {
                using var info = JsonDocument.Parse(await core.ExecuteScriptAsync(FindScroller));
                var startTop = info.RootElement.GetProperty("top").GetDouble();
                var height = Math.Max(200, info.RootElement.GetProperty("height").GetDouble());
                var total = info.RootElement.GetProperty("total").GetDouble();
                var step = height * 0.92;

                for (var i = 0; i < maxShots && i * step < total; i++)
                {
                    var top = (i * step).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    await core.ExecuteScriptAsync($"window.__acShot.scrollTop = {top};");
                    await Task.Delay(450);
                    using var stream = new MemoryStream();
                    await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, stream);
                    shots.Add(stream.ToArray());
                    if ((i + 1) * step >= total - 1)
                        break;
                }

                await core.ExecuteScriptAsync(
                    $"window.__acShot.scrollTop = {startTop.ToString(System.Globalization.CultureInfo.InvariantCulture)};");
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("DocxEditorWebHost.CapturePages", ex.Message);
            }
            return shots;
        }

        public async Task<int> ReplaceTagsAsync(IReadOnlyList<(string ContextBefore, string ReplaceWhat, string Tag)> items)
        {
            var payload = new object[items.Count];
            for (var i = 0; i < items.Count; i++)
            {
                payload[i] = new
                {
                    contextBefore = items[i].ContextBefore,
                    replaceWhat = items[i].ReplaceWhat,
                    tag = items[i].Tag
                };
            }

            var result = await RequestAsync("replaceTags", payload);
            return result.ValueKind == JsonValueKind.Number ? result.GetInt32() : 0;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            if (_webView?.CoreWebView2 != null)
            {
                _webView.CoreWebView2.WebResourceRequested -= OnWebResourceRequested;
                _webView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
            }

            _served = null;
            DeletePublishedDocuments();

            foreach (var pending in _pending.Values)
                pending.TrySetCanceled();
            _pending.Clear();
        }

        private async Task<JsonElement> RequestAsync(string op, object? items = null)
        {
            if (_webView?.CoreWebView2 == null)
                throw new InvalidOperationException("Editor web view is not initialized.");

            var id = _nextRequestId++;
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            Post(new { type = "request", id, op, items });

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(2)));
            if (completed != tcs.Task)
            {
                _pending.Remove(id);
                throw new TimeoutException("The document editor did not answer in time.");
            }

            return await tcs.Task;
        }

        private const int MessageChunkChars = 200_000;

        private static int ChunkCount(string payload) =>
            Math.Max(1, (payload.Length + MessageChunkChars - 1) / MessageChunkChars);

        private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            if (_environment == null)
                return;

            var requestUri = e.Request.Uri ?? string.Empty;
            var image = _servedImage;
            if (image != null && IsServedDocument(requestUri, image.Url))
            {
                e.Response = _environment.CreateWebResourceResponse(
                    new MemoryStream(image.Bytes, writable: false),
                    200,
                    "OK",
                    "Content-Type: image/png\r\nCache-Control: no-store");
                return;
            }

            var served = _served;
            if (served == null || !IsServedDocument(requestUri, served.Url))
            {
                e.Response = _environment.CreateWebResourceResponse(
                    new MemoryStream(Array.Empty<byte>()),
                    404,
                    "Not Found",
                    "Content-Type: text/plain\r\nCache-Control: no-store");
                LoggingService.LogWarning("DocxEditorWebHost.ServeDocument", $"Refused {requestUri}");
                return;
            }

            e.Response = _environment.CreateWebResourceResponse(
                new MemoryStream(served.Bytes, writable: false),
                200,
                "OK",
                "Content-Type: application/vnd.openxmlformats-officedocument.wordprocessingml.document\r\nCache-Control: no-store");
            LoggingService.LogInfo("DocxEditorWebHost.ServeDocument", $"Served {served.Bytes.Length} bytes.");
        }

        private void PublishDocumentFile(string url, byte[] bytes)
        {
            if (string.IsNullOrEmpty(_editorFolder))
                return;

            try
            {
                var folder = Path.Combine(_editorFolder, "document");
                Directory.CreateDirectory(folder);
                var name = url[DocumentHost.Length..];
                foreach (var old in Directory.GetFiles(folder, "*.docx"))
                {
                    if (!string.Equals(Path.GetFileName(old), name, StringComparison.OrdinalIgnoreCase))
                        File.Delete(old);
                }

                File.WriteAllBytes(Path.Combine(folder, name), bytes);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("DocxEditorWebHost.PublishDocument", ex.Message);
            }
        }

        /// <summary>
        /// The page reads files of the editor folder through the virtual host, as it does for the
        /// document, so the picture is written there too (older pictures are removed).
        /// </summary>
        private void PublishImageFile(string url, byte[] bytes)
        {
            if (string.IsNullOrEmpty(_editorFolder))
                return;

            try
            {
                var folder = Path.Combine(_editorFolder, "document");
                Directory.CreateDirectory(folder);
                var name = url[DocumentHost.Length..];
                foreach (var old in Directory.GetFiles(folder, "*.png"))
                {
                    if (!string.Equals(Path.GetFileName(old), name, StringComparison.OrdinalIgnoreCase))
                        File.Delete(old);
                }

                File.WriteAllBytes(Path.Combine(folder, name), bytes);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("DocxEditorWebHost.PublishImage", ex.Message);
            }
        }

        private void DeletePublishedDocuments()
        {
            if (string.IsNullOrEmpty(_editorFolder))
                return;

            var folder = Path.Combine(_editorFolder, "document");
            if (!Directory.Exists(folder))
                return;

            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("DocxEditorWebHost.PublishDocument", ex.Message);
            }
        }

        private static bool IsServedDocument(string requestUri, string servedUrl)
        {
            var cut = requestUri.IndexOfAny(['?', '#']);
            var path = cut >= 0 ? requestUri[..cut] : requestUri;
            return string.Equals(path, servedUrl, StringComparison.OrdinalIgnoreCase);
        }

        private sealed record ServedDocument(string Url, byte[] Bytes);

        private void Post(object message)
        {
            _webView?.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message, JsonOptions));
        }

        private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                using var document = JsonDocument.Parse(e.WebMessageAsJson);
                var root = document.RootElement;
                var type = root.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
                switch (type)
                {
                    case "ready":
                        _ready = true;
                        Ready?.Invoke();
                        break;
                    case "loaded":
                        DocumentLoaded?.Invoke();
                        break;
                    case "loadFailed":
                        var failure = root.TryGetProperty("message", out var msg) ? msg.GetString() ?? string.Empty : string.Empty;
                        LoggingService.LogWarning("DocxEditorWebHost.LoadFailed", failure);
                        DocumentLoadFailed?.Invoke(failure);
                        break;
                    case "trace":
                        LoggingService.LogInfo("DocxEditorWebHost.Trace", root.TryGetProperty("message", out var trace) ? trace.GetString() ?? string.Empty : string.Empty);
                        break;
                    case "changed":
                        DocumentChanged?.Invoke();
                        break;
                    case "saveRequested":
                        SaveRequested?.Invoke();
                        break;
                    case "agencyImageRequested":
                        AgencyImageRequested?.Invoke(root.TryGetProperty("kind", out var kindProp) ? kindProp.GetString() ?? string.Empty : string.Empty);
                        break;
                    case "response":
                        CompleteRequest(root);
                        break;
                    case "saveChunk":
                        AcceptSaveChunk(root);
                        break;
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("DocxEditorWebHost.OnWebMessageReceived", ex.Message);
            }
        }

        private void CompleteRequest(JsonElement root)
        {
            if (!root.TryGetProperty("id", out var idProp) || !_pending.Remove(idProp.GetInt32(), out var tcs))
                return;

            var ok = !root.TryGetProperty("ok", out var okProp) || okProp.GetBoolean();
            if (!ok)
            {
                var error = root.TryGetProperty("error", out var errorProp) ? errorProp.GetString() : "Editor request failed";
                tcs.TrySetException(new InvalidOperationException(error));
                return;
            }

            tcs.TrySetResult(root.TryGetProperty("result", out var result) ? result.Clone() : default);
        }

        private void AcceptSaveChunk(JsonElement root)
        {
            if (!root.TryGetProperty("id", out var idProp) || !root.TryGetProperty("index", out var indexProp) || !root.TryGetProperty("count", out var countProp))
                return;

            var id = idProp.GetInt32();
            var index = indexProp.GetInt32();
            var count = countProp.GetInt32();
            if (count <= 0 || index < 0 || index >= count || !_pending.ContainsKey(id))
                return;

            if (!_saveChunks.TryGetValue(id, out var parts) || parts.Length != count)
            {
                parts = new string?[count];
                _saveChunks[id] = parts;
            }

            parts[index] = root.TryGetProperty("data", out var dataProp) ? dataProp.GetString() ?? string.Empty : string.Empty;
            if (parts.Any(part => part == null))
                return;

            _saveChunks.Remove(id);
            if (!_pending.Remove(id, out var tcs))
                return;

            var combined = string.Concat(parts);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(combined));
            tcs.TrySetResult(json.RootElement.Clone());
        }
    }

    internal static class WindowsEditorFontCatalog
    {
        private static readonly (string FileName, string Family, int Weight, string Style)[] Faces =
        {
            ("arial.ttf", "Arial", 400, "normal"),
            ("arialbd.ttf", "Arial", 700, "normal"),
            ("ariali.ttf", "Arial", 400, "italic"),
            ("arialbi.ttf", "Arial", 700, "italic"),
            ("calibri.ttf", "Calibri", 400, "normal"),
            ("calibrib.ttf", "Calibri", 700, "normal"),
            ("calibrii.ttf", "Calibri", 400, "italic"),
            ("calibriz.ttf", "Calibri", 700, "italic"),
            ("times.ttf", "Times New Roman", 400, "normal"),
            ("timesbd.ttf", "Times New Roman", 700, "normal"),
            ("timesi.ttf", "Times New Roman", 400, "italic"),
            ("timesbi.ttf", "Times New Roman", 700, "italic"),
            ("segoeui.ttf", "Segoe UI", 400, "normal"),
            ("segoeuib.ttf", "Segoe UI", 700, "normal"),
            ("segoeuii.ttf", "Segoe UI", 400, "italic"),
            ("segoeuiz.ttf", "Segoe UI", 700, "italic"),
            ("cour.ttf", "Courier New", 400, "normal"),
            ("courbd.ttf", "Courier New", 700, "normal"),
            ("couri.ttf", "Courier New", 400, "italic"),
            ("courbi.ttf", "Courier New", 700, "italic")
        };

        public readonly record struct FontPayload(string Id, string Family, int Weight, string Style, string Base64);

        public static FontPayload[] Load()
        {
            var fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            var result = new List<FontPayload>();
            foreach (var face in Faces)
            {
                var path = Path.Combine(fontsDir, face.FileName);
                if (!File.Exists(path))
                    continue;
                result.Add(new FontPayload(
                    $"{face.Family}|{face.Weight}|{face.Style}",
                    face.Family,
                    face.Weight,
                    face.Style,
                    Convert.ToBase64String(File.ReadAllBytes(path))));
            }
            return result.ToArray();
        }
    }
}
