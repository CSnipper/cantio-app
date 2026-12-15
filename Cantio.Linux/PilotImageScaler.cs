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
    /// <summary>Górny limit rozmiaru obrazka w pikselach (40 MP ≈ 160 MB RGBA); większe → null (read_failed).</summary>
    public const long MaxPixels = 40_000_000;

    public static (byte[] Data, int Width, int Height)? Scale(string fullPath, int maxDim)
    {
        try
        {
            // Wymiary z nagłówka BEZ dekodowania: mały plik o ogromnych wymiarach (bomba dekompresyjna) odpada przed alokacją.
            using var codec = SKCodec.Create(fullPath);
            if (codec == null) return null;
            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > MaxPixels) return null;
            // Dekoduj od razu w zmniejszeniu, jeśli kodek to umie (JPEG: n/8); skala zaokrąglona W GÓRĘ do n/8, a gdy wynik
            // i tak wypadłby poniżej maxDim — pełny rozmiar (wynik ma mieć realny dłuższy bok = maxDim jak w WPF).
            int fullLongest = Math.Max(info.Width, info.Height);
            var scale = fullLongest > maxDim ? (float)Math.Ceiling((double)maxDim / fullLongest * 8) / 8 : 1f;
            var size = codec.GetScaledDimensions(scale);
            if (fullLongest > maxDim && Math.Max(size.Width, size.Height) < maxDim) size = info.Size;
            using var src = new SKBitmap(new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
            if (codec.GetPixels(src.Info, src.GetPixels()) != SKCodecResult.Success) return null;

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
