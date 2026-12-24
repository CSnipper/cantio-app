using Cantio.Models;

namespace Cantio.Services;

/// <summary>
/// Zmiany BIEŻĄCEGO zestawu (w pamięci, na ekranie) na polecenie Pilota. WPF: <c>DisplayViewModel</c>
/// (cienkie przekierowania do komend okna), Linux: <see cref="ProjectionSession"/>. Odczyt zestawu
/// (<see cref="IPilotSession.SetlistItems"/>) i pokazanie pozycji (<see cref="IPilotSession.ShowSetlistItem"/>)
/// dziedziczone z sesji. Wszystkie metody wołane na wątku UI (<see cref="PilotHostCommands"/> marshaluje).
/// </summary>
public interface IPilotSetlistHost : IPilotSession
{
    /// <summary>`setlist_add`: pieśń ZA bieżącą pozycją (albo na koniec); w trakcie projekcji nie zmienia ekranu.</summary>
    void AddSong(Song song);
    /// <summary>`show_song`: pieśń na ekran, BEZ dodawania do zestawu.</summary>
    void ShowSong(Song song);
    void RemoveAt(int index);
    void Move(int from, int to);
    void Clear();
    /// <summary>Tekst jednorazowy: <paramref name="edited"/> = null dokłada nowy na końcu, inaczej edycja w miejscu.</summary>
    void ApplyText(SetlistItem? edited, string? title, string? text);
    /// <summary>Pozycja-obrazek; <paramref name="imageRef"/> to ścieżka względna z <c>ImageStorage</c>.</summary>
    void AddImage(string imageRef, bool insertAfterSelected);
    /// <summary>`open_setlist`: wczytuje zestaw i pokazuje jego pierwszą pozycję.</summary>
    Task OpenSetlistAsync(Setlist setlist);
    /// <summary>`setlist_save`: zapis bieżącego zestawu tą samą drogą co przycisk w oknie; false = nadpisz wczytany. Zwraca id zapisanego.</summary>
    Task<int> SaveSetlistAsync(string? name, bool asNew);
    /// <summary>Pieśń zmieniona/usunięta z Pilota: odśwież to, co na ekranie (z zachowaniem pozycji slajdu).</summary>
    Task OnSongEditedAsync(int songId, bool deleted);
}
