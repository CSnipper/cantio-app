using System.Text.Json;
using Cantio.Models;

namespace Cantio.Services;

/// <summary>Wynik budowy slajdów pieśni: zwrotki po filtrze lekcjonarza i PlayOrder, tryb psalmu, slajdy.</summary>
public sealed record SongSlides(List<Verse> Verses, bool IsPsalmMode, List<Slide> Slides);

/// <summary>
/// Budowa listy slajdów pieśni — JEDNA kopia reguł dla WPF (<c>DisplayViewModel</c>) i Linuxa
/// (<see cref="ProjectionSession"/>): filtr wydania lekcjonarza, <c>PlayOrderJson</c>, tryb psalmu z powiększonym
/// refrenem, prywatne zwrotki <c>p</c>, tagi „tylko podgląd", obrazki <c>img</c>, etykiety, sztywna czcionka
/// pieśni i wyrównanie rozmiaru (<see cref="SlideFontFit"/>). Czysta funkcja: pomiar tekstu daje
/// <see cref="SlideLayout"/> (miernik wstrzyknięty), stanu nie trzyma. Przeniesione 1:1 z
/// <c>DisplayViewModel.LoadVersesAsync</c>/<c>RebuildSlides</c>.
/// </summary>
public static class SongSlideBuilder
{
    /// <summary>Wszystko jednym wywołaniem: zwrotki + tryb psalmu (<c>display.PsalmCategoryId</c>) + slajdy.</summary>
    public static SongSlides Build(Song song, DisplaySettings display, string? lectionaryEdition,
        double slideWidth, double slideHeight, ITextMeasurer measurer)
    {
        var verses = OrderVerses(song, lectionaryEdition);
        bool psalm = IsPsalm(song, display);
        var slides = BuildSlides(verses, PsalmLayout(song, display), song.FontSizeOverride, display, slideWidth, slideHeight, new SlideLayout(measurer),
            song.FitVerseOnSlide);
        return new SongSlides(verses, psalm, slides);
    }

    /// <summary>
    /// Zwrotki do pokazania: filtr wydania lekcjonarza (<see cref="LectionaryFilter"/>; psalm-pieśń niesie zwrotki
    /// obu wydań), potem kolejność z <c>PlayOrderJson</c> (indeksy poza zakresem pomijane; uszkodzony JSON
    /// albo pusty wynik = naturalna kolejność).
    /// </summary>
    public static List<Verse> OrderVerses(Song song, string? lectionaryEdition)
    {
        var baseVerses = LectionaryFilter.Apply(song.Verses.OrderBy(v => v.Position), lectionaryEdition);
        List<Verse> ordered = baseVerses;

        if (!string.IsNullOrEmpty(song.PlayOrderJson))
        {
            try
            {
                var indices = JsonSerializer.Deserialize<List<int>>(song.PlayOrderJson) ?? [];
                var expanded = indices.Where(i => i >= 0 && i < baseVerses.Count).Select(i => baseVerses[i]).ToList();
                if (expanded.Count > 0) ordered = expanded;
            }
            catch { }
        }
        return ordered;
    }

    public static bool IsPsalm(Song song, int psalmCategoryId)
        => psalmCategoryId > 0 && song.CategoryId == psalmCategoryId;

    /// <summary>Tryb psalmu (sam refren) z ustawień: kategoria psalmów i przełącznik „cały psalm" wyłączony.</summary>
    public static bool IsPsalm(Song song, DisplaySettings display)
        => !display.PsalmFullText && IsPsalm(song, display.PsalmCategoryId);

    /// <summary>
    /// Układ slajdów psalmu (refren ze skalą psalm_refrain_scale, każda zwrotka w całości na jednym slajdzie):
    /// każda pieśń z kategorii psalmów, także przy „cały psalm" — ten przełącznik zmienia tylko to, co idzie
    /// na projektor (<see cref="IsPsalm(Song, DisplaySettings)"/>), nie rozmiary.
    /// </summary>
    public static bool PsalmLayout(Song song, DisplaySettings display) => IsPsalm(song, display.PsalmCategoryId);

    /// <summary>Tekst jednorazowy z zestawu: pusta linia rozdziela zwrotki (dalej dzieli już układ jak przy pieśni).</summary>
    public static List<Verse> TextToVerses(string? text)
    {
        var blocks = (text ?? string.Empty)
            .Replace("\r\n", "\n")
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(b => b.Trim())
            .Where(b => b.Length > 0)
            .ToList();
        return blocks.Select((b, i) => new Verse { Type = "v", Text = b, Position = i }).ToList();
    }

    public static SlideLayoutSettings BuildLayoutSettings(DisplaySettings s, double slideWidth, double slideHeight) => new()
    {
        FontFamily = s.FontFamily,
        FontBold = s.FontBold,
        FontSize = s.FontSize,
        LineHeightMultiplier = s.LineHeightMultiplier,
        SlideWidth = slideWidth,
        SlideHeight = slideHeight,
        MarginTop = s.TextMarginTop,
        MarginBottom = s.TextMarginBottom,
        MarginLeft = s.TextMarginLeft,
        MarginRight = s.TextMarginRight,
        AutoFit = s.FontAutoFit,
        // Zakres wyrównania liczy się tylko przy włączonym auto-dopasowaniu — przy stałej
        // wielkości każdy slajd i tak dostaje rozmiar z ustawień, więc wymuszamy Song
        // (zachowanie sprzed wprowadzenia klucza `font_fit_scope`).
        FitScope = s.FontAutoFit ? s.FontFitScope : FontFitScope.Song
    };

    /// <param name="fontSizeOverride">Sztywna czcionka WCZYTANEJ pieśni (<c>Song.FontSizeOverride</c>) albo null.</param>
    /// <param name="fitVerseOnSlide">
    /// <c>Song.FitVerseOnSlide</c>: każda zwrotka na jednym slajdzie (czcionka maleje zamiast dzielić), jak psalm i typ „p".
    /// Sztywna czcionka (<paramref name="fontSizeOverride"/>) ma pierwszeństwo: operator świadomie wyłączył dopasowanie,
    /// więc zwrotka dzieli się normalnie przy stałym rozmiarze.
    /// </param>
    public static List<Slide> BuildSlides(IReadOnlyList<Verse> verses, bool isPsalmMode, double? fontSizeOverride,
        DisplaySettings dbSettings, double slideWidth, double slideHeight, SlideLayout layout, bool fitVerseOnSlide = false)
    {
        var settings = BuildLayoutSettings(dbSettings, slideWidth, slideHeight);
        bool hardFont = fontSizeOverride.HasValue;
        if (hardFont)
            settings.FontSize = fontSizeOverride!.Value;
        double Fit(string t, SlideLayoutSettings s) =>
            hardFont ? settings.FontSize : layout.ComputeFitFontSize(t, s);
        var previewOnlyTagNames = dbSettings.TextTags
            .Where(t => t.PreviewOnly && !string.IsNullOrEmpty(t.Name))
            .Select(t => t.Name.ToLower())
            .ToList();
        List<Slide> slides;
        if (isPsalmMode)
        {
            // Zwrotki psalmu: ForceSingleSlide + auto-fit (cały tekst na jednym slajdzie)
            // Refren/aklamacja psalmu (Type "c"): POWIĘKSZONY — FontSize × psalm_refrain_scale/100
            // jako sufit, a gdy tak duży nie wchodzi na JEDEN slajd, czcionka maleje (nigdy nie
            // dzielimy refrenu — wierni widzą na ekranie tylko jego). Zob. PsalmRefrain.
            // Pieśń ze sztywną czcionką (FontSizeOverride) zostaje przy dawnym zachowaniu: refren
            // w rozmiarze sztywnym, bez skali i bez dopasowania — operator świadomie wyłączył
            // dopasowanie dla tej pieśni.
            var verseSettings = new SlideLayoutSettings
            {
                FontFamily = settings.FontFamily, FontBold = settings.FontBold,
                FontSize = settings.FontSize, LineHeightMultiplier = settings.LineHeightMultiplier,
                SlideWidth = settings.SlideWidth, SlideHeight = settings.SlideHeight,
                MarginTop = settings.MarginTop, MarginBottom = settings.MarginBottom, MarginLeft = settings.MarginLeft, MarginRight = settings.MarginRight,
                ForceSingleSlide = true, AutoFit = settings.AutoFit
            };
            var chorusSettings = new SlideLayoutSettings
            {
                FontFamily = settings.FontFamily, FontBold = settings.FontBold,
                FontSize = settings.FontSize, LineHeightMultiplier = settings.LineHeightMultiplier,
                SlideWidth = settings.SlideWidth, SlideHeight = settings.SlideHeight,
                MarginTop = settings.MarginTop, MarginBottom = settings.MarginBottom, MarginLeft = settings.MarginLeft, MarginRight = settings.MarginRight,
                ForceSingleSlide = !hardFont, AutoFit = false
            };
            double chorusCeiling = PsalmRefrain.CeilingFontSize(settings.FontSize, dbSettings.PsalmRefrainScale);
            double ChorusFit(string t) => hardFont
                ? settings.FontSize
                : layout.ComputeCappedFitFontSize(t, chorusSettings, chorusCeiling);
            var psalmSlides = new List<Slide>();
            for (int vi = 0; vi < verses.Count; vi++)
            {
                if (verses[vi].Type == "img")
                {
                    psalmSlides.Add(new Slide { VerseIndex = vi, PartIndex = 0, ImagePath = verses[vi].ImagePath });
                    continue;
                }
                bool isChorus = verses[vi].Type == "c";
                var s = isChorus ? chorusSettings : verseSettings;
                var parts = layout.SplitVerse(verses[vi].Text, s);
                for (int pi = 0; pi < parts.Count; pi++)
                    psalmSlides.Add(new Slide
                    {
                        Text = parts[pi],
                        FontSize = isChorus ? ChorusFit(parts[pi]) : Fit(parts[pi], s),
                        VerseIndex = vi,
                        PartIndex = pi
                    });
            }
            // Wyrównaj czcionkę zwrotek psalmu (refreny mają własny rozmiar — PsalmRefrain)
            var psalmVerseSlides = psalmSlides
                .Where(s => !s.IsImageSlide && verses[s.VerseIndex].Type != "c")
                .ToList();
            SlideFontFit.Unify(psalmVerseSlides, settings.FitScope);

            slides = psalmSlides;
        }
        else
        {
            // Buduj per-verse: typ "p" (prywatna) dostaje ForceSingleSlide=true
            var privateSettings = new SlideLayoutSettings
            {
                FontFamily = settings.FontFamily, FontBold = settings.FontBold,
                FontSize = settings.FontSize, LineHeightMultiplier = settings.LineHeightMultiplier,
                SlideWidth = settings.SlideWidth, SlideHeight = settings.SlideHeight,
                MarginTop = settings.MarginTop, MarginBottom = settings.MarginBottom, MarginLeft = settings.MarginLeft, MarginRight = settings.MarginRight,
                ForceSingleSlide = true, AutoFit = settings.AutoFit
            };
            var allSlides = new List<Slide>();
            var normalSlides = new List<Slide>();
            var privateSlides = new List<Slide>();
            for (int vi = 0; vi < verses.Count; vi++)
            {
                if (verses[vi].Type == "img")
                {
                    allSlides.Add(new Slide { VerseIndex = vi, PartIndex = 0, ImagePath = verses[vi].ImagePath });
                    continue;
                }
                var isPrivate = verses[vi].Type == "p";
                var s = isPrivate || (fitVerseOnSlide && !hardFont) ? privateSettings : settings;
                var originalText = verses[vi].Text;
                var strippedText = previewOnlyTagNames.Count > 0
                    ? SlideText.StripPreviewOnlyTags(originalText, previewOnlyTagNames)
                    : originalText;
                bool hasPreviewOnly = strippedText != originalText;

                if (hasPreviewOnly && string.IsNullOrWhiteSpace(strippedText))
                {
                    // Cała zwrotka jest preview-only: jeden slajd z treścią (bez markerów),
                    // wycieniony w liście, projektor trzyma poprzedni slajd (jak psalm)
                    var content = SlideText.ExtractPreviewOnlyContent(originalText, previewOnlyTagNames);
                    var opSettings = new SlideLayoutSettings
                    {
                        FontFamily = s.FontFamily, FontBold = s.FontBold,
                        FontSize = s.FontSize, LineHeightMultiplier = s.LineHeightMultiplier,
                        SlideWidth = s.SlideWidth, SlideHeight = s.SlideHeight,
                        MarginTop = s.MarginTop, MarginBottom = s.MarginBottom, MarginLeft = s.MarginLeft, MarginRight = s.MarginRight,
                        ForceSingleSlide = true, AutoFit = s.AutoFit
                    };
                    allSlides.Add(new Slide
                    {
                        Text = content,
                        FontSize = Fit(content, opSettings),
                        VerseIndex = vi, PartIndex = 0,
                        OperatorText = content,
                        IsPreviewOnlySlide = true
                    });
                }
                else if (hasPreviewOnly)
                {
                    // Częściowa preview-only: projektor widzi stripped, operator dostaje wyekstrahowany hint
                    var hint = SlideText.ExtractPreviewOnlyContent(originalText, previewOnlyTagNames);
                    var opSettings = new SlideLayoutSettings
                    {
                        FontFamily = s.FontFamily, FontBold = s.FontBold,
                        FontSize = s.FontSize, LineHeightMultiplier = s.LineHeightMultiplier,
                        SlideWidth = s.SlideWidth, SlideHeight = s.SlideHeight,
                        MarginTop = s.MarginTop, MarginBottom = s.MarginBottom, MarginLeft = s.MarginLeft, MarginRight = s.MarginRight,
                        ForceSingleSlide = true, AutoFit = s.AutoFit
                    };
                    var hintFontSize = Fit(hint, opSettings);
                    var parts = layout.SplitVerse(strippedText, s);
                    for (int pi = 0; pi < parts.Count; pi++)
                    {
                        var slide = new Slide
                        {
                            Text = parts[pi],
                            FontSize = Fit(parts[pi], s),
                            VerseIndex = vi, PartIndex = pi,
                            OperatorText = hint, OperatorFontSize = hintFontSize
                        };
                        allSlides.Add(slide);
                        if (isPrivate) privateSlides.Add(slide);
                        else normalSlides.Add(slide);
                    }
                }
                else
                {
                    var parts = layout.SplitVerse(originalText, s);
                    for (int pi = 0; pi < parts.Count; pi++)
                    {
                        var slide = new Slide
                        {
                            Text = parts[pi],
                            FontSize = Fit(parts[pi], s),
                            VerseIndex = vi, PartIndex = pi
                        };
                        allSlides.Add(slide);
                        if (isPrivate) privateSlides.Add(slide);
                        else normalSlides.Add(slide);
                    }
                }
            }
            // Normalizuj czcionkę w każdej grupie osobno (pomijaj obrazki i slajdy preview-only)
            var normalSlidesForFont = normalSlides.Where(s => !s.IsImageSlide && !s.IsPreviewOnlySlide).ToList();
            SlideFontFit.Unify(normalSlidesForFont, settings.FitScope);
            SlideFontFit.Unify(privateSlides, settings.FitScope);
            slides = allSlides;
        }

        var typeCounts = new Dictionary<string, int>();
        var verseLabels = verses.Select(v =>
        {
            typeCounts[v.Type] = typeCounts.GetValueOrDefault(v.Type) + 1;
            return v.Type switch
            {
                "c" => typeCounts[v.Type] == 1 ? "R" : $"R{typeCounts[v.Type]}",
                "b" => typeCounts[v.Type] == 1 ? "B" : $"B{typeCounts[v.Type]}",
                "p" => typeCounts[v.Type] == 1 ? "P" : $"P{typeCounts[v.Type]}",
                "img" => "🖼",
                _ => typeCounts[v.Type].ToString()
            };
        }).ToArray();
        foreach (var slide in slides)
        {
            if (slide.VerseIndex >= 0 && slide.VerseIndex < verseLabels.Length)
                slide.Label = verseLabels[slide.VerseIndex];
            if (slide.VerseIndex >= 0 && slide.VerseIndex < verses.Count)
            {
                slide.VerseType = verses[slide.VerseIndex].Type;
                slide.BackgroundImagePath = verses[slide.VerseIndex].BackgroundImagePath;
            }
        }
        return slides;
    }
}
