using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Cantio.Services;

/// <summary>
/// Pomiar i podział tekstu na slajdy dla WPF. Algorytm siedzi w Core (<see cref="SlideLayout"/>),
/// tu zostaje publiczne API sprzed przeniesienia i miernik WPF (<see cref="WpfTextMeasurer"/>:
/// <see cref="TextBlock"/>/<see cref="FormattedText"/>) — jedyna część układu zależna od WPF.
/// </summary>
public static class SlideLayoutService
{
    // Dotychczasowe wejścia zachowane, żeby nie ruszać wywołań w ViewModels/MainWindow.
    public static string StripFormatTags(string text) => SlideText.StripFormatTags(text);

    public static string ExtractPreviewOnlyContent(string text, IEnumerable<string> previewOnlyTagNames)
        => SlideText.ExtractPreviewOnlyContent(text, previewOnlyTagNames);

    public static string StripPreviewOnlyTags(string text, IEnumerable<string> previewOnlyTagNames)
        => SlideText.StripPreviewOnlyTags(text, previewOnlyTagNames);

    // Jedna instancja na proces: miernik trzyma tylko [ThreadStatic] TextBlock, algorytm jest bezstanowy.
    internal static readonly ITextMeasurer Measurer = new WpfTextMeasurer();
    internal static readonly SlideLayout Layout = new(Measurer);

    public static List<Slide> BuildSlides(IList<string> verseTexts, SlideLayoutSettings settings)
        => Layout.BuildSlides(verseTexts, settings);

    public static List<string> SplitVerse(string text, SlideLayoutSettings settings)
        => Layout.SplitVerse(text, settings);

    public static double MeasureTextHeight(string text, SlideLayoutSettings settings)
        => Measurer.MeasureTextHeight(text, settings);

    public static Slide BuildSingle(string text, SlideLayoutSettings settings)
        => Layout.BuildSingle(text, settings);

    public static double ComputeFitFontSize(string slideText, SlideLayoutSettings settings)
        => Layout.ComputeFitFontSize(slideText, settings);

    public static double ComputeCappedFitFontSize(string slideText, SlideLayoutSettings settings, double ceiling)
        => Layout.ComputeCappedFitFontSize(slideText, settings, ceiling);
}

/// <summary>Miernik WPF: ten sam silnik co widoczny TextBlock projekcji.</summary>
internal sealed class WpfTextMeasurer : ITextMeasurer
{
    private static string StripTags(string text) => SlideText.StripFormatTags(text);

    // Statyczny TextBlock wielokrotnego użytku — identyczny engine co widoczny TextBlock
    [System.ThreadStatic] private static TextBlock? _measureTb;
    private static TextBlock MeasureTb => _measureTb ??= new TextBlock();

    public double MeasureTextHeight(string text, SlideLayoutSettings settings)
    {
        var availableWidth = settings.SlideWidth - 2 * settings.MarginH;
        var tb = MeasureTb;

        tb.FontFamily   = Helpers.EmbeddedFonts.Resolve(settings.FontFamily);
        tb.FontSize     = settings.FontSize;
        tb.FontWeight   = settings.FontBold ? FontWeights.Bold : FontWeights.Normal;
        tb.TextWrapping = TextWrapping.Wrap;
        tb.Text         = StripTags(text).Replace("\n", "\r");

        double lh = settings.FontSize * settings.LineHeightMultiplier;
        tb.LineHeight = lh >= 1 ? lh : double.NaN;

        tb.Measure(new Size(availableWidth, double.PositiveInfinity));
        return tb.DesiredSize.Height;
    }

    public double MeasureLineWidth(string line, SlideLayoutSettings settings)
    {
        var typeface = new Typeface(
            Helpers.EmbeddedFonts.Resolve(settings.FontFamily),
            FontStyles.Normal,
            settings.FontBold ? FontWeights.Bold : FontWeights.Normal,
            FontStretches.Normal);

        var ft = new FormattedText(line, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            typeface, settings.FontSize, Brushes.White, 1.0);
        return ft.Width;
    }
}
