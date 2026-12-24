using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
#if !AGENCY_SERVER // the server makes documents with this file too
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
#endif
using System.Windows;
using Win11DesktopApp.Helpers;
using Win11DesktopApp.Models;
using AlternativeFormatImportPartType = DocumentFormat.OpenXml.Packaging.AlternativeFormatImportPartType;

namespace Win11DesktopApp.Services
{
    public class DocumentGenerationService
    {
        private readonly AgencyStampService? _agencyStamps;

        public DocumentGenerationService(AgencyStampService? agencyStamps = null)
        {
            _agencyStamps = agencyStamps;
        }

        private static readonly JsonSerializerOptions PdfTagMapJsonOptions = new()
        {
            AllowTrailingCommas = true
        };

        private static string Res(string key) =>
            Application.Current?.TryFindResource(key) as string ?? key;

        private static void EnsureTemplateExists(string templatePath)
        {
            if (string.IsNullOrWhiteSpace(templatePath) || !File.Exists(templatePath))
                throw new FileNotFoundException(Res("MsgTemplateMissing"), templatePath);
        }

        private static void EnsureOutputDirectory(string outputPath)
        {
            if (string.IsNullOrWhiteSpace(outputPath))
                throw new IOException(Res("MsgOpenFileFail"));

            var directory = Path.GetDirectoryName(outputPath);
            if (string.IsNullOrWhiteSpace(directory))
                throw new DirectoryNotFoundException(Res("MsgOpenFolderFail"));

            Directory.CreateDirectory(directory);
        }

        /// <summary>
        /// Generates a DOCX document from a template by replacing all ${TAG} placeholders with values.
        /// Preserves all formatting, styles, tables, images — only tag text is replaced.
        /// </summary>
        public string GenerateDocx(string templatePath, string outputPath, Dictionary<string, string> tagValues)
        {
            EnsureTemplateExists(templatePath);
            if (ServerWorkspace.IsServerPath(outputPath)) // the libraries write only real files
                return ServerWorkspace.MakeFile(outputPath, file => GenerateDocx(templatePath, file, tagValues));
            EnsureOutputDirectory(outputPath);

            SafeFileService.CopyFile(templatePath, outputPath);

            using (var doc = WordprocessingDocument.Open(outputPath, true))
            {
                if (RemoveWordComments(doc))
                    LoggingService.LogInfo("DocumentGenerationService.GenerateDocx", "Removed Word comments from the generated file.");

                var body = doc.MainDocumentPart?.Document?.Body;
                if (body != null)
                    ReplaceTags(body, tagValues);

                foreach (var headerPart in doc.MainDocumentPart?.HeaderParts ?? Enumerable.Empty<HeaderPart>())
                {
                    if (headerPart.Header != null)
                        ReplaceTags(headerPart.Header, tagValues);
                }

                foreach (var footerPart in doc.MainDocumentPart?.FooterParts ?? Enumerable.Empty<FooterPart>())
                {
                    if (footerPart.Footer != null)
                        ReplaceTags(footerPart.Footer, tagValues);
                }

                // The agency stamp placed in the editor becomes the current stamp of this document's agency.
                if (_agencyStamps != null)
                {
                    try
                    {
                        _agencyStamps.ApplyToDocument(doc, tagValues);
                    }
                    catch (Exception ex)
                    {
                        LoggingService.LogWarning("DocumentGenerationService.AgencyStamp", ex.Message);
                    }
                }

                doc.Save();
            }

            return outputPath;
        }

        /// <summary>
        /// Builds the employee document from the same native pages the editor shows.
        /// An AltChunk shell or legacy RTF is expanded first, so Word wraps text to the page.
        /// </summary>
        public string GeneratePreparedDocx(string templateFolder, string templateDocxPath, string outputPath, Dictionary<string, string> tagValues)
        {
            var (nativePath, deleteAfter) = MaterializeNativeTemplate(templateFolder, templateDocxPath);
            try
            {
                return GenerateDocx(nativePath, outputPath, tagValues);
            }
            finally
            {
                if (deleteAfter)
                {
                    try { File.Delete(nativePath); } catch { /* The output copy is already written. */ }
                }
            }
        }

        private (string Path, bool DeleteAfter) MaterializeNativeTemplate(string templateFolder, string templateDocxPath)
        {
            if (CanOpenAsTemplateDocx(templateDocxPath))
                return (templateDocxPath, false);

            if (!string.IsNullOrWhiteSpace(templateDocxPath) && File.Exists(templateDocxPath))
            {
                var expanded = RtfToNativeDocxService.TryExpandAltChunkDocx(templateDocxPath);
                if (expanded is { Length: > 0 })
                {
                    LoggingService.LogInfo("DocumentGenerationService.GeneratePreparedDocx", $"Expanded embedded RTF from \"{templateDocxPath}\" into {expanded.Length} bytes.");
                    return (WriteTempDocx(expanded), true);
                }
            }

            var xamlPath = string.IsNullOrWhiteSpace(templateFolder) ? string.Empty : Path.Combine(templateFolder, "content.xamlpackage");
            var rtfPath = string.IsNullOrWhiteSpace(templateFolder) ? string.Empty : Path.Combine(templateFolder, "content.rtf");
            if (File.Exists(xamlPath) || File.Exists(rtfPath))
            {
                var converted = RtfToNativeDocxService.ConvertLegacyEditorFiles(xamlPath, rtfPath, PageSetupForLegacyTemplate(templateFolder));
                LoggingService.LogInfo("DocumentGenerationService.GeneratePreparedDocx", $"Converted legacy template \"{templateFolder}\" into {converted.Length} bytes.");
                return (WriteTempDocx(converted), true);
            }

            if (!string.IsNullOrWhiteSpace(templateDocxPath) && File.Exists(templateDocxPath))
                return (templateDocxPath, false);

            throw new FileNotFoundException(Res("MsgTemplateMissing"), templateDocxPath);
        }

        private static string WriteTempDocx(byte[] bytes)
        {
            var path = Path.Combine(Path.GetTempPath(), "agency-template-" + Guid.NewGuid().ToString("N") + ".docx");
            File.WriteAllBytes(path, bytes);
            return path;
        }

        private DocxPageSetup PageSetupForLegacyTemplate(string templateFolder)
        {
            var setup = TryLoadEditorPageSetup(Path.Combine(templateFolder, "content.rtf"));
            if (setup == null)
                return DocxPageSetup.A4Portrait;

            return new DocxPageSetup(
                setup.PaperWidthTwips,
                setup.PaperHeightTwips,
                setup.MarginLeftTwips,
                setup.MarginTopTwips,
                setup.MarginRightTwips,
                setup.MarginBottomTwips);
        }

        private void ReplaceTags(OpenXmlElement root, Dictionary<string, string> tagValues)
        {
            foreach (var paragraph in root.Descendants<Paragraph>())
            {
                ReplaceTagsInParagraph(paragraph, tagValues);
            }
        }

        private void ReplaceTagsInParagraph(Paragraph paragraph, Dictionary<string, string> tagValues)
        {
            // Collect all (Run, Text) segments preserving order
            var segments = new List<TextSegment>();
            foreach (var run in paragraph.Descendants<Run>())
            {
                foreach (var text in run.Elements<Text>())
                {
                    segments.Add(new TextSegment { Run = run, TextElement = text, OriginalText = text.Text });
                }
            }

            if (segments.Count == 0) return;

            // Build full concatenated text
            var fullText = string.Concat(segments.Select(s => s.OriginalText));
            var tagPattern = new Regex(@"\$\{([^}]+)\}", RegexOptions.None, TimeSpan.FromSeconds(5));
            if (!tagPattern.IsMatch(fullText)) return;

            // Map each character position in fullText → segment index + position within segment
            var charMap = new List<(int segIdx, int posInSeg)>();
            for (int si = 0; si < segments.Count; si++)
            {
                for (int ci = 0; ci < segments[si].OriginalText.Length; ci++)
                {
                    charMap.Add((si, ci));
                }
            }

            if (charMap.Count == 0) return;

            // Find all tags and collect replacements
            var matches = tagPattern.Matches(fullText);
            var replacements = new List<TagReplacement>();
            foreach (Match m in matches)
            {
                var tagName = m.Groups[1].Value;
                if (tagValues.TryGetValue(tagName, out var val))
                {
                    replacements.Add(new TagReplacement
                    {
                        Start = m.Index,
                        Length = m.Length,
                        Value = val ?? string.Empty
                    });
                }
            }

            if (replacements.Count == 0) return;

            // Process from LAST to FIRST so earlier positions remain valid
            for (int i = replacements.Count - 1; i >= 0; i--)
            {
                var repl = replacements[i];
                int startPos = repl.Start;
                int endPos = repl.Start + repl.Length - 1;

                var (startSegIdx, startPosInSeg) = charMap[startPos];
                var (endSegIdx, endPosInSeg) = charMap[endPos];

                if (startSegIdx == endSegIdx)
                {
                    // Tag is entirely within ONE Text element — simple in-place replace
                    var seg = segments[startSegIdx];
                    var currentText = seg.TextElement.Text;
                    var newText = currentText.Substring(0, startPosInSeg)
                                + repl.Value
                                + currentText.Substring(endPosInSeg + 1);
                    seg.TextElement.Text = newText;
                    seg.TextElement.Space = SpaceProcessingModeValues.Preserve;
                }
                else
                {
                    // Tag spans MULTIPLE Text elements (Word split the tag across Runs)
                    // Strategy: keep formatting of each Run, only modify the text content

                    // First segment: keep text before tag, append replacement value
                    var firstSeg = segments[startSegIdx];
                    var firstText = firstSeg.TextElement.Text;
                    firstSeg.TextElement.Text = firstText.Substring(0, startPosInSeg) + repl.Value;
                    firstSeg.TextElement.Space = SpaceProcessingModeValues.Preserve;

                    // Last segment: remove tag portion, keep text after tag
                    var lastSeg = segments[endSegIdx];
                    var lastText = lastSeg.TextElement.Text;
                    lastSeg.TextElement.Text = lastText.Substring(endPosInSeg + 1);
                    if (lastSeg.TextElement.Text.Length > 0)
                        lastSeg.TextElement.Space = SpaceProcessingModeValues.Preserve;

                    // Middle segments: clear their text (the tag characters in between)
                    for (int si = startSegIdx + 1; si < endSegIdx; si++)
                    {
                        segments[si].TextElement.Text = string.Empty;
                    }
                }
            }
        }

        private class TextSegment
        {
            public Run Run { get; set; } = null!;
            public Text TextElement { get; set; } = null!;
            public string OriginalText { get; set; } = string.Empty;
        }

        private class TagReplacement
        {
            public int Start { get; set; }
            public int Length { get; set; }
            public string Value { get; set; } = string.Empty;
        }

        /// <summary>
        /// Generates a document from an RTF template by replacing all ${TAG} placeholders.
        /// In RTF format, { and } are escaped as \{ and \}, so we search for $\{TAG\}.
        /// Output is saved as .rtf (opens in Word).
        /// </summary>
        public string GenerateFromRtf(string rtfTemplatePath, string outputPath, Dictionary<string, string> tagValues)
        {
            EnsureTemplateExists(rtfTemplatePath);
            EnsureOutputDirectory(outputPath);

            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var ansiEncoding = Encoding.GetEncoding(1252);

            var rtfContent = SafeFileService.ReadAllText(rtfTemplatePath, ansiEncoding);

            foreach (var kvp in tagValues)
            {
                var rtfTag = "$\\{" + kvp.Key + "\\}";
                var safeValue = EscapeRtf(kvp.Value ?? string.Empty);
                rtfContent = rtfContent.Replace(rtfTag, safeValue);
            }

            SafeFileService.WriteTextAtomic(outputPath, rtfContent, ansiEncoding);
            return outputPath;
        }

        /// <summary>
        /// Generates a DOCX from an RTF template by replacing tags and embedding
        /// the result as an AltChunk in a DOCX container. Word renders the RTF
        /// natively, so all formatting (alignment, fonts, spacing) is preserved.
        /// </summary>
        public string GenerateDocxFromRtf(string rtfTemplatePath, string outputPath, Dictionary<string, string> tagValues)
        {
            EnsureTemplateExists(rtfTemplatePath);
            if (ServerWorkspace.IsServerPath(outputPath)) // the libraries write only real files
                return ServerWorkspace.MakeFile(outputPath, file => GenerateDocxFromRtf(rtfTemplatePath, file, tagValues));

            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var ansiEncoding = Encoding.GetEncoding(1252);

            var rtfContent = SafeFileService.ReadAllText(rtfTemplatePath, ansiEncoding);

            rtfContent = ReplaceRtfTags(rtfContent, tagValues);

            var pageSetup = TryLoadEditorPageSetup(rtfTemplatePath);
            if (pageSetup != null)
                rtfContent = ApplyRtfPageSetup(rtfContent, pageSetup);

            var docxPath = outputPath;
            if (!docxPath.EndsWith(".docx", StringComparison.OrdinalIgnoreCase))
                docxPath = Path.ChangeExtension(docxPath, ".docx");

            EnsureOutputDirectory(docxPath);

            using (var doc = WordprocessingDocument.Create(docxPath, WordprocessingDocumentType.Document))
            {
                var mainPart = doc.AddMainDocumentPart();
                mainPart.Document = new Document(new Body());

                var chunk = mainPart.AddAlternativeFormatImportPart(
                    AlternativeFormatImportPartType.Rtf, "altChunkRtf1");

                using (var ms = new MemoryStream(ansiEncoding.GetBytes(rtfContent)))
                {
                    chunk.FeedData(ms);
                }

                var altChunk = new AltChunk { Id = "altChunkRtf1" };
                mainPart.Document.Body!.Append(altChunk);
                mainPart.Document.Body.Append(CreateSectionProperties(pageSetup));
                mainPart.Document.Save();
            }

            return docxPath;
        }

        private sealed record EditorPageSetup(
            int PaperWidthTwips,
            int PaperHeightTwips,
            bool IsLandscape,
            int MarginLeftTwips,
            int MarginRightTwips,
            int MarginTopTwips,
            int MarginBottomTwips);

        private static EditorPageSetup? TryLoadEditorPageSetup(string rtfTemplatePath)
        {
            var folder = Path.GetDirectoryName(rtfTemplatePath);
            if (string.IsNullOrWhiteSpace(folder))
                return null;

            var layoutPath = Path.Combine(folder, "editor-layout.json");
            if (!File.Exists(layoutPath))
                return null;

            try
            {
                var settings = SafeFileService.ReadJsonOrDefault(layoutPath, new TemplateEditorLayoutSettings());
                var isLetter = string.Equals(settings.PageSizeKey, "letter", StringComparison.OrdinalIgnoreCase);
                var isLandscape = string.Equals(settings.OrientationKey, "landscape", StringComparison.OrdinalIgnoreCase);

                var portraitWidth = isLetter ? 12240 : 11906;
                var portraitHeight = isLetter ? 15840 : 16838;

                ResolveEditorMargins(settings.MarginKey, out var left, out var right, out var top, out var bottom);

                return new EditorPageSetup(
                    isLandscape ? portraitHeight : portraitWidth,
                    isLandscape ? portraitWidth : portraitHeight,
                    isLandscape,
                    left,
                    right,
                    top,
                    bottom);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("DocumentGenerationService.LoadEditorPageSetup", ex.Message);
                return null;
            }
        }

        private static void ResolveEditorMargins(string? marginKey, out int left, out int right, out int top, out int bottom)
        {
            if (string.Equals(marginKey, "narrow", StringComparison.OrdinalIgnoreCase))
            {
                left = right = top = bottom = 720;
                return;
            }

            if (string.Equals(marginKey, "wide", StringComparison.OrdinalIgnoreCase))
            {
                left = right = 2880;
                top = bottom = 1440;
                return;
            }

            left = right = top = bottom = 1440;
        }

        private static string ApplyRtfPageSetup(string rtf, EditorPageSetup setup)
        {
            if (string.IsNullOrEmpty(rtf))
                return rtf;

            rtf = Regex.Replace(rtf, @"\\landscape\b", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(2));
            rtf = Regex.Replace(rtf, @"\\paperw-?\d+", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(2));
            rtf = Regex.Replace(rtf, @"\\paperh-?\d+", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(2));
            rtf = Regex.Replace(rtf, @"\\margl-?\d+", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(2));
            rtf = Regex.Replace(rtf, @"\\margr-?\d+", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(2));
            rtf = Regex.Replace(rtf, @"\\margt-?\d+", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(2));
            rtf = Regex.Replace(rtf, @"\\margb-?\d+", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(2));

            var controls =
                $"\\paperw{setup.PaperWidthTwips}\\paperh{setup.PaperHeightTwips}" +
                $"\\margl{setup.MarginLeftTwips}\\margr{setup.MarginRightTwips}" +
                $"\\margt{setup.MarginTopTwips}\\margb{setup.MarginBottomTwips}";
            if (setup.IsLandscape)
                controls += "\\landscape";

            const string marker = @"{\rtf1";
            var idx = rtf.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
                return rtf.Insert(idx + marker.Length, controls);

            return controls + rtf;
        }

        private static SectionProperties CreateSectionProperties(EditorPageSetup? setup)
        {
            if (setup == null)
            {
                return new SectionProperties(
                    new PageMargin
                    {
                        Top = 720,
                        Right = (UInt32Value)720U,
                        Bottom = 720,
                        Left = (UInt32Value)720U,
                        Header = (UInt32Value)720U,
                        Footer = (UInt32Value)720U
                    });
            }

            var pageSize = new PageSize
            {
                Width = (UInt32Value)(uint)setup.PaperWidthTwips,
                Height = (UInt32Value)(uint)setup.PaperHeightTwips,
                Orient = setup.IsLandscape ? PageOrientationValues.Landscape : PageOrientationValues.Portrait
            };

            var margin = new PageMargin
            {
                Top = setup.MarginTopTwips,
                Right = (UInt32Value)(uint)setup.MarginRightTwips,
                Bottom = setup.MarginBottomTwips,
                Left = (UInt32Value)(uint)setup.MarginLeftTwips,
                Header = (UInt32Value)720U,
                Footer = (UInt32Value)720U
            };

            return new SectionProperties(pageSize, margin);
        }

        /// <summary>
        /// Performs RTF-aware tag replacement. Handles cases where the editor may have
        /// inserted formatting codes within the tag text (e.g. underscores escaped as \_).
        /// Also performs a secondary pass using regex for tags split across RTF groups.
        /// </summary>
        private string ReplaceRtfTags(string rtfContent, Dictionary<string, string> tagValues)
        {
            foreach (var kvp in tagValues)
            {
                var safeValue = EscapeRtf(kvp.Value ?? string.Empty);

                var simpleTag = "$\\{" + kvp.Key + "\\}";
                rtfContent = rtfContent.Replace(simpleTag, safeValue);

                if (kvp.Key.Contains('_'))
                {
                    var escapedUnderscoreTag = "$\\{" + kvp.Key.Replace("_", "\\_") + "\\}";
                    rtfContent = rtfContent.Replace(escapedUnderscoreTag, safeValue);
                }
            }

            var splitPattern = new Regex(@"\$\\\{([^}\\]*(?:\\.[^}\\]*)*?)\\\}", RegexOptions.None, TimeSpan.FromSeconds(5));
            rtfContent = splitPattern.Replace(rtfContent, match =>
            {
                var rawTag = match.Groups[1].Value;
                var cleanTag = rawTag
                    .Replace("\\_", "_")
                    .Replace("\\-", "-");
                cleanTag = Regex.Replace(cleanTag, @"\{[^}]*\}", "", RegexOptions.None, TimeSpan.FromSeconds(5));
                cleanTag = Regex.Replace(cleanTag, @"\\[a-z]+\d*\s?", "", RegexOptions.None, TimeSpan.FromSeconds(5));
                cleanTag = cleanTag.Trim();

                if (tagValues.TryGetValue(cleanTag, out var val))
                    return EscapeRtf(val ?? string.Empty);

                return match.Value;
            });

            return rtfContent;
        }

        /// <summary>
        /// Escapes special RTF characters and converts non-ASCII characters
        /// (Czech, Ukrainian, etc.) to RTF Unicode escape sequences (\uNNNN?).
        /// </summary>
        private static string EscapeRtf(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var sb = new StringBuilder(text.Length * 2);
            foreach (var ch in text)
            {
                if (ch == '\\') sb.Append("\\\\");
                else if (ch == '{') sb.Append("\\{");
                else if (ch == '}') sb.Append("\\}");
                else if (ch > 127) sb.Append($"\\u{(int)ch}?");
                else sb.Append(ch);
            }
            return sb.ToString();
        }

        /// <summary>
        /// Generates an XLSX document from a template by replacing all ${TAG} placeholders with values.
        /// Preserves all formatting — only tag text in cell values is replaced.
        /// </summary>
        public string GenerateXlsx(string templatePath, string outputPath, Dictionary<string, string> tagValues)
        {
            EnsureTemplateExists(templatePath);
            if (ServerWorkspace.IsServerPath(outputPath)) // the libraries write only real files
                return ServerWorkspace.MakeFile(outputPath, file => GenerateXlsx(templatePath, file, tagValues));
            EnsureOutputDirectory(outputPath);

            SafeFileService.CopyFile(templatePath, outputPath);

            var tagPattern = new Regex(@"\$\{([^}]+)\}", RegexOptions.None, TimeSpan.FromSeconds(5));

            using (var workbook = new XLWorkbook(outputPath))
            {
                foreach (var ws in workbook.Worksheets)
                {
                    var rangeUsed = ws.RangeUsed();
                    if (rangeUsed == null) continue;

                    for (int r = rangeUsed.FirstRow().RowNumber(); r <= rangeUsed.LastRow().RowNumber(); r++)
                    {
                        for (int c = rangeUsed.FirstColumn().ColumnNumber(); c <= rangeUsed.LastColumn().ColumnNumber(); c++)
                        {
                            var cell = ws.Cell(r, c);
                            var cellValue = cell.GetString();
                            if (string.IsNullOrEmpty(cellValue)) continue;
                            if (!tagPattern.IsMatch(cellValue)) continue;

                            var result = tagPattern.Replace(cellValue, match =>
                            {
                                var tagName = match.Groups[1].Value;
                                return tagValues.TryGetValue(tagName, out var val) ? (val ?? string.Empty) : match.Value;
                            });

                            cell.SetValue(result);
                        }
                    }
                }

                workbook.Save();
            }

            return outputPath;
        }

        /// <summary>
        /// Generates a PDF from tag positions in a .tags.json file.
        /// Overlay placements are written into the same file as movable Adobe text blocks on the tag baseline.
        /// </summary>
        public string GeneratePdf(string templatePath, string outputPath, Dictionary<string, string> tagValues)
        {
            EnsureTemplateExists(templatePath);
            if (ServerWorkspace.IsServerPath(outputPath)) // the libraries write only real files
                return ServerWorkspace.MakeFile(outputPath, file => GeneratePdf(templatePath, file, tagValues));
            EnsureOutputDirectory(outputPath);

            var tagMapPath = Path.ChangeExtension(templatePath, ".tags.json");
            if (!File.Exists(tagMapPath))
            {
                // No tag map — just copy
                SafeFileService.CopyFile(templatePath, outputPath);
                return outputPath;
            }

            PdfTagMap? tagMap;
            try
            {
                tagMap = SafeFileService.ReadJson<PdfTagMap>(tagMapPath, PdfTagMapJsonOptions, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("DocumentGenerationService.GeneratePdf",
                    $"Tag map could not be read, copying original PDF instead: {ex.Message}");
                SafeFileService.CopyFile(templatePath, outputPath);
                return outputPath;
            }

            if (tagMap != null
                && string.Equals(tagMap.Mode, "form", StringComparison.OrdinalIgnoreCase)
                && tagMap.FormFields != null
                && tagMap.FormFields.Count > 0)
            {
                return GeneratePdfWithFormFields(templatePath, outputPath, tagMap, tagValues);
            }

            if (tagMap?.Placements == null || tagMap.Placements.Count == 0)
            {
                SafeFileService.CopyFile(templatePath, outputPath);
                return outputPath;
            }

            if (ITextFormHelper.TryWriteOverlayPlacements(templatePath, outputPath, tagMap.Placements, tagValues))
                return outputPath;

#if AGENCY_SERVER
            throw new InvalidDataException("The PDF template could not be filled.");
#else
            // Open source PDF
            using var sourceDoc = PdfReader.Open(ServerWorkspace.LocalPath(templatePath), PdfDocumentOpenMode.Import);
            using var outputDoc = new PdfDocument();

            // Copy all pages
            for (int i = 0; i < sourceDoc.PageCount; i++)
            {
                outputDoc.AddPage(sourceDoc.Pages[i]);
            }

            // Draw tag values on each page (top-left anchor matches editor overlay).
            foreach (var placement in tagMap.Placements)
            {
                if (placement.Page < 0 || placement.Page >= outputDoc.PageCount) continue;

                var value = ResolvePlacementValue(placement, tagValues);
                if (string.IsNullOrEmpty(value))
                    continue;

                var page = outputDoc.Pages[placement.Page];
                using var gfx = XGraphics.FromPdfPage(page);
                PdfTextLayoutHelper.DrawPlacement(gfx, page, placement, value);
            }

            outputDoc.Save(outputPath);

            return outputPath;
#endif
        }

        private string GeneratePdfWithFormFields(string templatePath, string outputPath, PdfTagMap tagMap, Dictionary<string, string> tagValues)
        {
            var fillResult = ITextFormHelper.TryFillFormFields(templatePath, outputPath, tagMap.FormFields, tagValues);
            if (fillResult.Success)
                return outputPath;

#if AGENCY_SERVER
            throw new InvalidDataException("The PDF template could not be filled.");
#else
            using var outputDoc = PdfReader.Open(ServerWorkspace.LocalPath(templatePath), PdfDocumentOpenMode.Modify);
            var detectedFields = PdfFormFieldReflectionHelper.EnumerateFields(outputDoc);
            if (detectedFields.Count == 0)
            {
                SafeFileService.CopyFile(templatePath, outputPath);
                return outputPath;
            }

            foreach (var binding in tagMap.FormFields)
            {
                if (string.IsNullOrWhiteSpace(binding.FieldName))
                    continue;

                var field = PdfFormFieldReflectionHelper.FindFieldByName(outputDoc, binding.FieldName);
                if (field == null)
                    continue;

                var resolvedValue = PdfInlineTextResolver.ResolveTemplate(binding.TemplateText, tagValues);
                ApplyPdfFormFieldValue(field, resolvedValue);
            }

            outputDoc.Save(outputPath);
            return outputPath;
#endif
        }

        private static string ResolvePlacementValue(PdfTagPlacement placement, Dictionary<string, string> tagValues)
        {
            if (string.Equals(placement.Kind, "inline_text", StringComparison.OrdinalIgnoreCase)
                || string.Equals(placement.Kind, "field", StringComparison.OrdinalIgnoreCase))
                return PdfInlineTextResolver.ResolveTemplate(placement.TemplateText, tagValues);

            var tagName = placement.Tag;
            return tagValues.TryGetValue(tagName, out var value) ? value ?? string.Empty : string.Empty;
        }

        private static void ApplyPdfFormFieldValue(object field, string value)
        {
            var typeName = field.GetType().Name.ToLowerInvariant();
            if (typeName.Contains("check"))
            {
                TrySetProperty(field, "Checked", IsTruthyValue(value));
                return;
            }

            if (!TrySetProperty(field, "Text", value))
                TrySetProperty(field, "Value", value);
        }

        private static bool TrySetProperty(object target, string propertyName, object value)
        {
            var property = target.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
            if (property == null || !property.CanWrite)
                return false;

            try
            {
                var converted = ConvertValueForProperty(property.PropertyType, value);
                property.SetValue(target, converted);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static object ConvertValueForProperty(Type propertyType, object value)
        {
            if (propertyType == typeof(string))
                return value.ToString() ?? string.Empty;

            if (propertyType == typeof(bool) || propertyType == typeof(bool?))
                return IsTruthyValue(value.ToString());

            if (propertyType.IsEnum)
                return Enum.Parse(propertyType, value.ToString() ?? string.Empty, ignoreCase: true);

            var ctor = propertyType.GetConstructor(new[] { typeof(string) });
            if (ctor != null)
                return ctor.Invoke(new object[] { value.ToString() ?? string.Empty });

            return Convert.ChangeType(value, Nullable.GetUnderlyingType(propertyType) ?? propertyType);
        }

        private static bool IsTruthyValue(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            var normalized = value.Trim().ToLowerInvariant();
            return normalized is "1" or "true" or "yes" or "ano" or "так" or "on" or "checked";
        }

        /// <summary>
        /// Returns the same bytes when the file has no Word comments. Otherwise returns a copy
        /// without comment balloons or their anchors. Paragraph text, tags and formatting stay.
        /// </summary>
        public static byte[] WithoutWordComments(byte[] docxBytes)
        {
            if (docxBytes == null || docxBytes.Length == 0)
                return docxBytes ?? Array.Empty<byte>();

            var stream = new MemoryStream();
            stream.Write(docxBytes, 0, docxBytes.Length);
            stream.Position = 0;
            var removed = false;
            using (var document = WordprocessingDocument.Open(stream, true))
            {
                removed = RemoveWordComments(document);
                if (removed)
                    document.Save();
            }

            return removed ? stream.ToArray() : docxBytes;
        }

        /// <summary>
        /// Drops Word comment parts and the anchors that point at them. The commented text stays.
        /// </summary>
        private static bool RemoveWordComments(WordprocessingDocument document)
        {
            var main = document.MainDocumentPart;
            if (main == null)
                return false;

            var removed = RemoveCommentMarkers(main.Document);
            foreach (var header in main.HeaderParts)
                removed |= RemoveCommentMarkers(header.Header);
            foreach (var footer in main.FooterParts)
                removed |= RemoveCommentMarkers(footer.Footer);
            if (main.FootnotesPart != null)
                removed |= RemoveCommentMarkers(main.FootnotesPart.Footnotes);
            if (main.EndnotesPart != null)
                removed |= RemoveCommentMarkers(main.EndnotesPart.Endnotes);

            removed |= DeleteCommentPart(main, main.WordprocessingCommentsExPart);
            removed |= DeleteCommentPart(main, main.WordprocessingCommentsIdsPart);
            removed |= DeleteCommentPart(main, main.WordCommentsExtensiblePart);
            removed |= DeleteCommentPart(main, main.WordprocessingCommentsPart);
            return removed;
        }

        private static bool RemoveCommentMarkers(OpenXmlElement? root)
        {
            if (root == null)
                return false;

            var markers = root.Descendants()
                .Where(element => element is CommentRangeStart or CommentRangeEnd or CommentReference)
                .ToList();
            if (markers.Count == 0)
                return false;

            foreach (var marker in markers)
                marker.Remove();
            return true;
        }

        private static bool DeleteCommentPart(OpenXmlPartContainer owner, OpenXmlPart? part)
        {
            if (part == null)
                return false;

            if (owner.Parts.Any(pair => ReferenceEquals(pair.OpenXmlPart, part)))
            {
                owner.DeletePart(part);
                return true;
            }

            var parent = part.GetParentParts().FirstOrDefault();
            if (parent == null)
                return false;

            parent.DeletePart(part);
            return true;
        }

        /// <summary>
        /// True when DOCX has real Word body content (paragraphs/tables) and no AltChunk.
        /// AltChunk shells from GenerateDocxFromRtf are not expanded until Word saves the file.
        /// </summary>
        public static bool IsExpandedNativeDocx(string path)
        {
            return InspectDocx(path, body =>
                !body.Descendants<AltChunk>().Any()
                && (body.Elements<Paragraph>().Any() || body.Descendants<Table>().Any()));
        }

        /// <summary>
        /// True for any DOCX the editor should open as-is, including text boxes,
        /// content controls and drawings. Pure AltChunk shells are excluded.
        /// </summary>
        public static bool CanOpenAsTemplateDocx(string path)
        {
            return InspectDocx(path, body =>
            {
                if (!body.Descendants<AltChunk>().Any())
                    return true;

                return body.Descendants<Paragraph>().Any(paragraph => paragraph.InnerText.Length > 0)
                    || body.Descendants<Table>().Any()
                    || body.Descendants<SdtElement>().Any();
            });
        }

        private static bool InspectDocx(string path, Func<Body, bool> inspect)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;

            try
            {
                using var doc = WordprocessingDocument.Open(ServerWorkspace.LocalPath(path), false);
                var body = doc.MainDocumentPart?.Document?.Body;
                return body != null && inspect(body);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("DocumentGenerationService.InspectDocx", ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Opens a file in its default application.
        /// </summary>
        public static void OpenFile(string path)
        {
            TryOpenFile(path, out _);
        }

        /// <summary>
        /// Opens a file in its default application. Returns false when missing or no association.
        /// </summary>
        public static bool TryOpenFile(string path, out string? errorMessage)
        {
            errorMessage = null;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                errorMessage = Res("MsgTemplateMissing");
                return false;
            }

            try
            {
                ServerExplorer.OpenFile(path);
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = string.Format(Res("EditorWordOpenFailedFmt"), ex.Message);
                return false;
            }
        }
    }
}
