using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Cantio.Services;

namespace Cantio.Linux;

/// <summary>
/// Nazwa czcionki z bazy → rodzina z zasobów programu. TEN SAM resolver w mierniku i w rysowaniu,
/// inaczej podział na slajdy liczyłby się na innej czcionce niż ta, którą widać.
/// Nazwa spoza wbudowanych (np. Segoe UI) albo pusta → Lato, wpis w logu raz na nazwę.
/// </summary>
internal static class LinuxFonts
{
    private const string Fallback = "Lato";
    private static readonly HashSet<string> Warned = new(StringComparer.OrdinalIgnoreCase);

    public static FontFamily Resolve(string? name)
    {
        var canonical = FontCatalog.EmbeddedNames.FirstOrDefault(n => n.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (canonical == null)
        {
            canonical = Fallback;
            bool first;
            lock (Warned) first = Warned.Add(name ?? ""); // Resolve woła też budowa slajdów w tle
            if (first)
                AppLog.Write("Linux", $"Czcionka \"{name}\" nie jest wbudowana - używam {Fallback}.");
        }
        return new FontFamily($"avares://Cantio.Linux/Assets/Fonts#{canonical}");
    }
}

/// <summary>Miernik dla <see cref="SlideLayout"/>: ten sam <see cref="TextLayout"/>, którym potem rysujemy. Bezstanowy, więc może liczyć też w tle (budowa slajdów z wyprzedzeniem).</summary>
internal sealed class AvaloniaTextMeasurer : ITextMeasurer
{
    public static TextLayout Layout(string text, string fontFamily, bool bold, double fontSize, double lineHeightMultiplier,
        double maxWidth, IBrush? foreground, TextAlignment align, bool wrap)
    {
        var typeface = new Typeface(LinuxFonts.Resolve(fontFamily), FontStyle.Normal, bold ? FontWeight.Bold : FontWeight.Normal);
        // Nie mniej niż naturalna wysokość wiersza, jak WPF (LineStackingStrategy.MaxHeight): w bazie bywa np. 0,3 i wiersze by się nakładały.
        var metrics = typeface.GlyphTypeface.Metrics;
        double lineHeight = fontSize * Math.Max(lineHeightMultiplier, (double)metrics.LineSpacing / metrics.DesignEmHeight);
        return new TextLayout(
            text,
            typeface,
            fontSize,
            foreground,
            align,
            wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            maxWidth: maxWidth,
            lineHeight: lineHeight >= 1 ? lineHeight : double.NaN);
    }

    public double MeasureTextHeight(string text, SlideLayoutSettings s)
        => Layout(SlideText.StripFormatTags(text), s.FontFamily, s.FontBold, s.FontSize, s.LineHeightMultiplier,
            Math.Max(1, s.AvailableWidth), null, TextAlignment.Left, wrap: true).Height;

    public double MeasureLineWidth(string line, SlideLayoutSettings s)
        => Layout(line, s.FontFamily, s.FontBold, s.FontSize, s.LineHeightMultiplier,
            double.PositiveInfinity, null, TextAlignment.Left, wrap: false).Width;
}
