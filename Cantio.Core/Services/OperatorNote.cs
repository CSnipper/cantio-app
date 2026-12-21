namespace Cantio.Services;

/// <summary>Notatka dla zmienników: reguły jak WPF (<c>DisplayViewModel</c>: operator_note, operator_note_unread).</summary>
public static class OperatorNote
{
    /// <summary>Treść i znacznik „nieprzeczytana" (pusta notatka nigdy nie świeci).</summary>
    public static async Task<(string Text, bool Unread)> LoadAsync(DatabaseService db)
    {
        var text = await db.GetSettingAsync("operator_note") ?? "";
        return (text, !string.IsNullOrWhiteSpace(text) && await db.GetSettingAsync("operator_note_unread") == "1");
    }

    /// <summary>Otwarcie notatki = przeczytanie: gaśnie znacznik.</summary>
    public static Task MarkOpenedAsync(DatabaseService db) => db.SaveSettingAsync("operator_note_unread", "0");

    /// <summary>
    /// Zapis notatki. Zmieniona względem <paramref name="textAtOpen"/> → nieprzeczytana dla następnej osoby
    /// (pusta nie świeci); bez zmiany → znacznik zostaje, jaki był. Zwraca znacznik po zapisie.
    /// </summary>
    public static async Task<bool> SaveAsync(DatabaseService db, string? text, string textAtOpen)
    {
        text ??= "";
        await db.SaveSettingAsync("operator_note", text);
        if (text == textAtOpen)
            return !string.IsNullOrWhiteSpace(text) && await db.GetSettingAsync("operator_note_unread") == "1";
        bool unread = !string.IsNullOrWhiteSpace(text);
        await db.SaveSettingAsync("operator_note_unread", unread ? "1" : "0");
        return unread;
    }
}
