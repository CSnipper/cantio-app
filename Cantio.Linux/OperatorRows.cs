using System.ComponentModel;
using Avalonia.Media.Imaging;
using Cantio.Models;

namespace Cantio.Linux;

// Wiersze list okna operatora (szablony w OperatorWindow.axaml). Same dane, bez logiki: stan "na ekranie" liczy okno z ProjectionSession.

/// <summary>Slajd. Równość (rekord) obejmuje wszystko poza <see cref="Projected"/>, który zmienia się w miejscu i nie resetuje przewijania listy.</summary>
internal sealed class SlideRow : INotifyPropertyChanged, IEquatable<SlideRow>
{
    public required string Label { get; init; }
    public required string Text { get; init; }
    public required string ImageName { get; init; }   // pusty = slajd tekstowy
    public bool Dim { get; init; }
    public bool Private { get; init; }

    private bool _projected;
    public bool Projected
    {
        get => _projected;
        set { if (_projected == value) return; _projected = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Projected))); }
    }

    public bool IsImage => ImageName.Length > 0;
    public bool IsText => !IsImage;
    public double RowOpacity => Dim ? 0.35 : 1;
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool Equals(SlideRow? o) => o != null && Label == o.Label && Text == o.Text && ImageName == o.ImageName && Dim == o.Dim && Private == o.Private;
    public override bool Equals(object? o) => Equals(o as SlideRow);
    public override int GetHashCode() => HashCode.Combine(Label, Text, ImageName, Dim, Private);
    public override string ToString() => $"{Label} {Text}{ImageName}";
}

/// <summary>Pieśń na liście; kategoria w drugiej linii tylko w wynikach wyszukiwania (jak WPF ShowSongCategory).</summary>
internal sealed record SongRow(Song Song, string Title, string Category, bool ShowCategory)
{
    public override string ToString() => Title;
}

/// <summary>Pozycja zestawu: pieśń, tekst jednorazowy albo obrazek (Thumb = miniatura 48x32 jak w WPF; null = brak pliku, wtedy ikona).</summary>
internal sealed record ItemRow(int Index, string Title, string Notes, bool IsSong, bool IsText, bool IsImage, Bitmap? Thumb = null)
{
    public bool HasThumb => Thumb != null;
    public bool NoThumb => Thumb == null;
    public bool HasNotes => Notes.Length > 0;
    public override string ToString() => Title;
}

/// <summary>Kafelek przypiętego zestawu (TYDZIEŃ / STAŁE); drugi wiersz = obchód dnia.</summary>
internal sealed record PinRow(Setlist Setlist, string Name, string Celebration)
{
    public bool HasCelebration => Celebration.Length > 0;
}

// Wiersze nakładek (3c): formularze dnia, ostatnie, „Otwórz zestaw", „Przypnij stały".
internal sealed record LitFormRow(string Label, string Name);

internal sealed record RecentRow(Song Song, string Title, string Category);

/// <summary>Zestaw na liście „Otwórz": nazwa i grupa (druga linia).</summary>
internal sealed record SetlistRow(Setlist Setlist, string Name, string Group)
{
    public bool HasGroup => Group.Length > 0;
}
