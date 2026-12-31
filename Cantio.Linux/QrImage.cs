using Avalonia.Media.Imaging;
using QRCoder;

namespace Cantio.Linux;

/// <summary>Kod QR jako bitmapa (czarne na białym, z marginesem). PngByteQRCode nie używa System.Drawing.</summary>
internal static class QrImage
{
    public static Bitmap Create(string text, int pixelsPerModule = 10)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.Q);
        using var png = new MemoryStream(new PngByteQRCode(data).GetGraphic(pixelsPerModule));
        return new Bitmap(png);
    }
}
