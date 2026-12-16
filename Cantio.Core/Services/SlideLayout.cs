namespace Cantio.Services;

/// <summary>
/// Podział tekstu na slajdy i dopasowanie rozmiaru czcionki — algorytm przeniesiony 1:1 z dawnego
/// <c>SlideLayoutService</c> (WPF). Cały pomiar tekstu idzie przez <see cref="ITextMeasurer"/>,
/// więc te same slajdy da się policzyć w WPF i w Avalonii. Bezstanowy poza miernikiem.
/// </summary>
public sealed class SlideLayout
{
    private readonly ITextMeasurer _measurer;

    public SlideLayout(ITextMeasurer measurer) => _measurer = measurer;

    private static string StripTags(string text) => SlideText.StripFormatTags(text);

    public double MeasureTextHeight(string text, SlideLayoutSettings settings)
        => _measurer.MeasureTextHeight(text, settings);

    public List<Slide> BuildSlides(IList<string> verseTexts, SlideLayoutSettings settings)
    {
        var result = new List<Slide>();
        for (int vi = 0; vi < verseTexts.Count; vi++)
        {
            var parts = SplitVerse(verseTexts[vi], settings);
            for (int pi = 0; pi < parts.Count; pi++)
            {
                result.Add(new Slide
                {
                    Text = parts[pi],
                    FontSize = ComputeFitFontSize(parts[pi], settings),
                    VerseIndex = vi,
                    PartIndex = pi
                });
            }
        }

        // Wyrównaj rozmiar czcionki — per-slajd auto-fit dawał drastyczne różnice
        // (krótki tekst = gigantyczna czcionka, długi = drobna). Wspólny rozmiar to
        // minimum z grupy: tekst zawsze mieści się, czcionka jest spójna. Zakres grupy
        // (cała pieśń / pojedyncza zwrotka) rozstrzyga SlideFontFit wg ustawienia.
        SlideFontFit.Unify(result, settings.FitScope);

        return result;
    }

    public List<string> SplitVerse(string text, SlideLayoutSettings settings)
    {
        if (settings.ForceSingleSlide)
            return [SlideText.StripSlideBreaks(text).Trim()];

        // Najpierw twarde podziały „||”, potem dopasowanie każdego segmentu do slajdu.
        var segments = SlideText.SplitOnSlideBreaks(text);
        if (segments.Count == 0) segments.Add(string.Empty);

        var result = new List<string>();
        foreach (var seg in segments)
            result.AddRange(SplitSegment(seg, settings));
        return result;
    }

    private List<string> SplitSegment(string text, SlideLayoutSettings settings)
    {
        // Pełna wysokość między marginesami: o odstępie od krawędzi decyduje tylko margines.
        // (Dawny bufor 10% nie miał pokrycia — miernik i rysowanie używają tego samego silnika i szerokości.)
        var availableH = settings.AvailableHeight;

        text = text.Trim().Replace("\r\n", "\n").Replace("\r", "\n");
        if (MeasureTextHeight(text, settings) <= availableH)
            return [text];

        var result = new List<string>();
        SplitRecursive(text, settings, availableH, result);
        return result.Count > 0 ? result : [text];
    }

    // Krawędź kawałka: biały znak lub znacznik pustej linii z „|” (wewnątrz kawałka zostaje).
    private static readonly char[] _edgeWs = [' ', (char)9, (char)13, (char)10, (char)0x200B];
    private static bool IsBlankLine(string l) => string.IsNullOrWhiteSpace(SlideText.StripBlankMarks(l));

    private void SplitRecursive(string text, SlideLayoutSettings settings, double availableH, List<string> output)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        text = text.Trim();

        if (MeasureTextHeight(text, settings) <= availableH)
        {
            output.Add(text);
            return;
        }

        // Krok 1: zbalansowany podział po \n
        // Szukamy minimalnego k takiego, że ceil(lineCount/k) linii mieści się na slajdzie.
        // Daje równomierne fragmenty (np. 7+6 zamiast 11+2).
        var lines = text.Split('\n');
        if (lines.Length > 1)
        {
            for (int k = 2; k <= lines.Length; k++)
            {
                int perSlide = (int)Math.Ceiling((double)lines.Length / k);
                var sample = string.Join("\n", lines.Take(perSlide));
                if (MeasureTextHeight(sample, settings) <= availableH)
                {
                    for (int s = 0; s < k; s++)
                    {
                        int start = s * perSlide;
                        int count = Math.Min(perSlide, lines.Length - start);
                        if (count <= 0) break;
                        var chunk = string.Join("\n",
                            lines.Skip(start).Take(count)
                                 .SkipWhile(IsBlankLine)
                                 .Reverse().SkipWhile(IsBlankLine).Reverse());
                        if (!string.IsNullOrWhiteSpace(chunk))
                            SplitRecursive(chunk, settings, availableH, output);
                    }
                    return;
                }
            }
        }

        // Krok 2: podział wewnątrz tekstu po . > , > spacja
        // Używany gdy brak \n lub gdy nawet jedna linia nie mieści się sama.
        foreach (char breakChar in new[] { '.', ',', ';', ':', ' ' })
        {
            bool includeChar = breakChar is '.' or ',' or ';' or ':';
            for (int pos = text.Length - 1; pos > 0; pos--)
            {
                if (text[pos] != breakChar) continue;
                var prefix = (includeChar ? text[..(pos + 1)] : text[..pos]).TrimEnd(_edgeWs);
                var suffix = text[(pos + 1)..].TrimStart(_edgeWs);
                if (string.IsNullOrWhiteSpace(prefix) || string.IsNullOrWhiteSpace(suffix)) continue;
                if (MeasureTextHeight(prefix, settings) <= availableH)
                {
                    output.Add(prefix);
                    SplitRecursive(suffix, settings, availableH, output);
                    return;
                }
            }
        }

        // Fallback: nie da się podzielić — pokaż w całości
        output.Add(text);
    }


    public Slide BuildSingle(string text, SlideLayoutSettings settings)
        => new() { Text = text, FontSize = ComputeFitFontSize(text, settings) };

    /// <summary>
    /// Oblicza optymalny rozmiar czcionki bazowej dla slajdu.
    /// Używa binarnego przeszukiwania efektywnego rozmiaru (base × multiplier),
    /// mierząc wysokość z zawijaniem (MeasureTextHeight) — dokładnie tak jak renderuje TextBlock.
    /// Dodatkowo ogranicza rozmiar tak, by najszersze nieprzenoszalne słowo mieściło się w szerokości.
    /// Wynik nigdy nie jest mniejszy niż settings.FontSize (minimum z ustawień).
    /// </summary>
    public double ComputeFitFontSize(string slideText, SlideLayoutSettings settings)
    {
        if (!settings.AutoFit && !settings.ForceSingleSlide)
            return settings.FontSize;

        double availableH = settings.AvailableHeight;
        double availableW = settings.AvailableWidth;
        double minFs = settings.ForceSingleSlide ? 1.0 : settings.FontSize;
        double lo = minFs;
        double hi = availableH / settings.LineHeightMultiplier;
        if (hi < lo) hi = lo;

        if (MeasureTextHeight(slideText, CloneWithFontSize(settings, lo)) > availableH)
            return minFs;

        for (int i = 0; i < 20; i++)
        {
            double mid = (lo + hi) / 2;
            if (MeasureTextHeight(slideText, CloneWithFontSize(settings, mid)) <= availableH)
                lo = mid;
            else
                hi = mid;
        }

        // Constraint szerokości: każda jawna linia tekstu musi mieścić się bez zawijania.
        // Mierzymy naturalną szerokość (bez MaxTextWidth), bo WPF może zawijać wewnątrz
        // linii przy znakach interpunkcyjnych i diakrytycznych (Unicode break opportunities).
        double maxLineW = MeasureMaxLineWidth(slideText, CloneWithFontSize(settings, lo));
        if (maxLineW > availableW && maxLineW > 0)
            lo = lo * availableW / maxLineW;

        // W dół, nie do najbliższego: zaokrąglenie w górę o 0,05 mogłoby wypchnąć tekst ponad dostępną wysokość.
        // +0,01 (jednostki 0,1 pt = 0,001 pt czcionki) zbiera niedosyt bisekcji, żeby dokładne dopasowanie dało np. 250,0, a nie 249,9.
        // Ale zawijanie przeskakuje o linię skokowo, więc zaokrąglony wynik może leżeć tuż ZA progiem, który bisekcja
        // zostawiła tuż przed nim — dlatego wynik sprawdzamy miernikiem i schodzimy o 0,1, aż tekst się mieści.
        double fit = Math.Max(minFs, Math.Floor(lo * 10 + 0.01) / 10);
        while (fit > minFs && MeasureTextHeight(slideText, CloneWithFontSize(settings, fit)) > availableH)
            fit = Math.Max(minFs, Math.Round(fit - 0.1, 1));
        return fit;
    }

    /// <summary>
    /// Rozmiar „do sufitu" dla refrenu psalmu (<see cref="PsalmRefrain"/>): <paramref name="ceiling"/>,
    /// chyba że w takim rozmiarze tekst nie mieści się na JEDNYM slajdzie — wtedy największy
    /// rozmiar, w którym się mieści (ten sam pomiar co zwrotki psalmu: <c>ForceSingleSlide</c>).
    /// </summary>
    public double ComputeCappedFitFontSize(string slideText, SlideLayoutSettings settings, double ceiling)
    {
        var single = CloneWithFontSize(settings, ceiling);
        single.ForceSingleSlide = true;
        return PsalmRefrain.FinalFontSize(ceiling, ComputeFitFontSize(slideText, single));
    }


    /// <summary>
    /// Mierzy naturalną szerokość najszerszej jawnej linii tekstu (split po \n, bez MaxTextWidth).
    /// Zapobiega zawijaniu wewnątrz linii przy znakach interpunkcyjnych i diakrytycznych.
    /// </summary>
    private double MeasureMaxLineWidth(string text, SlideLayoutSettings settings)
    {
        double availableWidth = settings.AvailableWidth;
        double maxW = 0;
        foreach (var line in StripTags(text).Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            double w = _measurer.MeasureLineWidth(line.Trim(), settings);
            // Linie szersze niż dostępna szerokość i tak będą zawijane przy rysowaniu —
            // nie constrainujemy ich fontu (to by spowodowało minimalny font dla długich tekstów bez \n).
            if (w > availableWidth) continue;
            if (w > maxW) maxW = w;
        }
        return maxW;
    }

    private static SlideLayoutSettings CloneWithFontSize(SlideLayoutSettings s, double fontSize) => new()
    {
        FontFamily = s.FontFamily, FontBold = s.FontBold,
        FontSize = fontSize, LineHeightMultiplier = s.LineHeightMultiplier,
        SlideWidth = s.SlideWidth, SlideHeight = s.SlideHeight,
        MarginTop = s.MarginTop, MarginBottom = s.MarginBottom, MarginLeft = s.MarginLeft, MarginRight = s.MarginRight,
        AutoFit = s.AutoFit, FitScope = s.FitScope
    };
}
