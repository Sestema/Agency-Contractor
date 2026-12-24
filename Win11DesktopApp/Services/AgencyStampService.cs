using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
#if !AGENCY_SERVER // the server makes documents with this file too
using System.Windows.Media;
using System.Windows.Media.Imaging;
#endif
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;
using Wp = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Win11DesktopApp.Services
{
    /// <summary>
    /// Each agency's stamp (with its signature on it): a PNG with a clear background in
    /// _agency\stamps, named by the agency's IČO (or its name), so every PC sees it through
    /// OneDrive and every firm of that agency shares it. In a template the stamp is a picture
    /// marked by title; a generated document gets the stamp of the employee firm's agency.
    /// </summary>
    public sealed class AgencyStampService
    {
        public const string StampTitle = "AC_AGENCY_STAMP";
        public const double DefaultStrength = 0.5;

        private const string FolderName = "_agency";
        private const string StampsFolderName = "stamps";
        private const string DeletedFolderName = "_deleted";
        private const int MaxSidePixels = 1200;

        private readonly Func<string> _rootPath;

#if !AGENCY_SERVER
        public AgencyStampService(FolderService folderService)
            : this(() => folderService.RootPath)
        {
        }
#endif

        public AgencyStampService(Func<string> rootPath)
        {
            _rootPath = rootPath ?? throw new ArgumentNullException(nameof(rootPath));
        }

        private string Folder
        {
            get
            {
                var root = _rootPath() ?? string.Empty;
                return string.IsNullOrWhiteSpace(root) ? string.Empty : Path.Combine(root, FolderName, StampsFolderName);
            }
        }

        /// <summary>
        /// The file name of an agency's stamp: the digits of its IČO, or else its name made safe for
        /// a file. Null when the agency has neither yet.
        /// </summary>
        public static string? AgencyKey(string? ico, string? name)
        {
            var digits = new string((ico ?? string.Empty).Where(char.IsDigit).ToArray());
            if (digits.Length >= 6)
                return digits;
            var cleaned = new string((name ?? string.Empty).Trim().ToLowerInvariant()
                .Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, "-{2,}", "-").Trim('-');
            if (cleaned.Length > 60)
                cleaned = cleaned[..60];
            return cleaned.Length == 0 ? null : "name-" + cleaned;
        }

        /// <summary>The agency key from a document's tag values (AGENCY_ICO, AGENCY_Name).</summary>
        public static string? AgencyKey(IReadOnlyDictionary<string, string>? tagValues)
        {
            if (tagValues == null)
                return null;
            tagValues.TryGetValue("AGENCY_ICO", out var ico);
            tagValues.TryGetValue("AGENCY_Name", out var name);
            return AgencyKey(ico, name);
        }

        public string ImagePath(string? key) =>
            Folder.Length == 0 || string.IsNullOrEmpty(key) ? string.Empty : Path.Combine(Folder, key + ".png");

        private string OriginalPath(string? key) =>
            Folder.Length == 0 || string.IsNullOrEmpty(key) ? string.Empty : Path.Combine(Folder, key + "-original.png");

        public static bool IsStampTitle(string? title) => title == StampTitle;

        public byte[]? Load(string? key) => ReadOrNull(ImagePath(key));

        public byte[]? LoadOriginal(string? key) => ReadOrNull(OriginalPath(key)) ?? Load(key);

        private static byte[]? ReadOrNull(string path)
        {
            try
            {
                return path.Length > 0 && File.Exists(path) ? File.ReadAllBytes(path) : null;
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("AgencyStampService.Load", ex.Message);
                return null;
            }
        }

        /// <summary>Saves the cleaned picture and the photo it came from (so the slider can redo it later).</summary>
        public void Save(string key, byte[] cleanedPng, byte[]? originalPng)
        {
            if (Folder.Length == 0 || string.IsNullOrEmpty(key))
                throw new InvalidOperationException("The agency folder or the agency is not set.");
            Directory.CreateDirectory(Folder);
            WriteReplacing(ImagePath(key), cleanedPng);
            if (originalPng != null)
                WriteReplacing(OriginalPath(key), originalPng);
        }

        private static void WriteReplacing(string path, byte[] bytes)
        {
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }

        /// <summary>Moves both files to _agency\stamps\_deleted, so a mistake can still be undone by hand.</summary>
        public void Delete(string? key)
        {
            if (Folder.Length == 0 || string.IsNullOrEmpty(key))
                return;
            var deleted = Path.Combine(Folder, DeletedFolderName);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            foreach (var path in new[] { ImagePath(key), OriginalPath(key) })
            {
                if (!File.Exists(path))
                    continue;
                Directory.CreateDirectory(deleted);
                File.Move(path, Path.Combine(deleted, $"{Path.GetFileNameWithoutExtension(path)}-{stamp}.png"), overwrite: true);
            }
        }

        /// <summary>Size to put in a document: the longer side about 4.5 cm, the shape kept.</summary>
        public static (double Width, double Height) DefaultSizePoints(byte[] png)
        {
            const double longest = 127.6;
            var (pixelWidth, pixelHeight) = PngSize(png);
            if (pixelWidth <= 0 || pixelHeight <= 0)
                return (longest, longest);
            return pixelWidth >= pixelHeight
                ? (longest, Math.Round(longest * pixelHeight / pixelWidth, 1))
                : (Math.Round(longest * pixelWidth / pixelHeight, 1), longest);
        }

        /// <summary>Width and height from a PNG header; (0, 0) when the bytes are not a PNG.</summary>
        public static (int Width, int Height) PngSize(byte[] png)
        {
            if (png == null || png.Length < 24 || png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47)
                return (0, 0);
            static int Read(byte[] b, int at) => (b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3];
            return (Read(png, 16), Read(png, 20));
        }

#if !AGENCY_SERVER
        /// <summary>
        /// Makes the paper transparent and keeps the ink. The paper colour is read from the edges of
        /// the photo; <paramref name="strength"/> 0…1 says how much light grey is still taken as paper.
        /// The result is cropped to the ink. Null when no ink is found.
        /// </summary>
        public static byte[]? RemoveBackground(byte[] image, double strength = DefaultStrength)
        {
            BitmapSource source;
            using (var input = new MemoryStream(image))
            {
                var frame = BitmapFrame.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                source = frame;
            }

            var longest = Math.Max(source.PixelWidth, source.PixelHeight);
            if (longest > MaxSidePixels)
            {
                var scale = (double)MaxSidePixels / longest;
                source = new TransformedBitmap(source, new ScaleTransform(scale, scale));
            }
            if (source.Format != PixelFormats.Bgra32)
                source = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

            int width = source.PixelWidth, height = source.PixelHeight, stride = width * 4;
            if (width < 2 || height < 2)
                return null;
            var pixels = new byte[stride * height];
            source.CopyPixels(pixels, stride, 0);

            var (paperB, paperG, paperR) = PaperColour(pixels, width, height);
            strength = Math.Clamp(strength, 0, 1);
            var low = 70 - 52 * strength;
            var high = low + 60;

            int minX = width, minY = height, maxX = -1, maxY = -1;
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var i = y * stride + x * 4;
                    double b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                    var darkness = Math.Max(Math.Max(paperB - b, paperG - g), paperR - r);
                    var alpha = Math.Clamp((darkness - low) / (high - low), 0, 1) * (pixels[i + 3] / 255.0);
                    if (alpha <= 0.01)
                    {
                        pixels[i] = pixels[i + 1] = pixels[i + 2] = pixels[i + 3] = 0;
                        continue;
                    }

                    // Faint edges keep the ink colour instead of a washed-out one.
                    var keep = Math.Max(alpha, 0.35);
                    pixels[i] = (byte)Math.Clamp(paperB - (paperB - b) / keep, 0, 255);
                    pixels[i + 1] = (byte)Math.Clamp(paperG - (paperG - g) / keep, 0, 255);
                    pixels[i + 2] = (byte)Math.Clamp(paperR - (paperR - r) / keep, 0, 255);
                    pixels[i + 3] = (byte)Math.Round(alpha * 255);
                    if (alpha > 0.08)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }

            if (maxX < minX || maxY < minY || (maxX - minX) < 4 || (maxY - minY) < 4)
                return null;

            var pad = Math.Max(2, (int)(Math.Max(maxX - minX, maxY - minY) * 0.03));
            minX = Math.Max(0, minX - pad);
            minY = Math.Max(0, minY - pad);
            maxX = Math.Min(width - 1, maxX + pad);
            maxY = Math.Min(height - 1, maxY + pad);

            var result = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            var cropped = new CroppedBitmap(result, new System.Windows.Int32Rect(minX, minY, maxX - minX + 1, maxY - minY + 1));
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(cropped));
            using var output = new MemoryStream();
            encoder.Save(output);
            return output.ToArray();
        }
#endif

        /// <summary>Median colour of a thin frame along the edges: that is the paper.</summary>
        private static (double B, double G, double R) PaperColour(byte[] pixels, int width, int height)
        {
            var frame = Math.Max(1, Math.Min(width, height) / 30);
            var blues = new System.Collections.Generic.List<byte>();
            var greens = new System.Collections.Generic.List<byte>();
            var reds = new System.Collections.Generic.List<byte>();
            var step = Math.Max(1, (width + height) / 800);
            for (var y = 0; y < height; y += step)
            {
                for (var x = 0; x < width; x += step)
                {
                    if (x >= frame && x < width - frame && y >= frame && y < height - frame)
                        continue;
                    var i = (y * width + x) * 4;
                    if (pixels[i + 3] < 128)
                        continue;
                    blues.Add(pixels[i]);
                    greens.Add(pixels[i + 1]);
                    reds.Add(pixels[i + 2]);
                }
            }
            if (blues.Count == 0)
                return (255, 255, 255);
            static double Median(System.Collections.Generic.List<byte> values)
            {
                values.Sort();
                return values[values.Count / 2];
            }
            return (Median(blues), Median(greens), Median(reds));
        }

        /// <summary>
        /// Puts the current stamp of the document's agency (from its AGENCY_ICO / AGENCY_Name tag
        /// values) in place of the marked pictures, in the body, headers and footers. The width
        /// stays, the height follows the stamp. With no stamp for that agency the marked picture
        /// is removed, so nothing is stamped by mistake.
        /// </summary>
        public int ApplyToDocument(WordprocessingDocument document, IReadOnlyDictionary<string, string>? tagValues)
        {
            var main = document.MainDocumentPart;
            if (main == null)
                return 0;

            byte[]? png = null;
            var loaded = false;
            var changed = 0;
            var parts = new List<OpenXmlPart> { main };
            parts.AddRange(main.HeaderParts);
            parts.AddRange(main.FooterParts);
            foreach (var part in parts)
            {
                var root = part.RootElement;
                if (root == null)
                    continue;
                foreach (var properties in root.Descendants<Wp.DocProperties>().ToList())
                {
                    if (!IsStampTitle(properties.Title?.Value))
                        continue;
                    var drawing = properties.Ancestors<W.Drawing>().FirstOrDefault();
                    if (drawing == null)
                        continue;

                    if (!loaded)
                    {
                        png = Load(AgencyKey(tagValues));
                        loaded = true;
                    }
                    if (png == null)
                    {
                        drawing.Remove();
                        changed++;
                        continue;
                    }

                    if (ReplacePicture(part, drawing, png))
                        changed++;
                }
            }
            return changed;
        }

        private static bool ReplacePicture(OpenXmlPart part, W.Drawing drawing, byte[] png)
        {
            var blip = drawing.Descendants<A.Blip>().FirstOrDefault();
            if (blip == null)
                return false;

            var newPart = part switch
            {
                MainDocumentPart main => (ImagePart)main.AddImagePart(ImagePartType.Png),
                HeaderPart header => header.AddImagePart(ImagePartType.Png),
                FooterPart footer => footer.AddImagePart(ImagePartType.Png),
                _ => null
            };
            if (newPart == null)
                return false;
            using (var stream = new MemoryStream(png))
                newPart.FeedData(stream);

            var oldId = blip.Embed?.Value;
            blip.Embed = part.GetIdOfPart(newPart);
            if (!string.IsNullOrEmpty(oldId) && part.RootElement != null
                && !part.RootElement.Descendants<A.Blip>().Any(other => other.Embed?.Value == oldId))
            {
                try { part.DeletePart(oldId); } catch (Exception) { /* a shared or missing part stays */ }
            }

            var (pixelWidth, pixelHeight) = PngSize(png);
            if (pixelWidth > 0 && pixelHeight > 0)
            {
                var extent = drawing.Descendants<Wp.Extent>().FirstOrDefault();
                if (extent?.Cx?.Value is long cx && cx > 0)
                {
                    var cy = (long)Math.Round(cx * (double)pixelHeight / pixelWidth);
                    extent.Cy = cy;
                    foreach (var ext in drawing.Descendants<A.Extents>())
                    {
                        ext.Cx = cx;
                        ext.Cy = cy;
                    }
                }
            }
            return true;
        }
    }
}
