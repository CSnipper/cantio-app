namespace Cantio.Services;

/// <summary>
/// Wstawianie „pustej linii" w tekście zwrotki: linia z samym „|" daje na ekranie pustą linię
/// (łączenie dwóch zwrotek na jednym slajdzie z odstępem). Czysta funkcja — edytor podaje tekst i kursor.
/// </summary>
public static class VerseTextInsert
{
    public const string EmptyLineMarker = "|";

    /// <summary>
    /// Wstawia „|" tak, by leżał w osobnej linii: nowa linia przed nim tylko gdy kursor nie jest
    /// na początku linii, i po nim tylko gdy kursor nie jest na końcu linii.
    /// Zwraca nowy tekst i pozycję kursora za wstawionym fragmentem.
    /// </summary>
    public static (string Text, int Caret) InsertEmptyLine(string text, int caret)
    {
        text ??= string.Empty;
        caret = Math.Clamp(caret, 0, text.Length);
        bool atLineStart = caret == 0 || text[caret - 1] == '\n';
        bool atLineEnd = caret == text.Length || text[caret] is '\n' or '\r';
        var insert = (atLineStart ? "" : "\n") + EmptyLineMarker + (atLineEnd ? "" : "\n");
        return (text.Insert(caret, insert), caret + insert.Length);
    }
}
