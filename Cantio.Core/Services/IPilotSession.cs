using Cantio.Models;

namespace Cantio.Services;

/// <summary>
/// To, czego sterowanie z Pilota potrzebuje od „tego, co jest na projektorze". Surowy stan —
/// komunikaty `slide` i `setlist` składa <see cref="PilotSessionController"/>, nie gospodarz.
/// Zdarzenia mogą lecieć na dowolnym wątku; odczyt stanu i polecenia są na wątku wołającego
/// (kontroler owija polecenia w <c>invokeOnUi</c>, odczyt zostawia bez zmian).
/// </summary>
public interface IPilotSession
{
    void NextSlide();
    void PrevSlide();
    void ToggleBlank();
    void GoToSlide(int index);
    void ShowSetlistItem(int index);

    IReadOnlyList<Slide> Slides { get; }
    int CurrentSlideIndex { get; }
    string CurrentSlideText { get; }
    bool ScreenBlanked { get; }
    string? CurrentImageRef { get; }
    string Title { get; }

    IReadOnlyList<SetlistItem> SetlistItems { get; }
    int ActiveSetlistIndex { get; }
    int LoadedSetlistId { get; }
    string LoadedSetlistName { get; }

    event Action? SlideStateChanged;
    event Action? SetlistStateChanged;
}
