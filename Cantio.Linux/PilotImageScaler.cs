using SkiaSharp;

namespace Cantio.Linux;

/// <summary>
/// Skalowanie obrazka do podglądu w Pilocie (<c>image_get</c>) na SkiaSharp — odpowiednik
/// <c>Cantio/Helpers/PilotImageScaler.Scale</c> z WPF (JPEG jakości 80, dłuższy bok ≤ maxDim, realne wymiary,
/// obrazek mniejszy niż maxDim nie jest powiększany, uszkodzony plik = null bez wyjątku).
/// </summary>
internal static class PilotImageScaler
{
    public const int JpegQuality = 80;

    public static (byte[] Data, int Width, int Height)? Scale(string fullPath, int maxDim)
    {
        try
        {
            using var src = SKBitmap.Decode(fullPath);
            if (src == null || src.Width <= 0 || src.Height <= 0) return null;

            int w = src.Width, h = src.Height, longest = Math.Max(w, h);
            SKBitmap? scaled = null;
            try
            {
                if (longest > maxDim)
                {
                    // Jak WPF: jeden wymiar z proporcji, drugi z zaokrąglenia, min. 1 px.
                    w = Math.Max(1, (int)Math.Round(src.Width * (double)maxDim / longest));
                    h = Math.Max(1, (int)Math.Round(src.Height * (double)maxDim / longest));
                    scaled = src.Resize(new SKImageInfo(w, h), new SKSamplingOptions(SKCubicResampler.Mitchell));
                    if (scaled == null) return null;
                }
                using var image = SKImage.FromBitmap(scaled ?? src);
                using var data = image.Encode(SKEncodedImageFormat.Jpeg, JpegQuality);
                if (data == null) return null;
                return (data.ToArray(), w, h);
            }
            finally { scaled?.Dispose(); }
        }
        catch { return null; }
    }
}
