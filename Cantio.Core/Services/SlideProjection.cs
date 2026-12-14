namespace Cantio.Services;

/// <summary>Co zrobić z wybranym slajdem na projektorze.</summary>
public enum ProjectorAction
{
    /// <summary>Slajd-obrazek: projektor pokazuje plik z <see cref="Slide.ImagePath"/>.</summary>
    Image,
    /// <summary>Tylko podgląd operatora: projektor ZOSTAJE na poprzednim slajdzie.</summary>
    OperatorOnly,
    /// <summary>Projektor pokazuje <see cref="Slide.Text"/> (przy częściowym „tylko podgląd" jest już oczyszczony z treści tagu).</summary>
    Text,
}

/// <summary>
/// Reguła „co idzie na projektor" dla slajdu — WIERNA KOPIA gałęzi z <c>DisplayViewModel.OnCurrentSlideIndexChanged</c>
/// (WPF zostaje przy własnym kodzie; zgodność pilnuje test harnessu na zrzucie wszystkich pieśni).
/// Zmiana reguły w jednym miejscu wymaga zmiany w drugim.
/// </summary>
public static class SlideProjection
{
    public static ProjectorAction Classify(Slide slide, bool isPsalmMode)
    {
        if (slide.IsImageSlide) return ProjectorAction.Image;
        // Zwrotka psalmu (bez refrenu) / prywatna / pełna preview-only: operator widzi treść, projektor trzyma poprzedni slajd
        if ((isPsalmMode && slide.VerseType != "c") || slide.VerseType == "p" || slide.IsPreviewOnlySlide)
            return ProjectorAction.OperatorOnly;
        return ProjectorAction.Text;
    }
}
