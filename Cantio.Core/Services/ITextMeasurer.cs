namespace Cantio.Services;

/// <summary>
/// Jedyna rzecz, której układ slajdów (<see cref="SlideLayout"/>) potrzebuje od silnika rysowania:
/// pomiar tekstu w kroju i rozmiarze z <see cref="SlideLayoutSettings"/>. WPF mierzy przez
/// <c>TextBlock</c>/<c>FormattedText</c>, Linux przez Avalonię — ten sam krój i ta sama szerokość,
/// w której tekst jest potem rysowany. Implementacja wołana wyłącznie z wątku UI.
/// </summary>
public interface ITextMeasurer
{
    /// <summary>
    /// Wysokość tekstu zawiniętego w szerokości <c>SlideWidth - 2 * MarginH</c>, z odstępem linii
    /// <c>FontSize * LineHeightMultiplier</c>. <paramref name="text"/> może zawierać tagi formatowania
    /// (<c>{b}</c>, <c>{/b}</c>) — implementacja ma je pominąć (<see cref="SlideText.StripFormatTags"/>);
    /// „\n" rozdziela linie.
    /// </summary>
    double MeasureTextHeight(string text, SlideLayoutSettings settings);

    /// <summary>Naturalna szerokość JEDNEJ linii (bez zawijania, bez tagów) w kroju i rozmiarze z ustawień.</summary>
    double MeasureLineWidth(string line, SlideLayoutSettings settings);
}
