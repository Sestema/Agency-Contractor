using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Win11DesktopApp.Services;
using Xunit;
using Drawing = DocumentFormat.OpenXml.Wordprocessing.Drawing;
using A = DocumentFormat.OpenXml.Drawing;
using Pic = DocumentFormat.OpenXml.Drawing.Pictures;
using Wp = DocumentFormat.OpenXml.Drawing.Wordprocessing;

namespace Win11DesktopApp.Tests
{
    public class AgencyStampServiceTests : IDisposable
    {
        private readonly string _root;

        public AgencyStampServiceTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "StampTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch { }
        }

        /// <summary>A "photo": slightly grey paper with a blue ring in the middle.</summary>
        private static byte[] PhotoOfStamp(int width = 400, int height = 300)
        {
            var stride = width * 4;
            var pixels = new byte[stride * height];
            var random = new Random(7);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var i = y * stride + x * 4;
                    var paper = (byte)(236 + random.Next(0, 8));
                    var distance = Math.Sqrt(Math.Pow(x - width / 2.0, 2) + Math.Pow(y - height / 2.0, 2));
                    var ink = Math.Abs(distance - 80) < 6;
                    pixels[i] = ink ? (byte)190 : paper;          // B
                    pixels[i + 1] = ink ? (byte)60 : paper;       // G
                    pixels[i + 2] = ink ? (byte)30 : paper;       // R
                    pixels[i + 3] = 255;
                }
            }
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = new MemoryStream();
            encoder.Save(output);
            return output.ToArray();
        }

        private static (byte[] Pixels, int Width, int Height) Decode(byte[] png)
        {
            using var input = new MemoryStream(png);
            BitmapSource frame = BitmapFrame.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            if (frame.Format != PixelFormats.Bgra32)
                frame = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var pixels = new byte[frame.PixelWidth * frame.PixelHeight * 4];
            frame.CopyPixels(pixels, frame.PixelWidth * 4, 0);
            return (pixels, frame.PixelWidth, frame.PixelHeight);
        }

        [Fact]
        public void RemoveBackground_PaperBecomesClear_InkStays_AndIsCroppedToTheStamp()
        {
            var cleaned = AgencyStampService.RemoveBackground(PhotoOfStamp());
            Assert.NotNull(cleaned);

            var (pixels, width, height) = Decode(cleaned!);
            Assert.InRange(width, 172, 190);   // ring 172 px wide plus a small margin
            Assert.InRange(height, 172, 190);

            // Centre of the ring is paper: clear.
            var centre = ((height / 2) * width + width / 2) * 4;
            Assert.Equal(0, pixels[centre + 3]);
            // Corner is paper: clear.
            Assert.Equal(0, pixels[3]);

            // A point on the ring keeps the blue ink, fully visible.
            var ringX = width / 2 + 80;
            var ring = ((height / 2) * width + ringX) * 4;
            Assert.True(pixels[ring + 3] > 230);
            Assert.True(pixels[ring] > 150 && pixels[ring + 2] < 80);
        }

        [Fact]
        public void RemoveBackground_EmptyPaper_GivesNothing()
        {
            var width = 120;
            var pixels = Enumerable.Repeat((byte)240, width * width * 4).ToArray();
            var bitmap = BitmapSource.Create(width, width, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = new MemoryStream();
            encoder.Save(output);

            Assert.Null(AgencyStampService.RemoveBackground(output.ToArray()));
        }

        [Fact]
        public void AgencyKey_IsTheIco_OrElseTheName()
        {
            Assert.Equal("21432562", AgencyStampService.AgencyKey("CZ 214 32 562", "WorkNet Agency s.r.o."));
            Assert.Equal("name-worknet-agency-s-r-o", AgencyStampService.AgencyKey("", "WorkNet Agency s.r.o."));
            Assert.Null(AgencyStampService.AgencyKey(" ", "  "));
            Assert.Equal("21432562", AgencyStampService.AgencyKey(new Dictionary<string, string> { ["AGENCY_ICO"] = "21432562", ["AGENCY_Name"] = "X" }));
        }

        [Fact]
        public void EachAgency_HasItsOwnStamp_AndDeletedGoesToTheBin()
        {
            var service = new AgencyStampService(() => _root);
            Assert.Null(service.Load("21432562"));

            var png = AgencyStampService.RemoveBackground(PhotoOfStamp())!;
            service.Save("21432562", png, PhotoOfStamp());
            Assert.Equal(png, service.Load("21432562"));
            Assert.True(File.Exists(Path.Combine(_root, "_agency", "stamps", "21432562.png")));
            Assert.Null(service.Load("11111111"));
            Assert.Null(service.Load(null));

            service.Delete("21432562");
            Assert.Null(service.Load("21432562"));
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(_root, "_agency", "stamps", "_deleted")));
        }

        [Fact]
        public void SizeInDocument_KeepsTheShape()
        {
            var png = AgencyStampService.RemoveBackground(PhotoOfStamp())!;
            var (width, height) = AgencyStampService.DefaultSizePoints(png);
            Assert.InRange(width, 120, 130);
            Assert.InRange(height / width, 0.95, 1.05);
        }

        private static string DocumentWithMarkedPicture(string folder, string title, byte[] oldPicture)
        {
            var path = Path.Combine(folder, "template.docx");
            using var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
            var main = document.AddMainDocumentPart();
            var imagePart = main.AddImagePart(ImagePartType.Png);
            using (var stream = new MemoryStream(oldPicture))
                imagePart.FeedData(stream);
            var id = main.GetIdOfPart(imagePart);
            const long cx = 1440000, cy = 720000;

            var drawing = new Drawing(new Wp.Anchor(
                new Wp.SimplePosition { X = 0, Y = 0 },
                new Wp.HorizontalPosition(new Wp.PositionOffset("0")) { RelativeFrom = Wp.HorizontalRelativePositionValues.Margin },
                new Wp.VerticalPosition(new Wp.PositionOffset("0")) { RelativeFrom = Wp.VerticalRelativePositionValues.Paragraph },
                new Wp.Extent { Cx = cx, Cy = cy },
                new Wp.WrapNone(),
                new Wp.DocProperties { Id = 1U, Name = "stamp", Title = title },
                new A.Graphic(new A.GraphicData(new Pic.Picture(
                    new Pic.NonVisualPictureProperties(new Pic.NonVisualDrawingProperties { Id = 0U, Name = "" }, new Pic.NonVisualPictureDrawingProperties()),
                    new Pic.BlipFill(new A.Blip { Embed = id }, new A.Stretch(new A.FillRectangle())),
                    new Pic.ShapeProperties(new A.Transform2D(new A.Offset { X = 0, Y = 0 }, new A.Extents { Cx = cx, Cy = cy }),
                        new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
                { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }))
            {
                BehindDoc = false, AllowOverlap = true, LayoutInCell = true, Locked = false, RelativeHeight = 1U, SimplePos = false,
                DistanceFromTop = 0U, DistanceFromBottom = 0U, DistanceFromLeft = 0U, DistanceFromRight = 0U
            });
            main.Document = new Document(new Body(new Paragraph(new Run(new Text("Razítko: ")), new Run(drawing))));
            main.Document.Save();
            return path;
        }

        [Fact]
        public void GeneratedDocument_GetsTheStampOfItsAgency_InTheSamePlace()
        {
            var service = new AgencyStampService(() => _root);
            var current = AgencyStampService.RemoveBackground(PhotoOfStamp())!;
            service.Save("21432562", current, null);
            service.Save("99999999", AgencyStampService.RemoveBackground(PhotoOfStamp(300, 300))!, null);
            var template = DocumentWithMarkedPicture(_root, AgencyStampService.StampTitle, PhotoOfStamp(60, 30));
            var output = Path.Combine(_root, "out.docx");

            new DocumentGenerationService(service).GenerateDocx(template, output,
                new Dictionary<string, string> { ["AGENCY_ICO"] = "21432562", ["AGENCY_Name"] = "WorkNet" });

            using var document = WordprocessingDocument.Open(output, false);
            var main = document.MainDocumentPart!;
            var blip = main.Document.Descendants<A.Blip>().Single();
            var part = (ImagePart)main.GetPartById(blip.Embed!.Value!);
            using var stream = part.GetStream();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            Assert.Equal(current, copy.ToArray());

            // Same width; the height follows the new (square) picture.
            var extent = main.Document.Descendants<Wp.Extent>().Single();
            Assert.Equal(1440000, extent.Cx!.Value);
            Assert.InRange(extent.Cy!.Value, 1300000, 1580000);
            Assert.Single(main.ImageParts);
        }

        [Fact]
        public void AgencyWithoutStamp_GetsNoStamp_OtherPicturesStay()
        {
            var service = new AgencyStampService(() => _root);
            service.Save("99999999", AgencyStampService.RemoveBackground(PhotoOfStamp())!, null);
            var template = DocumentWithMarkedPicture(_root, AgencyStampService.StampTitle, PhotoOfStamp(60, 30));
            var output = Path.Combine(_root, "out.docx");

            new DocumentGenerationService(service).GenerateDocx(template, output, new Dictionary<string, string> { ["AGENCY_ICO"] = "21432562" });
            using (var document = WordprocessingDocument.Open(output, false))
            {
                Assert.Empty(document.MainDocumentPart!.Document.Descendants<Drawing>());
                Assert.Contains("Razítko", document.MainDocumentPart.Document.InnerText);
            }

            var plain = DocumentWithMarkedPicture(_root, "logo", PhotoOfStamp(60, 30));
            new DocumentGenerationService(service).GenerateDocx(plain, output, new Dictionary<string, string>());
            using (var document = WordprocessingDocument.Open(output, false))
                Assert.Single(document.MainDocumentPart!.Document.Descendants<Drawing>());
        }
    }
}
