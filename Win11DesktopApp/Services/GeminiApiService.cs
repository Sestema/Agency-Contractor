using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Win11DesktopApp.Services
{
    public sealed class GeminiFunctionTool
    {
        public string Name { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public object Parameters { get; init; } = new();
    }

    public sealed class GeminiFunctionCall
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string ArgumentsJson { get; init; } = "{}";
    }

    public sealed class GeminiToolChatResult
    {
        public string Text { get; init; } = string.Empty;
        public int ToolCallsUsed { get; init; }
    }

    /// <summary>A picture drawn by Gemini, or why there is none.</summary>
    /// <summary>A file sent along with a message: a photo, a PDF.</summary>
    public sealed record GeminiAttachment(string MimeType, byte[] Data);

    public sealed record GeminiImageResult(byte[]? Bytes, string Error)
    {
        public bool Ok => Bytes is { Length: > 0 };
        /// <summary>The key has no model that can draw.</summary>
        public const string NoImageModel = "[Error: no image model]";
    }

    public class GeminiApiService
    {
        private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(3) };
        private const string BaseUrl = "https://generativelanguage.googleapis.com/v1beta/models";
        public const string ApiKeyNotSetResponse = "[Gemini API key not set]";
        public const string ParseFailureResponse = "[Failed to parse Gemini response]";
        public const string TimeoutResponse = "[Error: Request timed out]";
        public const string NetworkErrorResponse = "[Error: Network error]";

        public static readonly string[] AvailableModels = {
            "gemini-4-neon",
            "gemini-3.8-flash",
            "gemini-3.5-flash-lite",
            "gemini-2.5-flash",
            "gemini-2.5-pro",
        };

        /// <summary>Models Google has shut down; a saved choice of one moves to this model.</summary>
        private static readonly string[] ShutDownModels = { "gemini-2.0-flash", "gemini-2.0-flash-lite" };
        public const string ReplacementModel = "gemini-3.8-flash";

        public static string NormalizeModel(string? model)
        {
            var value = model?.Trim() ?? "";
            return ShutDownModels.Contains(value, StringComparer.OrdinalIgnoreCase) ? ReplacementModel : value;
        }

        private string? _apiKey;
        private string _model = "gemini-2.5-flash";

        private bool HasOwnKey => !string.IsNullOrWhiteSpace(_apiKey);
        public bool IsConfigured => OwnersAi != null || HasOwnKey;

        /// <summary>
        /// A person with an own login on the server works with the key of the owner. The key stays on the server: the questions go
        /// through it. A key that was once typed on this PC then waits. Null for the owner, for a folder, and when this person has no AI.
        /// </summary>
        internal static AgencyServerClient? OwnersAi =>
            ServerWorkspace.Current is { Person: { HasAi: true } person } session && person.Can(ServerPerson.UseAi) && !PolicyService.IsAIDisabled ? session.Client : null;
        private const string AnyPictureModel = "picture"; // the server finds the one that can draw

        public string CurrentModel => _model;
        /// <summary>Only to give it to the agency server, when the user asks for that.</summary>
        internal string? KeyInUse => _apiKey;

        public void SetApiKey(string? key)
        {
            _apiKey = key?.Trim();
        }

        public void SetModel(string model)
        {
            if (!string.IsNullOrWhiteSpace(model))
                _model = NormalizeModel(model);
        }

        public async Task<string> ChatAsync(string message, string? systemPrompt = null, CancellationToken ct = default)
        {
            return await ChatWithHistoryAsync(null, message, systemPrompt, ct);
        }

        public async Task<string> ChatWithHistoryAsync(
            System.Collections.Generic.List<(string role, string text)>? history,
            string message, string? systemPrompt = null, CancellationToken ct = default)
        {
            if (!IsConfigured) return ApiKeyNotSetResponse;

            try
            {
                var contents = new System.Collections.Generic.List<object>();

                if (!string.IsNullOrEmpty(systemPrompt))
                {
                    contents.Add(new { role = "user", parts = new[] { new { text = $"[System instruction]: {systemPrompt}" } } });
                    contents.Add(new { role = "model", parts = new[] { new { text = "Understood. I will follow these instructions." } } });
                }

                if (history != null)
                {
                    foreach (var (role, text) in history)
                        contents.Add(new { role, parts = new[] { new { text } } });
                }

                contents.Add(new { role = "user", parts = new[] { new { text = message } } });

                var body = new { contents };
                return await SendRequest(body, ct);
            }
            catch (HttpRequestException ex)
            {
                LoggingService.LogWarning("GeminiApiService.Chat", ex.Message);
                return NetworkErrorResponse;
            }
            catch (OperationCanceledException ex)
            {
                LoggingService.LogWarning("GeminiApiService.Chat", ex.Message);
                return TimeoutResponse;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("GeminiApiService.Chat", ex);
                return $"[Error: {ex.Message}]";
            }
        }

        public async Task<string> TranscribeAudioAsync(byte[] audioBytes, string mimeType = "audio/ogg", string? modelOverride = null, CancellationToken ct = default)
        {
            if (!IsConfigured) return ApiKeyNotSetResponse;
            if (audioBytes == null || audioBytes.Length == 0) return "[Audio not found]";

            try
            {
                var base64 = Convert.ToBase64String(audioBytes);
                var body = new
                {
                    contents = new object[]
                    {
                        new
                        {
                            role = "user",
                            parts = new object[]
                            {
                                new { text = "Transcribe this voice message exactly. Return only the spoken text, in the original language, with no commentary." },
                                new { inline_data = new { mime_type = mimeType, data = base64 } }
                            }
                        }
                    },
                    generationConfig = new
                    {
                        temperature = 0.1
                    }
                };

                return await SendRequest(body, ct, modelOverride).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                LoggingService.LogWarning("GeminiApiService.TranscribeAudio", ex.Message);
                return NetworkErrorResponse;
            }
            catch (OperationCanceledException ex)
            {
                LoggingService.LogWarning("GeminiApiService.TranscribeAudio", ex.Message);
                return TimeoutResponse;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("GeminiApiService.TranscribeAudio", ex);
                return $"[Error: {ex.Message}]";
            }
        }

        public async Task<GeminiToolChatResult> ChatWithToolsAsync(
            List<(string role, string text)>? history,
            string message,
            IReadOnlyList<GeminiFunctionTool> tools,
            Func<GeminiFunctionCall, CancellationToken, Task<object>> toolExecutor,
            string? systemPrompt = null,
            string? modelOverride = null,
            CancellationToken ct = default,
            IReadOnlyList<GeminiAttachment>? attachments = null,
            int maxRounds = 6)
        {
            if (!IsConfigured)
                return new GeminiToolChatResult { Text = ApiKeyNotSetResponse };

            try
            {
                var contents = new List<object>();

                if (!string.IsNullOrWhiteSpace(systemPrompt))
                {
                    contents.Add(new { role = "user", parts = new[] { new { text = $"[System instruction]: {systemPrompt}" } } });
                    contents.Add(new { role = "model", parts = new[] { new { text = "Understood. I will follow these instructions." } } });
                }

                if (history != null)
                {
                    foreach (var (role, text) in history)
                        contents.Add(new { role, parts = new[] { new { text } } });
                }

                contents.Add(new { role = "user", parts = MessageParts(message, attachments) });

                var declarations = tools?
                    .Where(t => !string.IsNullOrWhiteSpace(t.Name))
                    .Select(t => new
                    {
                        name = t.Name,
                        description = t.Description,
                        parameters = t.Parameters
                    })
                    .ToArray() ?? Array.Empty<object>();

                var toolCount = 0;
                for (var round = 0; round < Math.Max(1, maxRounds); round++)
                {
                    var body = new
                    {
                        contents,
                        tools = declarations.Length == 0
                            ? Array.Empty<object>()
                            : new object[]
                            {
                                new
                                {
                                    functionDeclarations = declarations
                                }
                            },
                        generationConfig = new
                        {
                            temperature = 0.05,
                            topP = 0.8,
                            topK = 20
                        }
                    };

                    var rawResponse = await SendRawRequest(body, ct, modelOverride).ConfigureAwait(false);
                    if (IsFailureResponse(rawResponse))
                        return new GeminiToolChatResult { Text = rawResponse, ToolCallsUsed = toolCount };

                    using var doc = JsonDocument.Parse(rawResponse);
                    var candidate = GetFirstCandidate(doc.RootElement);
                    if (candidate == null)
                        return new GeminiToolChatResult { Text = ParseFailureResponse, ToolCallsUsed = toolCount };

                    if (!candidate.Value.TryGetProperty("content", out var contentElement))
                        return new GeminiToolChatResult { Text = ParseFailureResponse, ToolCallsUsed = toolCount };

                    var toolCalls = ExtractFunctionCalls(candidate.Value).ToList();
                    if (toolCalls.Count == 0)
                    {
                        return new GeminiToolChatResult
                        {
                            Text = ExtractText(rawResponse),
                            ToolCallsUsed = toolCount
                        };
                    }

                    contents.Add(JsonSerializer.Deserialize<object>(contentElement.GetRawText())!);

                    var toolResponseParts = new List<object>();
                    foreach (var toolCall in toolCalls)
                    {
                        var toolResult = await toolExecutor(toolCall, ct).ConfigureAwait(false);
                        toolCount++;

                        var functionResponse = new Dictionary<string, object?>
                        {
                            ["name"] = toolCall.Name,
                            ["response"] = toolResult
                        };

                        if (!string.IsNullOrWhiteSpace(toolCall.Id))
                            functionResponse["id"] = toolCall.Id;

                        toolResponseParts.Add(new Dictionary<string, object?>
                        {
                            ["functionResponse"] = functionResponse
                        });
                    }

                    contents.Add(new Dictionary<string, object?>
                    {
                        ["role"] = "user",
                        ["parts"] = toolResponseParts
                    });
                }

                return new GeminiToolChatResult
                {
                    Text = "[Error: Tool calling exceeded maximum rounds]",
                    ToolCallsUsed = toolCount
                };
            }
            catch (HttpRequestException ex)
            {
                LoggingService.LogWarning("GeminiApiService.ChatWithTools", ex.Message);
                return new GeminiToolChatResult { Text = NetworkErrorResponse };
            }
            catch (OperationCanceledException ex)
            {
                LoggingService.LogWarning("GeminiApiService.ChatWithTools", ex.Message);
                return new GeminiToolChatResult { Text = TimeoutResponse };
            }
            catch (Exception ex)
            {
                LoggingService.LogError("GeminiApiService.ChatWithTools", ex);
                return new GeminiToolChatResult { Text = $"[Error: {ex.Message}]" };
            }
        }

        private static object[] MessageParts(string message, IReadOnlyList<GeminiAttachment>? attachments)
        {
            var parts = new List<object> { new { text = message } };
            foreach (var attachment in attachments ?? Array.Empty<GeminiAttachment>())
                parts.Add(new { inline_data = new { mime_type = attachment.MimeType, data = Convert.ToBase64String(attachment.Data) } });
            return parts.ToArray();
        }

        /// <summary>One question with files (photos, PDFs), without history and tools.</summary>
        public async Task<string> ChatWithAttachmentsAsync(string message, IReadOnlyList<GeminiAttachment> attachments, string? systemPrompt = null, CancellationToken ct = default)
        {
            if (!IsConfigured) return ApiKeyNotSetResponse;
            try
            {
                var contents = new List<object>();
                if (!string.IsNullOrEmpty(systemPrompt))
                {
                    contents.Add(new { role = "user", parts = new[] { new { text = $"[System instruction]: {systemPrompt}" } } });
                    contents.Add(new { role = "model", parts = new[] { new { text = "Understood. I will follow these instructions." } } });
                }
                contents.Add(new { role = "user", parts = MessageParts(message, attachments) });
                return await SendRequest(new { contents }, ct);
            }
            catch (HttpRequestException ex)
            {
                LoggingService.LogWarning("GeminiApiService.ChatWithAttachments", ex.Message);
                return NetworkErrorResponse;
            }
            catch (OperationCanceledException ex)
            {
                LoggingService.LogWarning("GeminiApiService.ChatWithAttachments", ex.Message);
                return TimeoutResponse;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("GeminiApiService.ChatWithAttachments", ex);
                return $"[Error: {ex.Message}]";
            }
        }

        public async Task<string> ChatWithImageAsync(string imagePath, string message, string? systemPrompt = null, CancellationToken ct = default)
        {
            if (!IsConfigured) return ApiKeyNotSetResponse;
            if (!File.Exists(imagePath)) return "[Image not found]";

            try
            {
                var imageBytes = await File.ReadAllBytesAsync(imagePath, ct);
                var base64 = Convert.ToBase64String(imageBytes);
                var mimeType = GetMimeType(imagePath);

                var contents = new System.Collections.Generic.List<object>();

                if (!string.IsNullOrEmpty(systemPrompt))
                {
                    contents.Add(new { role = "user", parts = new[] { new { text = $"[System instruction]: {systemPrompt}" } } });
                    contents.Add(new { role = "model", parts = new[] { new { text = "Understood. I will follow these instructions." } } });
                }

                var prompt = string.IsNullOrWhiteSpace(message) ? "Describe this image in detail." : message;

                contents.Add(new
                {
                    role = "user",
                    parts = new object[]
                    {
                        new { text = prompt },
                        new { inline_data = new { mime_type = mimeType, data = base64 } }
                    }
                });

                var body = new { contents };
                return await SendRequest(body, ct);
            }
            catch (HttpRequestException ex)
            {
                LoggingService.LogWarning("GeminiApiService.ChatWithImage", ex.Message);
                return NetworkErrorResponse;
            }
            catch (OperationCanceledException ex)
            {
                LoggingService.LogWarning("GeminiApiService.ChatWithImage", ex.Message);
                return TimeoutResponse;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("GeminiApiService.ChatWithImage", ex);
                return $"[Error: {ex.Message}]";
            }
        }

        public async Task<string> ChatWithFileAsync(string filePath, string message, string? systemPrompt = null, CancellationToken ct = default)
        {
            if (!IsConfigured) return ApiKeyNotSetResponse;
            if (!File.Exists(filePath)) return "[File not found]";

            try
            {
                var fileBytes = await File.ReadAllBytesAsync(filePath, ct);
                var base64 = Convert.ToBase64String(fileBytes);
                var mimeType = GetMimeType(filePath);

                var contents = new System.Collections.Generic.List<object>();

                if (!string.IsNullOrEmpty(systemPrompt))
                {
                    contents.Add(new { role = "user", parts = new[] { new { text = $"[System instruction]: {systemPrompt}" } } });
                    contents.Add(new { role = "model", parts = new[] { new { text = "Understood. I will follow these instructions." } } });
                }

                var prompt = string.IsNullOrWhiteSpace(message) ? "Analyze this document in detail." : message;

                contents.Add(new
                {
                    role = "user",
                    parts = new object[]
                    {
                        new { text = prompt },
                        new { inline_data = new { mime_type = mimeType, data = base64 } }
                    }
                });

                var body = new { contents };
                return await SendRequest(body, ct);
            }
            catch (HttpRequestException ex)
            {
                LoggingService.LogWarning("GeminiApiService.ChatWithFile", ex.Message);
                return NetworkErrorResponse;
            }
            catch (OperationCanceledException ex)
            {
                LoggingService.LogWarning("GeminiApiService.ChatWithFile", ex.Message);
                return TimeoutResponse;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("GeminiApiService.ChatWithFile", ex);
                return $"[Error: {ex.Message}]";
            }
        }

        public async Task<(bool success, string message)> TestConnectionAsync(CancellationToken ct = default)
        {
            if (!IsConfigured) return (false, "API key not set");

            try
            {
                var result = await ChatAsync("Reply with exactly: OK", ct: ct);
                if (IsFailureResponse(result)) return (false, result);
                return (true, "Gemini connected: " + result.Trim());
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        private const int MaxRetries = 3;
        private static readonly int[] RetryDelaysMs = { 1000, 2000, 4000 };

        private async Task<string> SendRequest(object body, CancellationToken ct, string? modelOverride = null)
        {
            var raw = await SendRawRequest(body, ct, modelOverride).ConfigureAwait(false);
            if (IsFailureResponse(raw))
                return raw;

            return ExtractText(raw);
        }

        private async Task<string> SendRawRequest(object body, CancellationToken ct, string? modelOverride = null)
        {
            if (OwnersAi is { } server)
                return await AskOwnersAiAsync(server, body, modelOverride == AnyPictureModel, ct).ConfigureAwait(false);

            var modelName = string.IsNullOrWhiteSpace(modelOverride) ? _model : modelOverride.Trim();
            var url = $"{BaseUrl}/{modelName}:generateContent?key={_apiKey}";
            var json = JsonSerializer.Serialize(body, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

            for (int attempt = 0; attempt <= MaxRetries; attempt++)
            {
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var response = await _http.PostAsync(url, content, ct);

                const long MaxResponseBytes = 10 * 1024 * 1024; // 10 MB
                if (response.Content.Headers.ContentLength > MaxResponseBytes)
                    return "[Error: Response too large]";

                var responseText = await response.Content.ReadAsStringAsync(ct);

                if (responseText.Length > MaxResponseBytes)
                    return "[Error: Response too large]";

                if (response.IsSuccessStatusCode)
                    return responseText;

                var statusCode = (int)response.StatusCode;
                bool retryable = statusCode is 429 or 500 or 502 or 503;

                if (!retryable || attempt >= MaxRetries)
                {
                    var errorMsg = TryExtractError(responseText) ?? response.StatusCode.ToString();
                    return $"[Error: {errorMsg}]";
                }

                await Task.Delay(RetryDelaysMs[attempt], ct);
            }

            return "[Error: Max retries exceeded]";
        }

        // The server has already tried again by itself when Gemini was busy.
        internal static async Task<string> AskOwnersAiAsync(AgencyServerClient server, object body, bool isPicture, CancellationToken ct)
        {
            var json = JsonSerializer.Serialize(body, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            var (answer, problem) = await server.AskAiAsync(json, isPicture, ct).ConfigureAwait(false);
            // Some windows look for these English words to say it in their own way (VacancyAiWriter.ErrorKey).
            return problem switch
            {
                "" => answer,
                "AiSlow" => TimeoutResponse,
                "AiNetwork" => NetworkErrorResponse,
                "AiNoImage" => GeminiImageResult.NoImageModel,
                "AiRatio" => "[Error: imageConfig]",
                "AiCredits" => $"[Error: {ServerWorkspace.Text("OwnerAiCredits")} (Gemini credits are depleted)]",
                "AiQuota" => $"[Error: {ServerWorkspace.Text("OwnerAiQuota")} (Gemini quota)]",
                "AiLimit" => $"[Error: {ServerWorkspace.Text("OwnerAiLimit")} (quota)]",
                "AiKey" => $"[Error: {ServerWorkspace.Text("OwnerAiKey")} (API key)]",
                "AiOff" => $"[Error: {ServerWorkspace.Text("OwnerAiOff")}]",
                "AiTooBig" => $"[Error: {ServerWorkspace.Text("ServerErrorTooBig")}]",
                _ => $"[Error: {ServerWorkspace.Text("OwnerAiFailed")}]",
            };
        }

        private static string ExtractText(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var first = GetFirstCandidate(doc.RootElement);
                if (first == null)
                    return ParseFailureResponse;

                var parts = first.Value.GetProperty("content").GetProperty("parts");
                var sb = new StringBuilder();
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("text", out var textEl))
                        sb.Append(textEl.GetString());
                }
                return sb.ToString().Trim();
            }
            catch
            {
                return ParseFailureResponse;
            }
        }

        private static JsonElement? GetFirstCandidate(JsonElement root)
        {
            if (!root.TryGetProperty("candidates", out var candidates)
                || candidates.ValueKind != JsonValueKind.Array
                || candidates.GetArrayLength() == 0)
                return null;

            return candidates[0];
        }

        private static IEnumerable<GeminiFunctionCall> ExtractFunctionCalls(JsonElement candidate)
        {
            if (!candidate.TryGetProperty("content", out var content)
                || !content.TryGetProperty("parts", out var parts)
                || parts.ValueKind != JsonValueKind.Array)
                yield break;

            foreach (var part in parts.EnumerateArray())
            {
                if (!part.TryGetProperty("functionCall", out var functionCall))
                    continue;

                yield return new GeminiFunctionCall
                {
                    Id = functionCall.TryGetProperty("id", out var idElement) ? idElement.GetString() ?? string.Empty : string.Empty,
                    Name = functionCall.TryGetProperty("name", out var nameElement) ? nameElement.GetString() ?? string.Empty : string.Empty,
                    ArgumentsJson = functionCall.TryGetProperty("args", out var argsElement) ? argsElement.GetRawText() : "{}"
                };
            }
        }

        private string? _imageModel;

        /// <summary>
        /// Draws a picture from a text prompt. The model is picked from the models this key can use:
        /// a Gemini model with "image" in its name that supports generateContent, a "flash" one first.
        /// </summary>
        public async Task<GeminiImageResult> GenerateImageAsync(string prompt, CancellationToken ct = default)
        {
            if (!IsConfigured)
                return new GeminiImageResult(null, ApiKeyNotSetResponse);
            try
            {
                var model = OwnersAi != null ? AnyPictureModel : _imageModel ??= await FindImageModelAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(model))
                    return new GeminiImageResult(null, GeminiImageResult.NoImageModel);

                var parts = new[] { new { text = prompt } };
                object withRatio = new
                {
                    contents = new[] { new { role = "user", parts } },
                    generationConfig = new { responseModalities = new[] { "TEXT", "IMAGE" }, imageConfig = new { aspectRatio = "1:1" } }
                };
                var raw = await SendRawRequest(withRatio, ct, model).ConfigureAwait(false);
                if (IsFailureResponse(raw) && raw.Contains("imageConfig", StringComparison.OrdinalIgnoreCase))
                {
                    // Older image models do not know the aspect ratio setting: ask again without it.
                    object plain = new
                    {
                        contents = new[] { new { role = "user", parts } },
                        generationConfig = new { responseModalities = new[] { "TEXT", "IMAGE" } }
                    };
                    raw = await SendRawRequest(plain, ct, model).ConfigureAwait(false);
                }
                if (IsFailureResponse(raw))
                    return new GeminiImageResult(null, raw);

                var bytes = ExtractImage(raw);
                return bytes == null
                    ? new GeminiImageResult(null, ParseFailureResponse)
                    : new GeminiImageResult(bytes, string.Empty);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return new GeminiImageResult(null, TimeoutResponse);
            }
            catch (HttpRequestException ex)
            {
                LoggingService.LogWarning("GeminiApi.GenerateImageAsync", ex.Message);
                return new GeminiImageResult(null, NetworkErrorResponse);
            }
        }

        private async Task<string?> FindImageModelAsync(CancellationToken ct)
        {
            using var response = await _http.GetAsync($"{BaseUrl}?key={_apiKey}&pageSize=1000", ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return PickImageModel(json);
        }

        /// <summary>Chooses a drawing model from the list of models (JSON of models.list).</summary>
        internal static string? PickImageModel(string modelsJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(modelsJson);
                if (!doc.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
                    return null;
                var names = new List<string>();
                foreach (var model in models.EnumerateArray())
                {
                    var name = model.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                    if (name.StartsWith("models/", StringComparison.Ordinal))
                        name = name["models/".Length..];
                    var canGenerate = model.TryGetProperty("supportedGenerationMethods", out var methods)
                        && methods.ValueKind == JsonValueKind.Array
                        && System.Linq.Enumerable.Any(methods.EnumerateArray(), m => m.GetString() == "generateContent");
                    if (canGenerate && name.StartsWith("gemini", StringComparison.OrdinalIgnoreCase)
                        && name.Contains("image", StringComparison.OrdinalIgnoreCase))
                        names.Add(name);
                }
                return System.Linq.Enumerable.FirstOrDefault(
                    System.Linq.Enumerable.ThenBy(
                        System.Linq.Enumerable.ThenByDescending(
                            System.Linq.Enumerable.OrderByDescending(names, n => n.Contains("flash", StringComparison.OrdinalIgnoreCase)),
                            n => !n.Contains("preview", StringComparison.OrdinalIgnoreCase)),
                        n => n, StringComparer.OrdinalIgnoreCase));
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>The first picture in a generateContent answer.</summary>
        internal static byte[]? ExtractImage(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var first = GetFirstCandidate(doc.RootElement);
                if (first == null || !first.Value.TryGetProperty("content", out var content)
                    || !content.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
                    return null;
                foreach (var part in parts.EnumerateArray())
                {
                    if ((part.TryGetProperty("inlineData", out var data) || part.TryGetProperty("inline_data", out data))
                        && data.TryGetProperty("data", out var base64) && base64.GetString() is { Length: > 0 } text)
                        return Convert.FromBase64String(text);
                }
            }
            catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
            {
                LoggingService.LogWarning("GeminiApi.ExtractImage", ex.Message);
            }
            return null;
        }

        public static bool IsFailureResponse(string? response)
        {
            if (string.IsNullOrWhiteSpace(response))
                return true;

            return response.StartsWith("[Error:", StringComparison.OrdinalIgnoreCase)
                || response.StartsWith(ApiKeyNotSetResponse, StringComparison.OrdinalIgnoreCase)
                || response.StartsWith(ParseFailureResponse, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsTimeoutResponse(string? response)
            => string.Equals(response?.Trim(), TimeoutResponse, StringComparison.OrdinalIgnoreCase);

        public static bool IsNetworkErrorResponse(string? response)
            => string.Equals(response?.Trim(), NetworkErrorResponse, StringComparison.OrdinalIgnoreCase);

        private static string? TryExtractError(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("error", out var err))
                    return err.GetProperty("message").GetString();
            }
            catch (Exception ex) { LoggingService.LogWarning("GeminiApi.TryExtractError", ex.Message); }
            return null;
        }

        public static bool IsImageFile(string path)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return ext is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".webp" or ".gif";
        }

        public static bool IsDocumentFile(string path)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return ext is ".pdf" or ".xlsx" or ".docx";
        }

        private static string GetMimeType(string path)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return ext switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".heic" or ".heif" => "image/heic",
                ".bmp" => "image/bmp",
                ".webp" => "image/webp",
                ".gif" => "image/gif",
                ".ogg" => "audio/ogg",
                ".oga" => "audio/ogg",
                ".mp3" => "audio/mpeg",
                ".wav" => "audio/wav",
                ".m4a" => "audio/mp4",
                ".pdf" => "application/pdf",
                _ => "application/octet-stream"
            };
        }
    }
}
