using System.IO;
using System.Windows.Media.Imaging;
using QRCoder;

namespace Win11DesktopApp.Helpers
{
    public static class QrImage
    {
        public static BitmapImage Make(string text)
        {
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.Q);
            using var stream = new MemoryStream(new PngByteQRCode(data).GetGraphic(20));
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
    }
}
