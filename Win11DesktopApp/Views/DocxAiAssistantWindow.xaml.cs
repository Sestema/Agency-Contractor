using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.Views
{
    /// <summary>What the AI assistant needs from the Word template editor.</summary>
    public interface IDocxAiEditor
    {
        bool IsReady { get; }
        IReadOnlyList<TagEntry> Tags { get; }
        Task<byte[]?> GetDocxAsync();
        Task<string?> GetPlainTextAsync();
        Task<string> GetSelectedTextAsync();
        /// <summary>Pictures of the document as the editor shows it now, screen by screen.</summary>
        Task<IReadOnlyList<byte[]>> CapturePagesAsync();
        /// <summary>Shows a new version of the document in the editor and marks it unsaved.</summary>
        void LoadDocx(byte[] docx);
    }

    public sealed class AssistantMessage : INotifyPropertyChanged
    {
        private bool _showActions;
        public string Text { get; init; } = "";
        public bool IsUser { get; init; }
        public bool IsWarning { get; init; }
        /// <summary>The document as it was before this change, for «Undo».</summary>
        public byte[]? Before { get; init; }

        public bool ShowActions
        {
            get => _showActions;
            set { _showActions = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowActions))); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public sealed class AssistantAttachment
    {
        public string Name { get; init; } = "";
        public string MimeType { get; init; } = "";
        public byte[] Data { get; init; } = Array.Empty<byte>();
        /// <summary>A Word file is read here and sent as text.</summary>
        public string? Text { get; init; }
    }

    /// <summary>
    /// A small chat that floats over the Word template editor. The AI reads the document and changes it only
    /// through <see cref="DocxAiEditSession"/>, so the program, not the AI, keeps the text, the tags and the pictures.
    /// </summary>
    public partial class DocxAiAssistantWindow : Window
    {
        private const long MaxFileBytes = 15 * 1024 * 1024;
        private const int MaxFiles = 5;

        private readonly GeminiApiService _gemini;
        private readonly IDocxAiEditor _editor;
        private readonly ObservableCollection<AssistantMessage> _messages = new();
        private readonly ObservableCollection<AssistantAttachment> _attachments = new();
        private readonly List<(string role, string text)> _history = new();
        private CancellationTokenSource? _cts;
        private bool _busy;

        private const string SystemPrompt = """
You are the AI assistant inside the Word template editor of "Agency Contractor", an app of a Czech employment agency.
Templates are contracts and forms; ${TAG_NAME} placeholders are filled with real data later.

You change the document ONLY with the tools. The current document is given to you as numbered paragraphs P1..Pn
with their look; paragraphs in tables are shown with [table, row, cell]. Use those ids.

STRICT RULES (the program checks them and refuses a change that breaks one):
1. Never change, add, remove, translate or correct any word, number or punctuation of the existing text.
   Even if you see a mistake, do not fix it; mention it in your answer instead.
2. Never touch ${...} tags that are already there.
3. Never remove or redraw pictures, stamps, signatures or logos ([PICTURE] paragraphs).
4. Tags: use insert_tag only with tags from the catalog: to replace a placeholder (dots, underscores, blanks) or a
   concrete example value (a name, a number, a date, an address) that clearly stands for data, or with an empty
   'find' to fill an empty place: the empty cell next to a label in a table, or the end of a "label:" line.
   Never put a tag where the data is about another party (e.g. the user company vs. the agency vs. the employee):
   choose the tag whose description matches that exact place.
5. New text may come only from a file the user attached or from the user's own words, with insert_blocks.
   Copy it EXACTLY: every digit, amount, date, name and unit as written in the file. Never guess, round or
   "correct" a number. If something is unreadable, write [?] and say so. Do not add rows or values that are not in the file.
6. Do what the user asked and nothing else. If the request would break a rule, explain why instead.

DESIGN — you decide it yourself, like a good document designer:
- The goal is a clean, professional business document that is easy to read and prints well in BLACK AND WHITE.
  No colours and no shading (the program refuses them). Use weight, size, alignment, spacing, lines and tables.
  If some text is coloured, you may make it black with black_text.
- First look at the whole document (the numbered list and the screenshots) and decide what each part is: title,
  subtitle, the parties, "label: value" data, article headings, numbered clauses, plain text, notes, signatures, annexes.
- Then choose ONE look for each kind of part and give it to every part of that kind (use from/to ranges).
  The same kind of part must look the same everywhere. A few clear decisions are better than many small ones.
- Make the structure visible: headings must stand out, related lines stay together (keep_with_next), spacing is even,
  no runs of empty lines, no heading alone at the bottom of a page. Signature blocks may be formatted, never deleted.
- Tables already in the document are listed as TABLE n. Change their look with format_table: lines (often none for
  a signature block or a layout table), equal columns, cells aligned to the top or bottom so signature lines stand
  level, padding. The text in their cells is formatted with format_paragraphs as usual.
- Screenshots show how the editor draws the document, maybe only part of it. The numbered list is the source of truth
  for ids and text.

When you finish, answer briefly in the user's language: what you changed and anything the user should check.
""";

        public DocxAiAssistantWindow(GeminiApiService gemini, IDocxAiEditor editor)
        {
            _gemini = gemini;
            _editor = editor;
            InitializeComponent();
            MessagesList.ItemsSource = _messages;
            AttachmentsList.ItemsSource = _attachments;
            _messages.Add(new AssistantMessage { Text = Res("AiAsstWelcome") });
            DataObject.AddPastingHandler(InputBox, OnPaste);
            Closed += (_, _) => _cts?.Cancel();
        }

        private static string Res(string key) => Application.Current?.TryFindResource(key) as string ?? key;

        private static string ResF(string key, params object[] args)
        {
            try { return string.Format(Res(key), args); }
            catch (FormatException) { return Res(key); }
        }

        // ---------- window ----------

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
                DragMove();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Hide();

        private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
            => InputHint.Visibility = string.IsNullOrEmpty(InputBox.Text) ? Visibility.Visible : Visibility.Collapsed;

        private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            {
                e.Handled = true;
                Send_Click(sender, e);
            }
        }

        private void QuickStyle_Click(object sender, RoutedEventArgs e) => _ = SendAsync(Res("AiAsstQuickStylePrompt"));

        private void QuickTags_Click(object sender, RoutedEventArgs e) => _ = SendAsync(Res("AiAsstQuickTagsPrompt"));

        private void Send_Click(object sender, RoutedEventArgs e)
        {
            var text = InputBox.Text?.Trim() ?? "";
            if (text.Length == 0 && _attachments.Count == 0)
                return;
            _ = SendAsync(text);
        }

        // ---------- files ----------

        private void Attach_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Multiselect = true,
                Filter = "Photo, PDF, Word|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.heic;*.pdf;*.docx|*.*|*.*",
            };
            if (dialog.ShowDialog(this) == true)
                foreach (var file in dialog.FileNames)
                    AddFile(file);
        }

        private void Window_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void Window_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
                foreach (var file in files)
                    AddFile(file);
        }

        private void OnPaste(object sender, DataObjectPastingEventArgs e)
        {
            if (!Clipboard.ContainsImage())
                return;
            var image = Clipboard.GetImage();
            if (image == null)
                return;
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            AddAttachment(new AssistantAttachment { Name = "image.png", MimeType = "image/png", Data = stream.ToArray() });
            e.CancelCommand();
        }

        private void RemoveAttachment_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is AssistantAttachment attachment)
                _attachments.Remove(attachment);
        }

        private void AddFile(string path)
        {
            var name = Path.GetFileName(path);
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return;
                if (info.Length > MaxFileBytes)
                {
                    Say(ResF("AiAsstFileTooBig", name), warning: true);
                    return;
                }

                var mime = MimeOf(path);
                if (mime == null)
                {
                    Say(ResF("AiAsstFileUnsupported", name), warning: true);
                    return;
                }

                var data = File.ReadAllBytes(path);
                string? text = null;
                if (mime == "docx")
                {
                    text = DocxAiEditSession.ReadWordText(data);
                    data = Array.Empty<byte>();
                }
                AddAttachment(new AssistantAttachment { Name = name, MimeType = mime, Data = data, Text = text });
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("DocxAiAssistantWindow.AddFile", ex.Message);
                Say(ResF("AiAsstFileUnsupported", name), warning: true);
            }
        }

        private void AddAttachment(AssistantAttachment attachment)
        {
            if (_attachments.Count >= MaxFiles)
                _attachments.RemoveAt(0);
            _attachments.Add(attachment);
        }

        private static string? MimeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".gif" => "image/gif",
            ".heic" or ".heif" => "image/heic",
            ".pdf" => "application/pdf",
            ".docx" => "docx",
            _ => null,
        };

        // ---------- the conversation ----------

        private async Task SendAsync(string request)
        {
            if (_busy)
                return;
            if (!_gemini.IsConfigured)
            {
                Say(Res("AIChatNoModel"), warning: true);
                return;
            }
            if (!_editor.IsReady)
            {
                Say(Res("AiAsstNotReady"), warning: true);
                return;
            }

            var files = _attachments.ToList();
            var shown = request.Length > 0 ? request : Res("AiAsstAttach");
            if (files.Count > 0)
                shown += "\n📎 " + string.Join(", ", files.Select(f => f.Name));
            _messages.Add(new AssistantMessage { Text = shown, IsUser = true });
            InputBox.Text = "";
            _attachments.Clear();

            var thinking = new AssistantMessage { Text = Res("AiAsstThinking") };
            _messages.Add(thinking);
            ScrollToEnd();
            SetBusy(true);

            try
            {
                _cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
                var docx = await _editor.GetDocxAsync();
                var textAtStart = await _editor.GetPlainTextAsync();
                var selected = (await _editor.GetSelectedTextAsync()).Trim();
                if (docx == null || docx.Length == 0)
                {
                    Replace(thinking, Res("AiAsstNotReady"), warning: true);
                    return;
                }

                var session = new DocxAiEditSession(docx, _editor.Tags.Select(t => t.Tag));
                var screens = await _editor.CapturePagesAsync();
                var message = BuildMessage(request, session, selected, files, screens.Count);
                var media = files.Where(f => f.Data.Length > 0).Select(f => new GeminiAttachment(f.MimeType, f.Data)).ToList();
                var sent = screens.Select(s => new GeminiAttachment("image/jpeg", s)).Concat(media).ToList();

                var result = await _gemini.ChatWithToolsAsync(
                    _history.Count > 0 ? _history.ToList() : null,
                    message,
                    Tools,
                    (call, _) => Task.FromResult(session.Execute(call.Name, call.ArgumentsJson)),
                    SystemPrompt,
                    ct: _cts.Token,
                    attachments: sent,
                    maxRounds: 12);

                var answer = (result.Text ?? "").Trim();
                if (GeminiApiService.IsFailureResponse(answer) && session.PendingEdits == 0)
                {
                    Replace(thinking, answer, warning: true);
                    return;
                }

                _history.Add(("user", request.Length > 0 ? request : "(files attached)"));
                _history.Add(("model", answer.Length > 0 ? answer : "(changes made)"));
                if (_history.Count > 20)
                    _history.RemoveRange(0, _history.Count - 20);

                if (session.PendingEdits == 0)
                {
                    Replace(thinking, answer);
                    return;
                }

                var applied = session.Apply();
                if (!applied.Ok)
                {
                    Replace(thinking, Explain(applied), warning: true);
                    return;
                }

                // The user may have typed in the editor meanwhile; never overwrite that.
                var textNow = await _editor.GetPlainTextAsync();
                if (!string.Equals(textNow, textAtStart, StringComparison.Ordinal))
                {
                    Replace(thinking, Res("AiAsstChangedMeanwhile"), warning: true);
                    return;
                }

                foreach (var old in _messages.Where(m => m.ShowActions))
                    old.ShowActions = false;
                _editor.LoadDocx(applied.Docx!);

                // Second look: the AI sees the result as pictures and fixes what does not look right.
                (string Answer, IReadOnlyList<DocxAiChange> Changes)? review = null;
                if (session.Changes.Any(c => c.Kind is DocxAiChangeKind.Format or DocxAiChangeKind.Table
                        or DocxAiChangeKind.Remove or DocxAiChangeKind.Margins or DocxAiChangeKind.TableLook))
                {
                    var reviewing = new AssistantMessage { Text = Res("AiAsstReviewing") };
                    Replace(thinking, reviewing);
                    thinking = reviewing;
                    review = await ReviewAsync(_cts.Token);
                }

                var text = new StringBuilder();
                if (answer.Length > 0 && !GeminiApiService.IsFailureResponse(answer))
                    text.AppendLine(answer).AppendLine();
                text.AppendLine(Res("AiAsstApplied"));
                foreach (var change in session.Changes)
                    text.Append("• ").AppendLine(Describe(change));
                if (session.SkippedChanges.Count > 0)
                {
                    text.AppendLine().AppendLine(Res("AiAsstSkipped"));
                    foreach (var change in session.SkippedChanges)
                        text.Append("• ").AppendLine(Describe(change));
                }
                if (review is { } looked)
                {
                    text.AppendLine();
                    if (looked.Changes.Count > 0)
                    {
                        text.AppendLine(Res("AiAsstReviewFixed"));
                        foreach (var change in looked.Changes)
                            text.Append("• ").AppendLine(Describe(change));
                    }
                    if (looked.Answer.Length > 0)
                        text.AppendLine(looked.Answer);
                }
                var done = new AssistantMessage { Text = text.ToString().TrimEnd(), Before = session.Snapshot, ShowActions = true };
                Replace(thinking, done);

                if (session.HasNewContent && media.Count > 0)
                    await CheckAgainstFilesAsync(session.NewContentText, media, _cts.Token);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("DocxAiAssistantWindow.SendAsync", ex);
                Replace(thinking, $"[Error: {ex.Message}]", warning: true);
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
                SetBusy(false);
                ScrollToEnd();
            }
        }

        /// <summary>
        /// Shows the AI the document it just formatted, as pictures, and lets it correct the look once more.
        /// Only the look: no tags and no new content in this round. Returns null when nothing could be checked.
        /// </summary>
        private async Task<(string Answer, IReadOnlyList<DocxAiChange> Changes)?> ReviewAsync(CancellationToken ct)
        {
            try
            {
                if (!await WaitForEditorAsync(ct))
                    return null;
                var docx = await _editor.GetDocxAsync();
                var textBefore = await _editor.GetPlainTextAsync();
                var screens = await _editor.CapturePagesAsync();
                if (docx == null || docx.Length == 0 || screens.Count == 0)
                    return null;

                var session = new DocxAiEditSession(docx, _editor.Tags.Select(t => t.Tag));
                var message = "REVIEW ROUND. Your changes are applied. The attached images show the document now, screen by screen.\n"
                    + "Look at it critically, like a designer preparing it for print in black and white: is every kind of part "
                    + "formatted the same way, do headings stand out, is the spacing even (not cramped, not too loose), are tables "
                    + "aligned, are there leftover empty lines or a heading alone at the end of a page?\n"
                    + "If it already looks clean and consistent, answer with one short sentence in the user's language and call no tools. "
                    + "Otherwise fix it with the tools. Only the look now: no tags and no new content. The strict rules still apply.\n\n"
                    + "CURRENT DOCUMENT:\n" + session.Describe();

                var result = await _gemini.ChatWithToolsAsync(
                    _history.ToList(),
                    message,
                    ReviewTools,
                    (call, _) => Task.FromResult(session.Execute(call.Name, call.ArgumentsJson)),
                    SystemPrompt,
                    ct: ct,
                    attachments: screens.Select(s => new GeminiAttachment("image/jpeg", s)).ToList(),
                    maxRounds: 8);

                var answer = (result.Text ?? "").Trim();
                if (GeminiApiService.IsFailureResponse(answer))
                    answer = "";
                if (session.PendingEdits == 0)
                    return (answer, Array.Empty<DocxAiChange>());

                var applied = session.Apply();
                if (!applied.Ok)
                {
                    LoggingService.LogWarning("DocxAiAssistantWindow.Review", applied.Problem ?? applied.Kind.ToString());
                    return null;
                }
                if (!string.Equals(await _editor.GetPlainTextAsync(), textBefore, StringComparison.Ordinal))
                    return null;

                _editor.LoadDocx(applied.Docx!);
                return (answer, session.Changes.ToList());
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                LoggingService.LogWarning("DocxAiAssistantWindow.Review", ex.Message);
                return null;
            }
        }

        /// <summary>Waits until the editor has shown the document that was just loaded.</summary>
        private async Task<bool> WaitForEditorAsync(CancellationToken ct)
        {
            for (var i = 0; i < 100; i++)
            {
                if (_editor.IsReady)
                {
                    await Task.Delay(700, ct);
                    return _editor.IsReady;
                }
                await Task.Delay(200, ct);
            }
            return false;
        }

        private string BuildMessage(string request, DocxAiEditSession session, string selected, IReadOnlyList<AssistantAttachment> files, int screens)
        {
            var sb = new StringBuilder();
            sb.AppendLine("USER REQUEST:");
            sb.AppendLine(request.Length > 0 ? request : "Use the attached file(s) as the user expects in this document; if unclear, ask.");
            if (selected.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("The user selected this text in the editor; work only on the paragraphs that contain it unless asked otherwise:");
                sb.AppendLine(selected.Length > 3000 ? selected[..3000] : selected);
            }
            foreach (var file in files)
            {
                sb.AppendLine();
                if (file.Text != null)
                {
                    sb.AppendLine($"ATTACHED WORD FILE «{file.Name}» (its text):");
                    sb.AppendLine(file.Text);
                }
                else
                {
                    sb.AppendLine($"ATTACHED FILE «{file.Name}» ({file.MimeType}) is included with this message.");
                }
            }
            if (screens > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"SCREENSHOTS: the first {screens} image(s) show the current document in the editor, screen by screen.");
            }
            sb.AppendLine();
            sb.AppendLine("TAG CATALOG (use only these):");
            foreach (var tag in _editor.Tags)
                sb.AppendLine($"${{{tag.Tag}}} — {tag.Description}");
            sb.AppendLine();
            sb.AppendLine("CURRENT DOCUMENT:");
            sb.AppendLine(session.Describe());
            return sb.ToString();
        }

        private async Task CheckAgainstFilesAsync(string newText, IReadOnlyList<GeminiAttachment> media, CancellationToken ct)
        {
            var checking = new AssistantMessage { Text = Res("AiAsstChecking") };
            _messages.Add(checking);
            ScrollToEnd();
            try
            {
                var prompt = "Below is text that was typed from the attached file(s). Compare EVERY number, amount, date, percentage, "
                    + "name and unit with the file. Report each difference and anything in the text that is not in the file. "
                    + "Answer ONLY with JSON: {\"ok\": true|false, \"problems\": [\"short description in the language of the text\"]}.\n\nTEXT:\n" + newText;
                var raw = await _gemini.ChatWithAttachmentsAsync(prompt, media, null, ct);
                var start = raw.IndexOf('{');
                var end = raw.LastIndexOf('}');
                if (GeminiApiService.IsFailureResponse(raw) || start < 0 || end <= start)
                {
                    Replace(checking, Res("AiAsstCheckFailed"), warning: true);
                    return;
                }

                using var json = JsonDocument.Parse(raw[start..(end + 1)]);
                var problems = json.RootElement.TryGetProperty("problems", out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().Select(p => p.ToString()).Where(p => p.Trim().Length > 0).ToList()
                    : new List<string>();
                var ok = json.RootElement.TryGetProperty("ok", out var okValue) && okValue.ValueKind == JsonValueKind.True;
                if (ok && problems.Count == 0)
                    Replace(checking, Res("AiAsstCheckOk"));
                else
                    Replace(checking, Res("AiAsstCheckProblems") + "\n" + string.Join("\n", problems.Select(p => "• " + p)), warning: true);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("DocxAiAssistantWindow.CheckAgainstFiles", ex.Message);
                Replace(checking, Res("AiAsstCheckFailed"), warning: true);
            }
        }

        private static string Explain(DocxAiApplyResult result) => result.Kind switch
        {
            DocxAiProblem.TextChanged => ResF("AiAsstRefusedText", result.Was ?? "", result.Now ?? ""),
            DocxAiProblem.PictureLost => Res("AiAsstRefusedPicture"),
            DocxAiProblem.DocumentChanged => Res("AiAsstChangedMeanwhile"),
            _ => ResF("AiAsstRefusedOther", result.Problem ?? ""),
        };

        private static string Describe(DocxAiChange change)
        {
            var ids = DocxAiEditSession.Range(change.Ids, "");
            return change.Kind switch
            {
                DocxAiChangeKind.Format => ResF("AiAsstChangeFormat", ids),
                DocxAiChangeKind.Tag => ResF("AiAsstChangeTag", change.Find ?? "", change.Tag ?? "", ids),
                DocxAiChangeKind.Table => ResF("AiAsstChangeTable", ids),
                DocxAiChangeKind.Insert => ResF("AiAsstChangeInsert", change.Paragraphs, change.Tables,
                    change.Position == "start" ? Res("AiAsstWhereStart") : change.Position == "end" ? Res("AiAsstWhereEnd") : ResF("AiAsstWhereAfter", ids)),
                DocxAiChangeKind.Remove => ResF("AiAsstChangeRemove", ids),
                DocxAiChangeKind.TableLook => ResF("AiAsstChangeTableLook", ids),
                _ => Res("AiAsstChangeMargins"),
            };
        }

        private void Keep_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is AssistantMessage message)
                message.ShowActions = false;
        }

        private void Undo_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not AssistantMessage { Before: { } before } message)
                return;
            message.ShowActions = false;
            _editor.LoadDocx(before);
            Say(Res("AiAsstUndone"));
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            BtnSend.IsEnabled = !busy;
            BtnQuickStyle.IsEnabled = !busy;
            BtnQuickTags.IsEnabled = !busy;
        }

        private void Say(string text, bool warning = false)
        {
            _messages.Add(new AssistantMessage { Text = text, IsWarning = warning });
            ScrollToEnd();
        }

        private void Replace(AssistantMessage old, string text, bool warning = false)
            => Replace(old, new AssistantMessage { Text = text, IsWarning = warning });

        private void Replace(AssistantMessage old, AssistantMessage now)
        {
            var index = _messages.IndexOf(old);
            if (index >= 0) _messages[index] = now;
            else _messages.Add(now);
            ScrollToEnd();
        }

        private void ScrollToEnd()
            => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => MessagesScroll.ScrollToEnd());

        // ---------- the tools the AI may call ----------

        private static object Ids => new
        {
            type = "array",
            description = "Paragraph numbers, e.g. [4, 5, 6] for P4, P5, P6.",
            items = new { type = "integer" },
        };

        private static IReadOnlyList<GeminiFunctionTool> ReviewTools => Tools
            .Where(t => t.Name is not (DocxAiEditSession.ToolInsertTag or DocxAiEditSession.ToolInsertBlocks))
            .ToList();

        private static readonly IReadOnlyList<GeminiFunctionTool> Tools = new[]
        {
            new GeminiFunctionTool
            {
                Name = DocxAiEditSession.ToolReadDocument,
                Description = "Read the document again, or a range of paragraphs in full (long paragraphs are shortened in the overview).",
                Parameters = new { type = "object", properties = new { from = new { type = "integer" }, to = new { type = "integer" } } },
            },
            new GeminiFunctionTool
            {
                Name = DocxAiEditSession.ToolFormatParagraphs,
                Description = "Change only the look of paragraphs. Give ids or a from/to range and at least one property. Never changes text.",
                Parameters = new
                {
                    type = "object",
                    properties = new Dictionary<string, object>
                    {
                        ["ids"] = Ids,
                        ["from"] = new { type = "integer" },
                        ["to"] = new { type = "integer" },
                        ["align"] = new { type = "string", @enum = new[] { "left", "center", "right", "justify" } },
                        ["bold"] = new { type = "boolean" },
                        ["italic"] = new { type = "boolean" },
                        ["underline"] = new { type = "boolean" },
                        ["all_caps"] = new { type = "boolean" },
                        ["font_size_pt"] = new { type = "number" },
                        ["font"] = new { type = "string", description = "e.g. Arial, Calibri, Times New Roman" },
                        ["black_text"] = new { type = "boolean", description = "make coloured text black (no other colours are allowed)" },
                        ["space_before_pt"] = new { type = "number" },
                        ["space_after_pt"] = new { type = "number" },
                        ["line_spacing"] = new { type = "number", description = "1 = single, 1.15, 1.5" },
                        ["indent_left_cm"] = new { type = "number" },
                        ["first_line_cm"] = new { type = "number", description = "negative = hanging indent" },
                        ["keep_with_next"] = new { type = "boolean" },
                        ["page_break_before"] = new { type = "boolean" },
                        ["border_bottom"] = new { type = "boolean", description = "a line under the paragraph" },
                        ["trim_spaces"] = new { type = "boolean", description = "remove spaces and tabs at the start and end of the paragraph (used to push text around)" },
                    },
                },
            },
            new GeminiFunctionTool
            {
                Name = DocxAiEditSession.ToolInsertTag,
                Description = "Put a tag from the catalog into one paragraph. Three ways: (1) 'find' = a placeholder or example value copied exactly from the paragraph; it is replaced by the tag. (2) 'after' = a label copied exactly from the paragraph, e.g. 'Datum narození:'; the tag goes right after it. Use this when one paragraph holds several 'label:' lines (shown with ⏎). (3) neither: the tag goes at the END of the paragraph, e.g. an empty table cell next to a label. Call it once per tag; several tags in one paragraph are fine.",
                Parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        id = new { type = "integer", description = "paragraph number" },
                        find = new { type = "string", description = "exact text to replace, e.g. '..........' or 'Jan Novák'" },
                        after = new { type = "string", description = "exact label after which the tag goes, e.g. 'Bydliště:'" },
                        tag = new { type = "string", description = "tag name from the catalog, e.g. EMPLOYEE_FullName" },
                    },
                    required = new[] { "id", "tag" },
                },
            },
            new GeminiFunctionTool
            {
                Name = DocxAiEditSession.ToolParagraphsToTable,
                Description = "Turn consecutive 'label: value' paragraphs into a two-column table without changing text. Each paragraph becomes a row, split after the first separator.",
                Parameters = new
                {
                    type = "object",
                    properties = new Dictionary<string, object>
                    {
                        ["ids"] = Ids,
                        ["from"] = new { type = "integer" },
                        ["to"] = new { type = "integer" },
                        ["separator"] = new { type = "string", description = "':' by default, or 'tab'" },
                        ["borders"] = new { type = "boolean" },
                        ["first_column_percent"] = new { type = "number" },
                        ["bold_second_column"] = new { type = "boolean" },
                    },
                },
            },
            new GeminiFunctionTool
            {
                Name = DocxAiEditSession.ToolFormatTable,
                Description = "Change the look of a table that is already in the document (TABLE n in the list): lines, column widths, cell alignment, padding. Never changes text. Give all settings of one table in one call.",
                Parameters = new
                {
                    type = "object",
                    properties = new Dictionary<string, object>
                    {
                        ["table"] = new { type = "integer", description = "the table number n from 'TABLE n'" },
                        ["borders"] = new { type = "string", @enum = new[] { "none", "outer", "inner", "horizontal", "all" } },
                        ["equal_columns"] = new { type = "boolean" },
                        ["column_percents"] = new { type = "array", items = new { type = "number" }, description = "one width per column, adding up to 100" },
                        ["vertical_align"] = new { type = "string", @enum = new[] { "top", "center", "bottom" } },
                        ["cell_padding_pt"] = new { type = "number" },
                        ["width_percent"] = new { type = "number", description = "table width as % of the text width" },
                        ["align"] = new { type = "string", @enum = new[] { "left", "center" } },
                    },
                    required = new[] { "table" },
                },
            },
            new GeminiFunctionTool
            {
                Name = DocxAiEditSession.ToolInsertBlocks,
                Description = "Add NEW paragraphs or tables, only with text from an attached file or from the user's words, copied exactly.",
                Parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        position = new { type = "string", @enum = new[] { "after", "start", "end" } },
                        after_id = new { type = "integer" },
                        blocks = new
                        {
                            type = "array",
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    kind = new { type = "string", @enum = new[] { "paragraph", "table" } },
                                    text = new { type = "string" },
                                    bold = new { type = "boolean" },
                                    italic = new { type = "boolean" },
                                    align = new { type = "string", @enum = new[] { "left", "center", "right", "justify" } },
                                    font_size_pt = new { type = "number" },
                                    rows = new { type = "array", items = new { type = "array", items = new { type = "string" } } },
                                    header_row = new { type = "boolean" },
                                    bold_first_column = new { type = "boolean" },
                                },
                            },
                        },
                    },
                    required = new[] { "position", "blocks" },
                },
            },
            new GeminiFunctionTool
            {
                Name = DocxAiEditSession.ToolRemoveEmptyParagraphs,
                Description = "Remove EMPTY paragraphs only (extra blank lines).",
                Parameters = new { type = "object", properties = new Dictionary<string, object> { ["ids"] = Ids, ["from"] = new { type = "integer" }, ["to"] = new { type = "integer" } } },
            },
            new GeminiFunctionTool
            {
                Name = DocxAiEditSession.ToolSetPageMargins,
                Description = "Set the page margins in centimetres.",
                Parameters = new
                {
                    type = "object",
                    properties = new { top_cm = new { type = "number" }, bottom_cm = new { type = "number" }, left_cm = new { type = "number" }, right_cm = new { type = "number" } },
                },
            },
        };
    }
}
