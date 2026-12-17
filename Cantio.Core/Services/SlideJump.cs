namespace Cantio.Services;

/// <summary>
/// Skok do N-tej zwrotki klawiszami cyfr — reguły 1:1 z WPF (<c>DisplayViewModel.HandleNumericKey</c> i
/// <c>JumpToSlideByNumber</c>), bez zegara i okna: zegar bufora (1 s) trzyma okno.
/// </summary>
public static class SlideJump
{
    /// <summary>N-ta zwrotka bez refrenów (kolejność wystąpień), indeks jej PIERWSZEGO slajdu; -1 = brak takiej zwrotki.</summary>
    public static int IndexForVerse(IReadOnlyList<Slide> slides, int number)
    {
        var verseIndices = slides.Where(s => !s.IsChorusSlide).Select(s => s.VerseIndex).Distinct().ToList();
        if (number < 1 || number > verseIndices.Count) return -1;
        int target = verseIndices[number - 1];
        for (int i = 0; i < slides.Count; i++)
            if (slides[i].VerseIndex == target) return i;
        return -1;
    }

    /// <summary>
    /// Klawisz cyfry 0–9. Czekający pierwszy klawisz + drugi = pierwszy*10+drugi; 1/2 przy &gt;10 slajdach czeka na
    /// drugi klawisz (po 1 s okno skacze do <c>Pending</c> samodzielnie); 0 = 10.
    /// </summary>
    /// <returns>Jump = numer zwrotki do skoku (null = nic), Pending = cyfra czekająca na drugi klawisz (null = brak).</returns>
    public static (int? Jump, int? Pending) Digit(int? pending, int digit, int slideCount)
    {
        if (pending is int p) return (p * 10 + digit, null);
        if (slideCount > 10 && (digit == 1 || digit == 2)) return (null, digit);
        return (digit == 0 ? 10 : digit, null);
    }
}
