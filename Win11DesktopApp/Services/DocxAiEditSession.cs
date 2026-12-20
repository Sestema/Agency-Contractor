using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace Win11DesktopApp.Services
{
    /// <summary>
    /// The AI assistant of the Word template editor edits a document only through these commands.
    /// Each command is checked when the AI gives it, all of them are applied together to a copy of the
    /// document, and the result is refused unless the old text, the tags and the pictures are all still there.
    /// The commands cannot rewrite text: formatting, tables and removing empty lines keep every letter,
    /// a tag replaces only the words the AI names, and new content (from a photo or a PDF) is added as new
    /// blocks that the user sees.
    /// </summary>
    public sealed class DocxAiEditSession
    {
        public const string ToolReadDocument = "read_document";
        public const string ToolFormatParagraphs = "format_paragraphs";
        public const string ToolInsertTag = "insert_tag";
        public const string ToolParagraphsToTable = "paragraphs_to_table";
        public const string ToolFormatTable = "format_table";
        public const string ToolInsertBlocks = "insert_blocks";
        public const string ToolRemoveEmptyParagraphs = "remove_empty_paragraphs";
        public const string ToolSetPageMargins = "set_page_margins";

        private const int TwipsPerCm = 567;
        private static readonly Regex TagPattern = new(@"\$\{([^}]*)\}", RegexOptions.Compiled);

        private readonly byte[] _snapshot;
        private readonly HashSet<string> _tags;
        private readonly List<ParagraphInfo> _paragraphs;
        private readonly int _graphics;
        private readonly List<TableInfo> _tables;
        private readonly List<Edit> _edits = new();
        private readonly List<Edit> _skipped = new();

        public DocxAiEditSession(byte[] docx, IEnumerable<string> tagCatalog)
        {
            _snapshot = docx ?? throw new ArgumentNullException(nameof(docx));
            _tags = new HashSet<string>(tagCatalog.Select(BareTag).Where(t => t.Length > 0), StringComparer.Ordinal);
            using var stream = new MemoryStream(_snapshot, writable: false);
            using var document = WordprocessingDocument.Open(stream, false);
            var body = document.MainDocumentPart?.Document?.Body ?? throw new InvalidDataException("The document has no body.");
            var paragraphs = Paragraphs(body);
            _paragraphs = paragraphs.Select(ParagraphInfo.Read).ToList();
            _graphics = CountGraphics(body);
            _tables = TableInfo.ReadAll(body, paragraphs);
        }

        public byte[] Snapshot => _snapshot;
        public int PendingEdits => _edits.Count;
        public bool HasNewContent => _edits.Any(e => e is InsertEdit);

        /// <summary>Everything the AI and the user should know about a pending change, one line each.</summary>
        public IReadOnlyList<string> Summary => _edits.Select(e => e.Summary).ToList();

        /// <summary>The same, for the user's language.</summary>
        public IReadOnlyList<DocxAiChange> Changes => _edits.Select(e => e.Change).ToList();

        /// <summary>Changes left out by <see cref="Apply"/> because they would have changed the text.</summary>
        public IReadOnlyList<DocxAiChange> SkippedChanges => _skipped.Select(e => e.Change).ToList();

        /// <summary>The text of the new blocks, for the second check against the attached file.</summary>
        public string NewContentText => string.Join("\n", _edits.OfType<InsertEdit>().SelectMany(e => e.Blocks).Select(b => b.PlainText));

        public void ClearEdits() => _edits.Clear();

        /// <summary>The document as the AI reads it: numbered paragraphs with their look and where they are.</summary>
        public string Describe(int maxChars = 60000)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Paragraphs: {_paragraphs.Count}. Pictures/stamps: {_graphics}. Tables: {_tables.Count}. Ids are P1..P{_paragraphs.Count}.");
            var tableStarts = _tables.Where(t => t.FirstId > 0).ToLookup(t => t.FirstId);
            for (var i = 0; i < _paragraphs.Count; i++)
            {
                foreach (var table in tableStarts[i + 1])
                    sb.AppendLine(table.Describe());
                var p = _paragraphs[i];
                var line = new StringBuilder($"P{i + 1}");
                if (p.Location.Length > 0) line.Append(' ').Append(p.Location);
                if (p.Look.Length > 0) line.Append(" [").Append(p.Look).Append(']');
                if (p.HasGraphic) line.Append(" [PICTURE]");
                line.Append(": ").Append(p.Text.Trim().Length == 0 ? "(empty)" : Shorten(OneLine(p.Text), 500));
                if (sb.Length + line.Length > maxChars)
                {
                    sb.AppendLine($"... (the document continues to P{_paragraphs.Count}; ask for a range with from/to)");
                    break;
                }
                sb.AppendLine(line.ToString());
            }
            return sb.ToString();
        }

        public string Describe(int from, int to)
        {
            var sb = new StringBuilder();
            for (var i = Math.Max(1, from); i <= Math.Min(_paragraphs.Count, to); i++)
            {
                var p = _paragraphs[i - 1];
                sb.Append('P').Append(i).Append(p.Location.Length > 0 ? " " + p.Location : "")
                  .Append(p.Look.Length > 0 ? $" [{p.Look}]" : "").Append(p.HasGraphic ? " [PICTURE]" : "")
                  .Append(": ").AppendLine(p.Text.Trim().Length == 0 ? "(empty)" : OneLine(p.Text));
            }
            return sb.ToString();
        }

        /// <summary>Runs one tool call of the AI. Edits are only checked and queued here, not applied.</summary>
        public object Execute(string tool, string argumentsJson)
        {
            try
            {
                using var json = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
                var args = json.RootElement;
                if (tool == ToolReadDocument)
                {
                    var from = Int(args, "from");
                    var to = Int(args, "to");
                    return new { ok = true, document = from != null || to != null ? Describe(from ?? 1, to ?? _paragraphs.Count) : Describe() };
                }

                Edit edit = tool switch
                {
                    ToolFormatParagraphs => ParseFormat(args),
                    ToolInsertTag => ParseTag(args),
                    ToolParagraphsToTable => ParseTable(args),
                    ToolFormatTable => ParseTableLook(args),
                    ToolInsertBlocks => ParseInsert(args),
                    ToolRemoveEmptyParagraphs => ParseRemove(args),
                    ToolSetPageMargins => ParseMargins(args),
                    _ => throw new EditRefused($"Unknown tool '{tool}'."),
                };
                CheckConflicts(edit);
                _edits.Add(edit);
                return new { ok = true, queued = edit.Summary, note = "Queued. It is applied when you finish; the program checks that no text, tag or picture was lost." };
            }
            catch (EditRefused refused)
            {
                return new { ok = false, error = refused.Message };
            }
            catch (JsonException ex)
            {
                return new { ok = false, error = "Arguments are not valid JSON: " + ex.Message };
            }
        }

        /// <summary>
        /// Applies all queued edits to a copy of the snapshot. Returns the new document only when every
        /// old letter, tag and picture is still there; otherwise the reason, and the snapshot stays as it was.
        /// </summary>
        public DocxAiApplyResult Apply()
        {
            _skipped.Clear();
            if (_edits.Count == 0)
                return DocxAiApplyResult.Failed(DocxAiProblem.Other, "Nothing to change.");

            var all = ApplyEdits(_edits);
            if (all.Ok || all.Kind == DocxAiProblem.DocumentChanged || _edits.Count == 1)
                return all;

            // One wrong change must not throw away the good ones: keep every change that passes the check on its own
            // together with those kept before it, and tell which ones were left out.
            var kept = new List<Edit>();
            foreach (var edit in _edits)
            {
                if (ApplyEdits(kept.Append(edit).ToList()).Ok) kept.Add(edit);
                else _skipped.Add(edit);
            }
            if (kept.Count == 0)
            {
                _skipped.Clear();
                return all;
            }
            var result = ApplyEdits(kept);
            if (!result.Ok)
            {
                _skipped.Clear();
                return all;
            }
            _edits.Clear();
            _edits.AddRange(kept);
            return result;
        }

        private DocxAiApplyResult ApplyEdits(List<Edit> edits)
        {

            try
            {
                using var stream = new MemoryStream();
                stream.Write(_snapshot, 0, _snapshot.Length);
                stream.Position = 0;
                using (var document = WordprocessingDocument.Open(stream, true))
                {
                    var body = document.MainDocumentPart!.Document!.Body!;
                    var paragraphs = Paragraphs(body);
                    if (paragraphs.Count != _paragraphs.Count)
                        return DocxAiApplyResult.Failed(DocxAiProblem.DocumentChanged, "The document changed while the AI was working.");

                    // Existing tables are found before new ones are made, so the numbers the AI saw still match.
                    var tables = body.Descendants<Table>().ToList();
                    if (tables.Count != _tables.Count)
                        return DocxAiApplyResult.Failed(DocxAiProblem.DocumentChanged, "The document changed while the AI was working.");
                    var created = new HashSet<OpenXmlElement>();
                    var replacedBy = new Dictionary<Paragraph, OpenXmlElement>();
                    var textWidth = TextWidth(body);

                    foreach (var edit in edits.OfType<FormatEdit>())
                        foreach (var id in edit.Ids)
                        {
                            edit.Apply(paragraphs[id - 1]);
                            // Spaces and tabs at the ends only push text around; no letter is touched.
                            if (edit.TrimSpaces == true)
                            {
                                TrimLeadingSpaces(paragraphs[id - 1]);
                                TrimTrailingSpaces(paragraphs[id - 1]);
                            }
                        }
                    foreach (var edit in edits.OfType<TableLookEdit>())
                        edit.Apply(tables[edit.Table - 1], textWidth);
                    // Several tags in one paragraph: from the end backwards, so the places found earlier stay right.
                    // Tags put at the same place go in in reverse, so they end up in the order they were asked for.
                    foreach (var (edit, _) in edits.OfType<TagEdit>().Select((e, order) => (e, order))
                                 .OrderBy(x => x.e.Id).ThenByDescending(x => x.e.Start).ThenByDescending(x => x.order))
                    {
                        var paragraph = paragraphs[edit.Id - 1];
                        if (edit.Find.Length > 0)
                            ReplaceRange(paragraph, edit.Start, edit.Find.Length, "${" + edit.Tag + "}");
                        else
                        {
                            var text = _paragraphs[edit.Id - 1].Text;
                            var space = edit.Start > 0 && !char.IsWhiteSpace(text[edit.Start - 1]);
                            if (Pieces(paragraph).Any(piece => piece.node is Text))
                                ReplaceRange(paragraph, edit.Start, 0, (space ? " " : "") + "${" + edit.Tag + "}");
                            else
                                AppendTag(paragraph, edit.Tag, false);
                        }
                    }
                    foreach (var edit in edits.OfType<TableEdit>())
                        edit.Apply(edit.Ids.Select(id => paragraphs[id - 1]).ToList(), textWidth, replacedBy);
                    foreach (var edit in edits.OfType<InsertEdit>())
                        edit.Apply(body, edit.AfterId is int after ? paragraphs[after - 1] : null, replacedBy, textWidth, created);
                    foreach (var edit in edits.OfType<RemoveEdit>())
                        foreach (var id in edit.Ids)
                            paragraphs[id - 1].Remove();
                    foreach (var edit in edits.OfType<MarginsEdit>())
                        edit.Apply(body);

                    var problem = Verify(body, created, edits);
                    if (problem != null)
                        return problem;
                    document.Save();
                }
                return DocxAiApplyResult.Done(stream.ToArray());
            }
            catch (Exception ex)
            {
                LoggingService.LogError("DocxAiEditSession.Apply", ex);
                return DocxAiApplyResult.Failed(DocxAiProblem.Other, ex.Message);
            }
        }

        /// <summary>The rules, checked on the finished document and not on the AI's word.</summary>
        private DocxAiApplyResult? Verify(Body body, HashSet<OpenXmlElement> created, List<Edit> edits)
        {
            var expected = new StringBuilder();
            var tagEdits = edits.OfType<TagEdit>().Select((e, order) => (e, order)).ToLookup(x => x.e.Id);
            for (var i = 0; i < _paragraphs.Count; i++)
            {
                var text = _paragraphs[i].Text;
                // Tags added at the same end go in the order they were asked for.
                foreach (var (edit, _) in tagEdits[i + 1].OrderByDescending(x => x.e.Start).ThenByDescending(x => x.order))
                    text = text.Remove(edit.Start, edit.Find.Length).Insert(edit.Start, "${" + edit.Tag + "}");
                expected.Append(text).Append('\n');
            }

            var actual = new StringBuilder();
            foreach (var paragraph in Paragraphs(body))
            {
                if (created.Contains(paragraph) || paragraph.Ancestors().Any(created.Contains))
                    continue;
                actual.Append(ParagraphText(paragraph)).Append('\n');
            }

            var before = WithoutSpaces(expected.ToString());
            var after = WithoutSpaces(actual.ToString());
            if (before != after)
            {
                var at = 0;
                while (at < before.Length && at < after.Length && before[at] == after[at]) at++;
                var was = before.Substring(Math.Max(0, at - 30), Math.Min(60, before.Length - Math.Max(0, at - 30)));
                var now = after.Substring(Math.Max(0, at - 30), Math.Min(60, after.Length - Math.Max(0, at - 30)));
                return DocxAiApplyResult.Failed(DocxAiProblem.TextChanged, $"The text would change (was «{was}», would be «{now}»).", was, now);
            }

            var pictures = CountGraphics(body);
            if (pictures != _graphics)
                return DocxAiApplyResult.Failed(DocxAiProblem.PictureLost, $"A picture or stamp would be lost ({_graphics} before, {pictures} after).");
            return null;
        }

        private void CheckConflicts(Edit edit)
        {
            var tableIds = _edits.OfType<TableEdit>().SelectMany(e => e.Ids).ToHashSet();
            var removed = _edits.OfType<RemoveEdit>().SelectMany(e => e.Ids).ToHashSet();
            switch (edit)
            {
                case TableEdit table when table.Ids.Any(tableIds.Contains):
                    throw new EditRefused("Some of these paragraphs are already in another table edit.");
                case TableEdit table when table.Ids.Any(removed.Contains):
                case RemoveEdit remove when remove.Ids.Any(tableIds.Contains):
                    throw new EditRefused("A paragraph cannot be removed and put in a table at once.");
                case TagEdit tag when _edits.OfType<TagEdit>().Any(t => t.Id == tag.Id && t.Start < tag.Start + tag.Find.Length && tag.Start < t.Start + t.Find.Length):
                    throw new EditRefused("This text already gets another tag.");
                case RemoveEdit remove when remove.Ids.Any(id => _edits.OfType<TagEdit>().Any(t => t.Id == id)):
                    throw new EditRefused("A paragraph with a tag cannot be removed.");
                case TableLookEdit look when _edits.OfType<TableLookEdit>().Any(t => t.Table == look.Table):
                    throw new EditRefused($"Table {look.Table} is already being formatted; give all its settings in one call.");
            }
        }

        // ---------- parsing and checks of each command ----------

        private FormatEdit ParseFormat(JsonElement args)
        {
            var ids = Ids(args);
            var edit = new FormatEdit(ids)
            {
                Align = Str(args, "align")?.ToLowerInvariant(),
                Bold = Bool(args, "bold"),
                Italic = Bool(args, "italic"),
                Underline = Bool(args, "underline"),
                Caps = Bool(args, "all_caps"),
                FontSizePt = Num(args, "font_size_pt"),
                Font = Str(args, "font"),
                // Documents stay black and white: the only colour change allowed is back to black.
                Color = Bool(args, "black_text") == true ? "auto" : null,
                SpaceBeforePt = Num(args, "space_before_pt"),
                SpaceAfterPt = Num(args, "space_after_pt"),
                LineSpacing = Num(args, "line_spacing"),
                IndentLeftCm = Num(args, "indent_left_cm"),
                FirstLineCm = Num(args, "first_line_cm"),
                KeepWithNext = Bool(args, "keep_with_next"),
                PageBreakBefore = Bool(args, "page_break_before"),
                BorderBottom = Bool(args, "border_bottom"),
                TrimSpaces = Bool(args, "trim_spaces"),
            };
            if (edit.Align != null && edit.Align is not ("left" or "center" or "right" or "justify"))
                throw new EditRefused("align must be left, center, right or justify.");
            if (edit.FontSizePt is < 6 or > 40) throw new EditRefused("font_size_pt must be 6..40.");
            if (args.TryGetProperty("color", out _) || args.TryGetProperty("shading", out _))
                throw new EditRefused("Colours are not used: the documents are black and white. Use bold, size, spacing and lines instead.");
            if (edit.SpaceBeforePt is < 0 or > 72 || edit.SpaceAfterPt is < 0 or > 72) throw new EditRefused("Spacing must be 0..72 pt.");
            if (edit.LineSpacing is < 0.8 or > 3) throw new EditRefused("line_spacing must be 0.8..3.");
            if (edit.IndentLeftCm is < 0 or > 10 || edit.FirstLineCm is < -5 or > 5) throw new EditRefused("Indents are out of range.");
            if (edit.Font != null && (edit.Font.Length > 40 || edit.Font.Any(char.IsControl))) throw new EditRefused("Bad font name.");
            if (!edit.ChangesSomething) throw new EditRefused("Give at least one formatting property.");
            return edit;
        }

        private TagEdit ParseTag(JsonElement args)
        {
            var id = Int(args, "id") ?? throw new EditRefused("id is required.");
            CheckId(id);
            // The AI sees a tab as ⇥ and a line break as ⏎; it may copy them.
            static string? Real(string? s) => s?.Replace("⏎", "\n").Replace("⇥", "\t");
            var find = Real(Str(args, "find")) ?? "";
            var after = Real(Str(args, "after"))?.TrimEnd('\n');
            var tag = BareTag(Str(args, "tag") ?? "");
            if (!_tags.Contains(tag))
                throw new EditRefused($"Tag '{tag}' is not in the catalog. Use only tags from the catalog given to you.");
            if (find.Length > 80)
                throw new EditRefused("find must be at most 80 characters: the exact placeholder or value the tag replaces.");
            var text = _paragraphs[id - 1].Text;
            if (find.Length == 0)
            {
                // No placeholder: the tag goes right after a label ('after'), or at the end of the paragraph,
                // e.g. into an empty table cell.
                if (_paragraphs[id - 1].HasGraphic) throw new EditRefused($"P{id} holds a picture or stamp.");
                if (text.Contains("${" + tag + "}", StringComparison.Ordinal) || _edits.OfType<TagEdit>().Any(e => e.Id == id && e.Tag == tag))
                    throw new EditRefused($"P{id} already has ${{{tag}}}.");
                if (!string.IsNullOrEmpty(after))
                {
                    var at = FindOutsideTags(text, after);
                    if (at < 0)
                        throw new EditRefused($"P{id} does not contain «{after}». Copy the label exactly, e.g. 'Datum narození:'. A line break inside a paragraph is not part of the text.");
                    return new TagEdit(id, "", tag, at + after.Length);
                }
                return new TagEdit(id, "", tag, text.TrimEnd().Length);
            }
            var start = FindOutsideTags(text, find);
            if (start < 0)
                throw new EditRefused($"P{id} does not contain «{find}» outside existing tags. Copy it exactly from the paragraph.");
            return new TagEdit(id, find, tag, start);
        }

        private TableEdit ParseTable(JsonElement args)
        {
            var ids = Ids(args);
            if (ids.Count < 1 || ids.Count > 60) throw new EditRefused("A table takes 1..60 paragraphs.");
            for (var i = 0; i < ids.Count; i++)
            {
                var p = _paragraphs[ids[i] - 1];
                if (p.HasGraphic) throw new EditRefused($"P{ids[i]} holds a picture or stamp; it must stay as it is.");
                if (p.HasSectionBreak) throw new EditRefused($"P{ids[i]} ends a page section.");
                if (i > 0 && (p.Parent != _paragraphs[ids[i - 1] - 1].Parent || p.Position != _paragraphs[ids[i - 1] - 1].Position + 1))
                    throw new EditRefused("The paragraphs of a table must follow each other directly (no gaps, same place).");
            }
            var separator = Str(args, "separator") ?? ":";
            if (separator.Length is 0 or > 3) throw new EditRefused("separator must be 1..3 characters, or 'tab'.");
            var first = Num(args, "first_column_percent") ?? 40;
            if (first is < 15 or > 85) throw new EditRefused("first_column_percent must be 15..85.");
            return new TableEdit(ids, separator == "tab" ? "\t" : separator, Bool(args, "borders") ?? true, (int)first,
                Bool(args, "bold_second_column") ?? false, shadeFirst: false);
        }

        private InsertEdit ParseInsert(JsonElement args)
        {
            var position = (Str(args, "position") ?? "after").ToLowerInvariant();
            int? after = null;
            if (position == "after")
            {
                after = Int(args, "after_id") ?? throw new EditRefused("after_id is required for position 'after'.");
                CheckId(after.Value);
            }
            else if (position is not ("start" or "end"))
                throw new EditRefused("position must be after, start or end.");

            if (!args.TryGetProperty("blocks", out var blocksJson) || blocksJson.ValueKind != JsonValueKind.Array || blocksJson.GetArrayLength() == 0)
                throw new EditRefused("blocks must be a non-empty array.");
            var blocks = new List<NewBlock>();
            foreach (var b in blocksJson.EnumerateArray())
            {
                var kind = (Str(b, "kind") ?? "paragraph").ToLowerInvariant();
                NewBlock block;
                if (kind == "table")
                {
                    if (!b.TryGetProperty("rows", out var rowsJson) || rowsJson.ValueKind != JsonValueKind.Array || rowsJson.GetArrayLength() == 0)
                        throw new EditRefused("A table block needs rows: [[cell, cell], ...].");
                    var rows = rowsJson.EnumerateArray().Select(r => r.ValueKind == JsonValueKind.Array
                        ? r.EnumerateArray().Select(c => c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : c.ToString()).ToList()
                        : new List<string> { r.ToString() }).ToList();
                    if (rows.Count > 80 || rows.Any(r => r.Count is 0 or > 8)) throw new EditRefused("A table may have up to 80 rows and 1..8 cells per row.");
                    block = new NewBlock { Rows = rows, HeaderRow = Bool(b, "header_row") ?? false, BoldFirstColumn = Bool(b, "bold_first_column") ?? false };
                }
                else
                {
                    block = new NewBlock
                    {
                        Text = Str(b, "text") ?? "",
                        Bold = Bool(b, "bold") ?? false,
                        Italic = Bool(b, "italic") ?? false,
                        Align = Str(b, "align")?.ToLowerInvariant(),
                        FontSizePt = Num(b, "font_size_pt"),
                    };
                    if (block.Align != null && block.Align is not ("left" or "center" or "right" or "justify")) throw new EditRefused("align must be left, center, right or justify.");
                    if (block.FontSizePt is < 6 or > 40) throw new EditRefused("font_size_pt must be 6..40.");
                }
                foreach (Match m in TagPattern.Matches(block.PlainText))
                    if (!_tags.Contains(m.Groups[1].Value))
                        throw new EditRefused($"Tag '{m.Groups[1].Value}' is not in the catalog.");
                if (block.PlainText.Any(c => char.IsControl(c) && c is not '\n' and not '\t'))
                    throw new EditRefused("The text has control characters.");
                blocks.Add(block);
            }
            if (blocks.Sum(b => b.PlainText.Length) > 20000) throw new EditRefused("Too much new text in one call (max 20000 characters).");
            return new InsertEdit(position, after, blocks);
        }

        private RemoveEdit ParseRemove(JsonElement args)
        {
            var ids = Ids(args);
            foreach (var id in ids)
            {
                var p = _paragraphs[id - 1];
                if (p.Text.Trim().Length > 0) throw new EditRefused($"P{id} is not empty; only empty paragraphs can be removed.");
                if (p.HasGraphic) throw new EditRefused($"P{id} holds a picture or stamp.");
                if (p.HasSectionBreak) throw new EditRefused($"P{id} ends a page section.");
                if (p.IsOnlyInCell) throw new EditRefused($"P{id} is the only paragraph of a table cell.");
            }
            return new RemoveEdit(ids);
        }

        private TableLookEdit ParseTableLook(JsonElement args)
        {
            var number = Int(args, "table") ?? throw new EditRefused("table (its number) is required.");
            if (number < 1 || number > _tables.Count) throw new EditRefused($"There is no table {number}; the document has {_tables.Count}.");
            var info = _tables[number - 1];
            var edit = new TableLookEdit(number, info.FirstId > 0 ? info.FirstId : 0)
            {
                Borders = Str(args, "borders")?.ToLowerInvariant(),
                EqualColumns = Bool(args, "equal_columns") == true,
                VerticalAlign = Str(args, "vertical_align")?.ToLowerInvariant(),
                PaddingPt = Num(args, "cell_padding_pt"),
                WidthPercent = Num(args, "width_percent"),
                Align = Str(args, "align")?.ToLowerInvariant(),
            };
            if (args.TryGetProperty("column_percents", out var columns) && columns.ValueKind == JsonValueKind.Array)
                edit.ColumnPercents = columns.EnumerateArray().Select(c => c.ValueKind == JsonValueKind.Number ? c.GetDouble() : 0).ToList();

            if (edit.Borders != null && edit.Borders is not ("none" or "outer" or "inner" or "all" or "horizontal"))
                throw new EditRefused("borders must be none, outer, inner, horizontal or all.");
            if (edit.VerticalAlign != null && edit.VerticalAlign is not ("top" or "center" or "bottom"))
                throw new EditRefused("vertical_align must be top, center or bottom.");
            if (edit.Align != null && edit.Align is not ("left" or "center"))
                throw new EditRefused("align must be left or center.");
            if (edit.PaddingPt is < 0 or > 20) throw new EditRefused("cell_padding_pt must be 0..20.");
            if (edit.WidthPercent is < 30 or > 100) throw new EditRefused("width_percent must be 30..100.");
            if (edit.ColumnPercents != null)
            {
                if (edit.ColumnPercents.Count != info.Columns)
                    throw new EditRefused($"Table {number} has {info.Columns} columns; give {info.Columns} column_percents.");
                if (edit.ColumnPercents.Any(p => p is < 5 or > 95) || Math.Abs(edit.ColumnPercents.Sum() - 100) > 3)
                    throw new EditRefused("column_percents must each be 5..95 and add up to 100.");
            }
            if (edit.EqualColumns && edit.ColumnPercents != null) throw new EditRefused("Give equal_columns or column_percents, not both.");
            if (args.TryGetProperty("shading", out _) || args.TryGetProperty("color", out _))
                throw new EditRefused("Colours are not used: the documents are black and white.");
            if (!edit.ChangesSomething) throw new EditRefused("Give at least one table setting.");
            return edit;
        }

        private MarginsEdit ParseMargins(JsonElement args)
        {
            var edit = new MarginsEdit(Num(args, "top_cm"), Num(args, "bottom_cm"), Num(args, "left_cm"), Num(args, "right_cm"));
            foreach (var value in new[] { edit.Top, edit.Bottom, edit.Left, edit.Right })
                if (value is < 0.5 or > 5) throw new EditRefused("Margins must be 0.5..5 cm.");
            if (edit.Top == null && edit.Bottom == null && edit.Left == null && edit.Right == null)
                throw new EditRefused("Give at least one margin.");
            return edit;
        }

        private List<int> Ids(JsonElement args)
        {
            var ids = new List<int>();
            if (args.TryGetProperty("ids", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var item in list.EnumerateArray())
                    ids.Add(item.ValueKind == JsonValueKind.Number ? item.GetInt32() : ParseId(item.GetString()));
            var from = Int(args, "from");
            var to = Int(args, "to");
            if (from != null || to != null)
            {
                var a = from ?? 1;
                var b = to ?? _paragraphs.Count;
                if (b - a > 5000) throw new EditRefused("Range is too large.");
                for (var i = a; i <= b; i++) ids.Add(i);
            }
            ids = ids.Distinct().OrderBy(i => i).ToList();
            if (ids.Count == 0) throw new EditRefused("Give paragraph ids (ids: [3, 4]) or a range (from, to).");
            foreach (var id in ids) CheckId(id);
            return ids;
        }

        private static int ParseId(string? value)
        {
            var digits = (value ?? "").TrimStart('P', 'p');
            return int.TryParse(digits, out var id) ? id : throw new EditRefused($"Bad paragraph id '{value}'.");
        }

        private void CheckId(int id)
        {
            if (id < 1 || id > _paragraphs.Count)
                throw new EditRefused($"P{id} does not exist; the document has P1..P{_paragraphs.Count}.");
        }

        // ---------- the commands ----------

        private abstract class Edit
        {
            public abstract string Summary { get; }
            public abstract DocxAiChange Change { get; }
        }

        private sealed class FormatEdit : Edit
        {
            public FormatEdit(List<int> ids) => Ids = ids;
            public List<int> Ids { get; }
            public string? Align, Font, Color;
            public bool? Bold, Italic, Underline, Caps, KeepWithNext, PageBreakBefore, BorderBottom, TrimSpaces;
            public double? FontSizePt, SpaceBeforePt, SpaceAfterPt, LineSpacing, IndentLeftCm, FirstLineCm;

            public bool ChangesSomething => Align != null || Font != null || Color != null || Bold != null || Italic != null || Underline != null
                || Caps != null || KeepWithNext != null || PageBreakBefore != null || BorderBottom != null || FontSizePt != null
                || SpaceBeforePt != null || SpaceAfterPt != null || LineSpacing != null || IndentLeftCm != null || FirstLineCm != null
                || TrimSpaces == true;

            public override string Summary => $"format {Range(Ids)}";
            public override DocxAiChange Change => new(DocxAiChangeKind.Format, Ids);

            public void Apply(Paragraph paragraph)
            {
                var pPr = paragraph.ParagraphProperties ??= new ParagraphProperties();
                if (Align != null)
                    pPr.Justification = new Justification { Val = Align switch { "center" => JustificationValues.Center, "right" => JustificationValues.Right, "justify" => JustificationValues.Both, _ => JustificationValues.Left } };
                if (SpaceBeforePt != null || SpaceAfterPt != null || LineSpacing != null)
                {
                    var spacing = pPr.SpacingBetweenLines ??= new SpacingBetweenLines();
                    if (SpaceBeforePt is double before) { spacing.Before = Twips(before * 20); spacing.BeforeAutoSpacing = null; }
                    if (SpaceAfterPt is double after) { spacing.After = Twips(after * 20); spacing.AfterAutoSpacing = null; }
                    if (LineSpacing is double line) { spacing.Line = Twips(line * 240); spacing.LineRule = LineSpacingRuleValues.Auto; }
                }
                if (IndentLeftCm != null || FirstLineCm != null)
                {
                    var indent = pPr.Indentation ??= new Indentation();
                    if (IndentLeftCm is double left) { indent.Left = Twips(left * TwipsPerCm); indent.Start = null; }
                    if (FirstLineCm is double first)
                    {
                        indent.FirstLine = first >= 0 ? Twips(first * TwipsPerCm) : null;
                        indent.Hanging = first < 0 ? Twips(-first * TwipsPerCm) : null;
                    }
                }
                if (KeepWithNext != null) pPr.KeepNext = KeepWithNext == true ? new KeepNext() : null;
                if (PageBreakBefore != null) pPr.PageBreakBefore = PageBreakBefore == true ? new PageBreakBefore() : null;
                if (BorderBottom != null)
                {
                    var borders = pPr.ParagraphBorders ??= new ParagraphBorders();
                    borders.BottomBorder = BorderBottom == true ? new BottomBorder { Val = BorderValues.Single, Size = 6, Space = 4, Color = "auto" } : null;
                }

                foreach (var run in paragraph.Descendants<Run>().Where(r => !r.Ancestors<TextBoxContent>().Any()).ToList())
                {
                    var rPr = run.RunProperties ??= new RunProperties();
                    if (Bold != null) { rPr.Bold = Bold == true ? new Bold() : new Bold { Val = false }; rPr.BoldComplexScript = null; }
                    if (Italic != null) { rPr.Italic = Italic == true ? new Italic() : new Italic { Val = false }; rPr.ItalicComplexScript = null; }
                    if (Underline != null) rPr.Underline = Underline == true ? new Underline { Val = UnderlineValues.Single } : new Underline { Val = UnderlineValues.None };
                    if (Caps != null) rPr.Caps = Caps == true ? new Caps() : new Caps { Val = false };
                    if (FontSizePt is double size)
                    {
                        rPr.FontSize = new FontSize { Val = Twips(size * 2) };
                        rPr.FontSizeComplexScript = new FontSizeComplexScript { Val = Twips(size * 2) };
                    }
                    if (Font != null) rPr.RunFonts = new RunFonts { Ascii = Font, HighAnsi = Font, ComplexScript = Font, EastAsia = Font };
                    if (Color != null) rPr.Color = new Color { Val = "auto" };
                }
            }
        }

        private sealed class TagEdit : Edit
        {
            public TagEdit(int id, string find, string tag, int start) { Id = id; Find = find; Tag = tag; Start = start; }
            public int Id { get; }
            public string Find { get; }
            public string Tag { get; }
            public int Start { get; }
            public override string Summary => $"P{Id}: «{Shorten(Find, 40)}» → ${{{Tag}}}";
            public override DocxAiChange Change => new(DocxAiChangeKind.Tag, new[] { Id }) { Find = Shorten(Find, 40), Tag = "${" + Tag + "}" };
        }

        private sealed class TableEdit : Edit
        {
            public TableEdit(List<int> ids, string separator, bool borders, int firstPercent, bool boldSecond, bool shadeFirst)
            { Ids = ids; Separator = separator; Borders = borders; FirstPercent = firstPercent; BoldSecond = boldSecond; ShadeFirst = shadeFirst; }
            public List<int> Ids { get; }
            public string Separator { get; }
            public bool Borders { get; }
            public int FirstPercent { get; }
            public bool BoldSecond { get; }
            public bool ShadeFirst { get; }
            public override string Summary => $"table from {Range(Ids)}";
            public override DocxAiChange Change => new(DocxAiChangeKind.Table, Ids);

            public void Apply(List<Paragraph> paragraphs, int textWidth, Dictionary<Paragraph, OpenXmlElement> replacedBy)
            {
                var first = textWidth * FirstPercent / 100;
                var widths = new[] { first, textWidth - first };
                var table = NewTable(widths, Borders);
                foreach (var paragraph in paragraphs)
                {
                    var text = ParagraphText(paragraph);
                    var at = Separator == "\t" ? TabOffset(paragraph) : text.IndexOf(Separator, StringComparison.Ordinal);
                    var row = new TableRow();
                    if (at < 0)
                    {
                        row.Append(Cell(widths.Sum(), CleanForCell((Paragraph)paragraph.CloneNode(true)), span: 2));
                    }
                    else
                    {
                        var split = at + Separator.Length;
                        var left = CleanForCell((Paragraph)paragraph.CloneNode(true));
                        ReplaceRange(left, split, text.Length - split, "");
                        TrimTrailingSpaces(left);
                        var right = CleanForCell((Paragraph)paragraph.CloneNode(true));
                        right.ParagraphProperties?.NumberingProperties?.Remove();
                        ReplaceRange(right, 0, split, "");
                        TrimLeadingSpaces(right);
                        TrimTrailingSpaces(right);
                        if (BoldSecond)
                            foreach (var run in right.Descendants<Run>())
                                (run.RunProperties ??= new RunProperties()).Bold = new Bold();
                        row.Append(Cell(widths[0], left, shade: ShadeFirst), Cell(widths[1], right));
                    }
                    table.Append(row);
                }

                paragraphs[0].InsertBeforeSelf(table);
                foreach (var paragraph in paragraphs)
                {
                    replacedBy[paragraph] = table;
                    paragraph.Remove();
                }
                EnsureParagraphAfter(table);
            }
        }

        private sealed class InsertEdit : Edit
        {
            public InsertEdit(string position, int? afterId, List<NewBlock> blocks) { Position = position; AfterId = afterId; Blocks = blocks; }
            public string Position { get; }
            public int? AfterId { get; }
            public List<NewBlock> Blocks { get; }
            public override string Summary => $"new content ({Blocks.Count(b => b.Rows == null)} paragraphs, {Blocks.Count(b => b.Rows != null)} tables) "
                + (Position == "after" ? $"after P{AfterId}" : $"at the {Position}");
            public override DocxAiChange Change => new(DocxAiChangeKind.Insert, AfterId is int id ? new[] { id } : Array.Empty<int>())
            {
                Position = Position,
                Paragraphs = Blocks.Where(b => b.Rows == null).Sum(b => b.Text!.Split('\n').Length),
                Tables = Blocks.Count(b => b.Rows != null),
            };

            public void Apply(Body body, Paragraph? anchor, Dictionary<Paragraph, OpenXmlElement> replacedBy, int textWidth, HashSet<OpenXmlElement> created)
            {
                var style = anchor ?? body.Elements<Paragraph>().FirstOrDefault(p => ParagraphText(p).Trim().Length > 0);
                var baseRun = style?.Descendants<Run>().FirstOrDefault(r => r.GetFirstChild<Text>() != null)?.RunProperties;
                var elements = new List<OpenXmlElement>();
                foreach (var block in Blocks)
                {
                    if (block.Rows != null)
                    {
                        var columns = block.Rows.Max(r => r.Count);
                        var widths = Enumerable.Repeat(textWidth / columns, columns).ToArray();
                        var table = NewTable(widths, borders: true);
                        for (var r = 0; r < block.Rows.Count; r++)
                        {
                            var row = new TableRow();
                            var cells = block.Rows[r];
                            for (var c = 0; c < cells.Count; c++)
                            {
                                var bold = (block.HeaderRow && r == 0) || (block.BoldFirstColumn && c == 0);
                                var span = c == cells.Count - 1 ? columns - c : 1;
                                row.Append(Cell(widths[c] * span, NewParagraph(cells[c], baseRun, bold, false, null, null), span));
                            }
                            table.Append(row);
                        }
                        elements.Add(table);
                    }
                    else
                    {
                        foreach (var line in block.Text!.Replace("\r\n", "\n").Split('\n'))
                            elements.Add(NewParagraph(line, baseRun, block.Bold, block.Italic, block.Align, block.FontSizePt));
                    }
                }

                OpenXmlElement? previous = anchor == null ? null : replacedBy.TryGetValue(anchor, out var table2) ? table2 : anchor;
                foreach (var element in elements)
                {
                    created.Add(element);
                    if (previous != null)
                        previous.InsertAfterSelf(element);
                    else if (Position == "start")
                        body.PrependChild(element);
                    else if (body.LastChild is SectionProperties sectPr)
                        sectPr.InsertBeforeSelf(element);
                    else
                        body.AppendChild(element);
                    previous = element;
                }
                if (elements.LastOrDefault() is Table last)
                {
                    var after = EnsureParagraphAfter(last);
                    if (after != null) created.Add(after);
                }
            }
        }

        private sealed class RemoveEdit : Edit
        {
            public RemoveEdit(List<int> ids) => Ids = ids;
            public List<int> Ids { get; }
            public override string Summary => $"remove empty {Range(Ids)}";
            public override DocxAiChange Change => new(DocxAiChangeKind.Remove, Ids);
        }

        /// <summary>The look of a table that is already in the document: lines, column widths, cell alignment.</summary>
        private sealed class TableLookEdit : Edit
        {
            public TableLookEdit(int table, int firstId) { Table = table; FirstId = firstId; }
            public int Table { get; }
            public int FirstId { get; }
            public string? Borders, VerticalAlign, Align;
            public bool EqualColumns;
            public List<double>? ColumnPercents;
            public double? PaddingPt, WidthPercent;

            public bool ChangesSomething => Borders != null || VerticalAlign != null || Align != null || EqualColumns
                || ColumnPercents != null || PaddingPt != null || WidthPercent != null;

            public override string Summary => $"look of table {Table}";
            public override DocxAiChange Change => new(DocxAiChangeKind.TableLook, new[] { Table });

            public void Apply(Table table, int textWidth)
            {
                var props = table.GetFirstChild<TableProperties>();
                if (props == null) { props = new TableProperties(); table.PrependChild(props); }
                var cells = table.Elements<TableRow>().SelectMany(r => r.Elements<TableCell>()).ToList();

                if (Borders != null)
                {
                    T Make<T>(bool on) where T : BorderType, new()
                        => on ? new T { Val = BorderValues.Single, Size = 4, Space = 0, Color = "auto" } : new T { Val = BorderValues.Nil };
                    var outer = Borders is "outer" or "all";
                    var insideV = Borders is "inner" or "all";
                    var insideH = Borders is "inner" or "all" or "horizontal";
                    props.TableBorders = new TableBorders(
                        Make<TopBorder>(outer || Borders == "horizontal"), Make<LeftBorder>(outer), Make<BottomBorder>(outer || Borders == "horizontal"),
                        Make<RightBorder>(outer), Make<InsideHorizontalBorder>(insideH), Make<InsideVerticalBorder>(insideV));
                    // Lines set on single cells would win over the table's; the table decides now.
                    foreach (var cell in cells)
                        cell.TableCellProperties?.TableCellBorders?.Remove();
                }

                if (Align != null)
                    props.TableJustification = new TableJustification { Val = Align == "center" ? TableRowAlignmentValues.Center : TableRowAlignmentValues.Left };

                if (PaddingPt is double padding)
                {
                    var twips = Twips(padding * 20);
                    props.TableCellMarginDefault = new TableCellMarginDefault(
                        new TopMargin { Width = twips, Type = TableWidthUnitValues.Dxa },
                        new TableCellLeftMargin { Width = (short)Math.Max(57, Math.Round(padding * 20)), Type = TableWidthValues.Dxa },
                        new BottomMargin { Width = twips, Type = TableWidthUnitValues.Dxa },
                        new TableCellRightMargin { Width = (short)Math.Max(57, Math.Round(padding * 20)), Type = TableWidthValues.Dxa });
                }

                if (VerticalAlign != null)
                    foreach (var cell in cells)
                    {
                        var cellProps = cell.TableCellProperties ??= new TableCellProperties();
                        cellProps.TableCellVerticalAlignment = new TableCellVerticalAlignment
                        {
                            Val = VerticalAlign switch { "center" => TableVerticalAlignmentValues.Center, "bottom" => TableVerticalAlignmentValues.Bottom, _ => TableVerticalAlignmentValues.Top },
                        };
                    }

                if (EqualColumns || ColumnPercents != null || WidthPercent != null)
                {
                    var grid = table.GetFirstChild<TableGrid>();
                    if (grid == null) { grid = new TableGrid(); props.InsertAfterSelf(grid); }
                    var old = grid.Elements<GridColumn>().Select(c => int.TryParse(c.Width?.Value, out var w) ? w : 0).ToList();
                    var count = Math.Max(1, old.Count);
                    var total = WidthPercent is double percent ? (int)Math.Round(textWidth * percent / 100) : old.Sum() > 0 ? old.Sum() : textWidth;
                    var shares = ColumnPercents ?? (EqualColumns || old.Sum() == 0
                        ? Enumerable.Repeat(100.0 / count, count).ToList()
                        : old.Select(w => 100.0 * w / old.Sum()).ToList());
                    var widths = shares.Select(s => (int)Math.Round(total * s / shares.Sum())).ToList();

                    grid.RemoveAllChildren<GridColumn>();
                    foreach (var width in widths)
                        grid.Append(new GridColumn { Width = width.ToString(CultureInfo.InvariantCulture) });
                    props.TableWidth = new TableWidth { Width = widths.Sum().ToString(CultureInfo.InvariantCulture), Type = TableWidthUnitValues.Dxa };
                    props.TableLayout = new TableLayout { Type = TableLayoutValues.Fixed };

                    foreach (var row in table.Elements<TableRow>())
                    {
                        var column = row.TableRowProperties?.GetFirstChild<GridBefore>()?.Val?.Value ?? 0;
                        foreach (var cell in row.Elements<TableCell>())
                        {
                            var span = cell.TableCellProperties?.GridSpan?.Val?.Value ?? 1;
                            var width = widths.Skip(column).Take(span).Sum();
                            column += span;
                            var cellProps = cell.TableCellProperties ??= new TableCellProperties();
                            cellProps.TableCellWidth = new TableCellWidth { Width = width.ToString(CultureInfo.InvariantCulture), Type = TableWidthUnitValues.Dxa };
                        }
                    }
                }
            }
        }

        /// <summary>What the AI is told about a table that is already in the document.</summary>
        private sealed class TableInfo
        {
            public int Number { get; private init; }
            public int Rows { get; private init; }
            public int Columns { get; private init; }
            public bool HasLines { get; private init; }
            public bool Nested { get; private init; }
            public int FirstId { get; private init; }
            public int LastId { get; private init; }

            public string Describe()
                => $"TABLE {Number}{(Nested ? " (inside another table)" : "")}: {Rows} row(s) x {Columns} column(s), "
                   + $"{(HasLines ? "with lines" : "no lines")}, paragraphs P{FirstId}–P{LastId}. Its look can be changed with format_table.";

            public static List<TableInfo> ReadAll(Body body, List<Paragraph> paragraphs)
            {
                var index = new Dictionary<Paragraph, int>();
                for (var i = 0; i < paragraphs.Count; i++) index[paragraphs[i]] = i + 1;
                return body.Descendants<Table>().Select((table, n) =>
                {
                    var ids = table.Descendants<Paragraph>().Where(index.ContainsKey).Select(p => index[p]).ToList();
                    var gridColumns = table.GetFirstChild<TableGrid>()?.Elements<GridColumn>().Count() ?? 0;
                    var rowCells = table.Elements<TableRow>().Select(r => r.Elements<TableCell>().Sum(c => c.TableCellProperties?.GridSpan?.Val?.Value ?? 1)).DefaultIfEmpty(0).Max();
                    var tableLines = table.GetFirstChild<TableProperties>()?.TableBorders?.ChildElements.OfType<BorderType>()
                        .Any(b => b.Val != null && b.Val.Value != BorderValues.Nil && b.Val.Value != BorderValues.None) ?? false;
                    var cellLines = table.Descendants<TableCellBorders>().Any(b => b.ChildElements.OfType<BorderType>()
                        .Any(x => x.Val != null && x.Val.Value != BorderValues.Nil && x.Val.Value != BorderValues.None));
                    var styled = table.GetFirstChild<TableProperties>()?.TableStyle?.Val?.Value is { } style && style.Contains("Grid", StringComparison.OrdinalIgnoreCase);
                    return new TableInfo
                    {
                        Number = n + 1,
                        Rows = table.Elements<TableRow>().Count(),
                        Columns = gridColumns > 0 ? gridColumns : rowCells,
                        HasLines = tableLines || cellLines || styled,
                        Nested = table.Ancestors<Table>().Any(),
                        FirstId = ids.Count > 0 ? ids.Min() : 0,
                        LastId = ids.Count > 0 ? ids.Max() : 0,
                    };
                }).ToList();
            }
        }

        private sealed class MarginsEdit : Edit
        {
            public MarginsEdit(double? top, double? bottom, double? left, double? right) { Top = top; Bottom = bottom; Left = left; Right = right; }
            public double? Top { get; }
            public double? Bottom { get; }
            public double? Left { get; }
            public double? Right { get; }
            public override string Summary => "page margins";
            public override DocxAiChange Change => new(DocxAiChangeKind.Margins, Array.Empty<int>());

            public void Apply(Body body)
            {
                foreach (var section in body.Descendants<SectionProperties>())
                {
                    var margin = section.GetFirstChild<PageMargin>();
                    if (margin == null)
                    {
                        margin = new PageMargin { Top = 1134, Bottom = 1134, Left = 1134U, Right = 1134U, Header = 709U, Footer = 709U, Gutter = 0U };
                        var size = section.GetFirstChild<PageSize>();
                        if (size != null) size.InsertAfterSelf(margin); else section.PrependChild(margin);
                    }
                    if (Top is double top) margin.Top = (int)Math.Round(top * TwipsPerCm);
                    if (Bottom is double bottom) margin.Bottom = (int)Math.Round(bottom * TwipsPerCm);
                    if (Left is double left) margin.Left = (uint)Math.Round(left * TwipsPerCm);
                    if (Right is double right) margin.Right = (uint)Math.Round(right * TwipsPerCm);
                }
            }
        }

        public sealed class NewBlock
        {
            public string? Text;
            public bool Bold, Italic, HeaderRow, BoldFirstColumn;
            public string? Align;
            public double? FontSizePt;
            public List<List<string>>? Rows;
            public string PlainText => Rows == null ? Text ?? "" : string.Join("\n", Rows.Select(r => string.Join(" | ", r)));
        }

        private sealed class EditRefused : Exception
        {
            public EditRefused(string message) : base(message) { }
        }

        private sealed class ParagraphInfo
        {
            public string Text = "";
            public string Look = "";
            public string Location = "";
            public bool HasGraphic, HasSectionBreak, IsOnlyInCell;
            public OpenXmlElement? Parent;
            public int Position;

            public static ParagraphInfo Read(Paragraph p)
            {
                var info = new ParagraphInfo
                {
                    Text = ParagraphText(p),
                    HasGraphic = HasGraphic(p),
                    HasSectionBreak = p.ParagraphProperties?.SectionProperties != null,
                    Parent = p.Parent,
                    Position = p.Parent?.ChildElements.ToList().IndexOf(p) ?? 0,
                };
                var cell = p.Parent as TableCell;
                info.IsOnlyInCell = cell != null && cell.Elements<Paragraph>().Count() == 1;
                if (cell != null && cell.Parent is TableRow row && row.Parent is Table table)
                {
                    var tables = table.Ancestors<Body>().First().Descendants<Table>().ToList();
                    info.Location = $"[table {tables.IndexOf(table) + 1}, row {table.Elements<TableRow>().ToList().IndexOf(row) + 1}, cell {row.Elements<TableCell>().ToList().IndexOf(cell) + 1}]";
                }

                var look = new List<string>();
                var jc = p.ParagraphProperties?.Justification?.Val?.Value;
                if (jc == JustificationValues.Center) look.Add("center");
                else if (jc == JustificationValues.Right) look.Add("right");
                else if (jc == JustificationValues.Both) look.Add("justify");
                var style = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
                if (!string.IsNullOrEmpty(style)) look.Add("style " + style);
                if (p.ParagraphProperties?.NumberingProperties != null) look.Add("numbered list");
                var runs = p.Descendants<Run>().Where(r => r.GetFirstChild<Text>() != null).ToList();
                if (runs.Count > 0)
                {
                    if (runs.All(r => r.RunProperties?.Bold != null && r.RunProperties.Bold.Val?.Value != false)) look.Add("bold");
                    else if (runs.Any(r => r.RunProperties?.Bold != null && r.RunProperties.Bold.Val?.Value != false)) look.Add("partly bold");
                    var size = runs[0].RunProperties?.FontSize?.Val?.Value;
                    if (size != null && double.TryParse(size, NumberStyles.Float, CultureInfo.InvariantCulture, out var half)) look.Add((half / 2).ToString("0.#", CultureInfo.InvariantCulture) + "pt");
                    var font = runs[0].RunProperties?.RunFonts?.Ascii?.Value;
                    if (!string.IsNullOrEmpty(font)) look.Add(font);
                }
                info.Look = string.Join(", ", look);
                return info;
            }
        }

        // ---------- document helpers ----------

        private static List<Paragraph> Paragraphs(Body body)
            => body.Descendants<Paragraph>().Where(p => !p.Ancestors<TextBoxContent>().Any()).ToList();

        private static bool HasGraphic(OpenXmlElement element)
            => element.Descendants<Drawing>().Any() || element.Descendants<Picture>().Any() || element.Descendants<EmbeddedObject>().Any();

        private static int CountGraphics(OpenXmlElement root)
            => root.Descendants<Drawing>().Count() + root.Descendants<Picture>().Count() + root.Descendants<EmbeddedObject>().Count();

        /// <summary>The pieces of a paragraph's text in order. Only <see cref="Text"/> pieces can be cut.</summary>
        private static IEnumerable<(OpenXmlElement node, string value)> Pieces(Paragraph paragraph)
        {
            foreach (var element in paragraph.Descendants())
            {
                if (element.Ancestors<TextBoxContent>().Any()) continue;
                switch (element)
                {
                    case Text text: yield return (text, text.Text ?? ""); break;
                    case TabChar: yield return (element, "\t"); break;
                    case Break: case CarriageReturn: yield return (element, "\n"); break;
                    case NoBreakHyphen: yield return (element, "-"); break;
                }
            }
        }

        internal static string ParagraphText(Paragraph paragraph) => string.Concat(Pieces(paragraph).Select(p => p.value));

        private static int TabOffset(Paragraph paragraph)
        {
            var offset = 0;
            foreach (var (node, value) in Pieces(paragraph))
            {
                if (node is TabChar) return offset;
                offset += value.Length;
            }
            return -1;
        }

        /// <summary>Replaces characters [start, start+length) of the paragraph's text, keeping the look of the first run touched.</summary>
        /// <summary>Puts a tag at the end of a paragraph, in the look of its last run (or of the paragraph mark).</summary>
        private static void AppendTag(Paragraph paragraph, string tag, bool space)
        {
            TrimTrailingSpaces(paragraph);
            var last = paragraph.Elements<Run>().LastOrDefault(r => r.Elements<Text>().Any());
            var look = last?.RunProperties?.CloneNode(true) as RunProperties;
            if (look == null && paragraph.ParagraphProperties?.ParagraphMarkRunProperties is { } mark)
                look = new RunProperties(mark.ChildElements.Select(c => c.CloneNode(true)));
            var run = new Run();
            if (look != null) run.Append(look);
            run.Append(new Text((space ? " " : "") + "${" + tag + "}") { Space = SpaceProcessingModeValues.Preserve });
            paragraph.Append(run);
        }

        private static void ReplaceRange(Paragraph paragraph, int start, int length, string replacement)
        {
            var end = start + length;
            var offset = 0;
            var placed = false;
            foreach (var (node, value) in Pieces(paragraph).ToList())
            {
                var pieceStart = offset;
                var pieceEnd = offset + value.Length;
                offset = pieceEnd;
                if (pieceEnd <= start || pieceStart >= end)
                {
                    // Nothing cut: the new text goes right after the text before it (e.g. a label before a line break).
                    if (!placed && length == 0 && pieceEnd == start && pieceStart < start && node is Text before)
                    {
                        before.Text = value + replacement;
                        before.Space = SpaceProcessingModeValues.Preserve;
                        placed = true;
                        continue;
                    }
                    if (!placed && pieceStart >= end && pieceStart == start && length == 0 && node is Text t0)
                    {
                        t0.Text = replacement + t0.Text;
                        t0.Space = SpaceProcessingModeValues.Preserve;
                        placed = true;
                    }
                    continue;
                }

                if (node is Text text)
                {
                    var from = Math.Max(start, pieceStart) - pieceStart;
                    var to = Math.Min(end, pieceEnd) - pieceStart;
                    var kept = value.Substring(0, from) + (placed ? "" : replacement) + value.Substring(to);
                    placed = true;
                    text.Text = kept;
                    text.Space = SpaceProcessingModeValues.Preserve;
                }
                else
                {
                    if (!placed && replacement.Length > 0)
                    {
                        node.InsertBeforeSelf(new Text(replacement) { Space = SpaceProcessingModeValues.Preserve });
                        placed = true;
                    }
                    node.Remove();
                }
            }

            if (!placed && replacement.Length > 0)
                paragraph.AppendChild(new Run(new Text(replacement) { Space = SpaceProcessingModeValues.Preserve }));
        }

        private static void TrimLeadingSpaces(Paragraph paragraph)
        {
            foreach (var (node, value) in Pieces(paragraph).ToList())
            {
                if (value.Length == 0) continue;
                if (node is Text text)
                {
                    var trimmed = value.TrimStart();
                    text.Text = trimmed;
                    if (trimmed.Length > 0) return;
                }
                else if (value.Trim().Length == 0) node.Remove();
                else return;
            }
        }

        /// <summary>Tabs and spaces at the end of a cell only make the row taller.</summary>
        private static void TrimTrailingSpaces(Paragraph paragraph)
        {
            foreach (var (node, value) in Pieces(paragraph).Reverse().ToList())
            {
                if (value.Length == 0) continue;
                if (node is Text text)
                {
                    var trimmed = value.TrimEnd();
                    text.Text = trimmed;
                    if (trimmed.Length > 0) return;
                }
                else if (value.Trim().Length == 0) node.Remove();
                else return;
            }
        }

        private static Paragraph CleanForCell(Paragraph paragraph)
        {
            var pPr = paragraph.ParagraphProperties;
            if (pPr != null)
            {
                pPr.Indentation = null;
                pPr.Justification = null;
                pPr.KeepNext = null;
                pPr.PageBreakBefore = null;
                var spacing = pPr.SpacingBetweenLines ??= new SpacingBetweenLines();
                spacing.Before = "20";
                spacing.After = "20";
            }
            else
            {
                paragraph.ParagraphProperties = new ParagraphProperties { SpacingBetweenLines = new SpacingBetweenLines { Before = "20", After = "20" } };
            }
            foreach (var bookmark in paragraph.Descendants<BookmarkStart>().ToList()) bookmark.Remove();
            foreach (var bookmark in paragraph.Descendants<BookmarkEnd>().ToList()) bookmark.Remove();
            paragraph.RemoveAttribute("paraId", "http://schemas.microsoft.com/office/word/2010/wordml");
            paragraph.RemoveAttribute("textId", "http://schemas.microsoft.com/office/word/2010/wordml");
            return paragraph;
        }

        private static Table NewTable(int[] widths, bool borders)
        {
            var props = new TableProperties(new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct });
            if (borders)
                props.Append(new TableBorders(
                    new TopBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "808080" },
                    new LeftBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "808080" },
                    new BottomBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "808080" },
                    new RightBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "808080" },
                    new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "808080" },
                    new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "808080" }));
            props.Append(new TableLayout { Type = TableLayoutValues.Fixed });
            return new Table(props, new TableGrid(widths.Select(w => new GridColumn { Width = w.ToString(CultureInfo.InvariantCulture) })));
        }

        private static TableCell Cell(int width, Paragraph content, int span = 1, bool shade = false)
        {
            var props = new TableCellProperties(new TableCellWidth { Width = width.ToString(CultureInfo.InvariantCulture), Type = TableWidthUnitValues.Dxa });
            if (span > 1) props.Append(new GridSpan { Val = span });
            if (shade) props.Append(new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = "F2F2F2" });
            return new TableCell(props, content);
        }

        private static Paragraph? EnsureParagraphAfter(Table table)
        {
            if (table.NextSibling() is null or SectionProperties)
            {
                var paragraph = new Paragraph();
                table.InsertAfterSelf(paragraph);
                return paragraph;
            }
            return null;
        }

        private static Paragraph NewParagraph(string text, RunProperties? baseRun, bool bold, bool italic, string? align, double? sizePt)
        {
            var rPr = new RunProperties();
            if (baseRun?.RunFonts != null) rPr.RunFonts = (RunFonts)baseRun.RunFonts.CloneNode(true);
            if (bold) rPr.Bold = new Bold();
            if (italic) rPr.Italic = new Italic();
            if (sizePt is double size) rPr.FontSize = new FontSize { Val = Twips(size * 2) };
            else if (baseRun?.FontSize != null) rPr.FontSize = (FontSize)baseRun.FontSize.CloneNode(true);

            var run = new Run(rPr);
            var parts = text.Split('\t');
            for (var i = 0; i < parts.Length; i++)
            {
                if (i > 0) run.Append(new TabChar());
                if (parts[i].Length > 0) run.Append(new Text(parts[i]) { Space = SpaceProcessingModeValues.Preserve });
            }

            var paragraph = new Paragraph(run);
            if (align != null)
                paragraph.ParagraphProperties = new ParagraphProperties
                {
                    Justification = new Justification { Val = align switch { "center" => JustificationValues.Center, "right" => JustificationValues.Right, "justify" => JustificationValues.Both, _ => JustificationValues.Left } },
                };
            return paragraph;
        }

        private static int TextWidth(Body body)
        {
            var section = body.Elements<SectionProperties>().LastOrDefault() ?? body.Descendants<SectionProperties>().LastOrDefault();
            var width = (int?)section?.GetFirstChild<PageSize>()?.Width?.Value ?? 11906;
            var margin = section?.GetFirstChild<PageMargin>();
            var text = width - (int)(margin?.Left?.Value ?? 1134U) - (int)(margin?.Right?.Value ?? 1134U);
            return text > 2000 ? text : 9638;
        }

        private static int FindOutsideTags(string text, string find)
        {
            var start = 0;
            while ((start = text.IndexOf(find, start, StringComparison.Ordinal)) >= 0)
            {
                var insideTag = TagPattern.Matches(text).Any(m => start < m.Index + m.Length && m.Index < start + find.Length);
                if (!insideTag) return start;
                start++;
            }
            return -1;
        }

        private static string BareTag(string tag)
        {
            var t = tag.Trim();
            if (t.StartsWith("${", StringComparison.Ordinal) && t.EndsWith('}')) t = t[2..^1];
            return t.Trim();
        }

        /// <summary>One paragraph on one line for the AI: a tab shows as ⇥ and a line break as ⏎.</summary>
        private static string OneLine(string text) => text.Replace("\t", "⇥").Replace("\r", "").Replace("\n", "⏎");

        private static string WithoutSpaces(string text) => new(text.Where(c => !char.IsWhiteSpace(c)).ToArray());

        private static string Twips(double value) => ((int)Math.Round(value)).ToString(CultureInfo.InvariantCulture);

        private static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + "…";

        private static string Range(List<int> ids) => Range(ids, "P");

        /// <summary>"P1–P3, P7", or "1–3, 7" with an empty prefix.</summary>
        public static string Range(IReadOnlyList<int> ids, string prefix)
        {
            if (ids.Count == 0) return "";
            var parts = new List<string>();
            var a = ids[0];
            var b = a;
            foreach (var id in ids.Skip(1).Append(int.MinValue))
            {
                if (id == b + 1) { b = id; continue; }
                parts.Add(a == b ? $"{prefix}{a}" : $"{prefix}{a}–{prefix}{b}");
                a = b = id;
            }
            return string.Join(", ", parts);
        }

        private static string? Str(JsonElement e, string name)
            => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null
                ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString()) : null;

        private static bool? Bool(JsonElement e, string name)
            => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
                ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, JsonValueKind.String => bool.TryParse(v.GetString(), out var b) ? b : null, _ => null }
                : null;

        private static double? Num(JsonElement e, string name)
            => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
                ? v.ValueKind == JsonValueKind.Number ? v.GetDouble()
                : v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null
                : null;

        private static int? Int(JsonElement e, string name)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return null;
            if (v.ValueKind == JsonValueKind.Number) return (int)Math.Round(v.GetDouble());
            if (v.ValueKind == JsonValueKind.String) return ParseId(v.GetString());
            return null;
        }

        /// <summary>Plain text of a Word file the user attached, for the AI to read.</summary>
        public static string ReadWordText(byte[] docx, int maxChars = 60000)
        {
            using var stream = new MemoryStream(docx, writable: false);
            using var document = WordprocessingDocument.Open(stream, false);
            var body = document.MainDocumentPart?.Document?.Body;
            if (body == null) return "";
            var sb = new StringBuilder();
            foreach (var element in body.Elements())
            {
                if (element is Paragraph p) sb.AppendLine(ParagraphText(p));
                else if (element is Table t)
                    foreach (var row in t.Elements<TableRow>())
                        sb.AppendLine(string.Join(" | ", row.Elements<TableCell>().Select(c => string.Join(" ", c.Elements<Paragraph>().Select(ParagraphText)))));
                if (sb.Length > maxChars) break;
            }
            return sb.Length > maxChars ? sb.ToString(0, maxChars) : sb.ToString();
        }
    }

    public enum DocxAiProblem { None, TextChanged, PictureLost, DocumentChanged, Other }

    public enum DocxAiChangeKind { Format, Tag, Table, Insert, Remove, Margins, TableLook }

    public sealed record DocxAiChange(DocxAiChangeKind Kind, IReadOnlyList<int> Ids)
    {
        public string? Find { get; init; }
        public string? Tag { get; init; }
        public string? Position { get; init; }
        public int Paragraphs { get; init; }
        public int Tables { get; init; }
    }

    public sealed class DocxAiApplyResult
    {
        private DocxAiApplyResult(byte[]? docx, DocxAiProblem kind, string? problem, string? was, string? now)
        { Docx = docx; Kind = kind; Problem = problem; Was = was; Now = now; }
        public byte[]? Docx { get; }
        public DocxAiProblem Kind { get; }
        public string? Problem { get; }
        public string? Was { get; }
        public string? Now { get; }
        public bool Ok => Docx != null;
        public static DocxAiApplyResult Done(byte[] docx) => new(docx, DocxAiProblem.None, null, null, null);
        public static DocxAiApplyResult Failed(DocxAiProblem kind, string problem, string? was = null, string? now = null) => new(null, kind, problem, was, now);
    }
}
