using System.Text.Json;

namespace Cantio.Services;

/// <summary>
/// Obsługa komend zestawów przychodzących z Pilota: parsowanie JSON → operacja w bazie → gotowa odpowiedź.
/// Jedno źródło prawdy dla `MainWindow` i testów protokołu (żadnej logiki w handlerach okna).
/// </summary>
public static class PilotSetlistSync
{
    /// <summary>
    /// `get_setlists` → `setlists_data`. Jedyne miejsce składania tego komunikatu.
    /// <para>Pole `pinned` (v1.63) jest DOPISANE na końcu elementu — kształt reszty
    /// (`id`, `name`, `group`, `songCount`, `updatedAt`) i kolejność pól bez zmian,
    /// więc stary Pilot po prostu ignoruje nadmiarowe pole.</para>
    /// </summary>
    public static async Task<string> BuildSetlistsJsonAsync(DatabaseService db)
    {
        var summaries = await db.GetSetlistSummariesAsync();
        var weekly = await db.GetWeeklySetlistIdsAsync();
        return JsonSerializer.Serialize(new
        {
            type     = "setlists_data",
            setlists = summaries.Select(s => new
            {
                id        = s.Id,
                name      = s.Name,
                group     = s.Group ?? "",
                songCount = s.SongCount,
                updatedAt = s.UpdatedAt,
                pinned    = s.IsPinned,
                weekly    = weekly.Contains(s.Id)
            })
        });
    }

    /// <summary>`get_setlist_detail` → `setlist_detail`. Jedyne miejsce składania tego komunikatu (WPF i Linux).</summary>
    public static string BuildSetlistDetailJson(
        (int Id, string Name, string? Group, long UpdatedAt, List<PilotSetlistItems.Entry> Songs) detail) =>
        JsonSerializer.Serialize(new
        {
            type      = "setlist_detail",
            id        = detail.Id,
            name      = detail.Name,
            group     = detail.Group ?? "",
            updatedAt = detail.UpdatedAt,
            songs     = PilotSetlistItems.ToJsonArray(detail.Songs)
        });

    /// <summary>
    /// `setlist_sync_push` → `setlist_sync_ack` albo `setlist_sync_conflict` (JSON do odesłania).
    /// Zwraca null, gdy komunikat jest niepoprawny. <paramref name="saved"/> dostaje id zapisanego zestawu.
    /// </summary>
    public static async Task<string?> HandlePushAsync(DatabaseService db, string rawJson, Action<int>? saved = null)
    {
        int? desktopId;
        string name;
        long updatedAt;
        List<PilotSetlistItems.Entry> items;
        long? baseUpdatedAt;
        bool force;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            desktopId = root.TryGetProperty("desktopId", out var dEl) && dEl.ValueKind == JsonValueKind.Number
                ? dEl.GetInt32() : null;
            name      = root.GetProperty("name").GetString() ?? "";
            updatedAt = root.GetProperty("updatedAt").GetInt64();
            // Pozycje pełne (pieśń / tekst jednorazowy). Brak pola `type` = pieśń, więc stary
            // Pilot, który śle same `{id}`, zapisuje się dokładnie jak dotąd.
            items     = PilotSetlistItems.Parse(root.GetProperty("songs"));
            // Pola opcjonalne — stary Pilot ich nie przysyła (zgodność wsteczna: nadpisanie bezwarunkowe)
            baseUpdatedAt = root.TryGetProperty("baseUpdatedAt", out var bEl) && bEl.ValueKind == JsonValueKind.Number
                ? bEl.GetInt64() : null;
            force = root.TryGetProperty("force", out var fEl) && fEl.ValueKind == JsonValueKind.True;
        }
        catch { return null; }

        var result = await db.SyncSetlistFromPilotAsync(desktopId, name, updatedAt, items, baseUpdatedAt, force);
        if (!result.Conflict) saved?.Invoke(result.SetlistId);

        return result.Conflict
            ? JsonSerializer.Serialize(new
            {
                type      = "setlist_sync_conflict",
                desktopId = result.SetlistId,
                name      = result.Name,
                updatedAt = result.UpdatedAt,
                songs     = PilotSetlistItems.ToJsonArray(result.Songs)
            })
            : JsonSerializer.Serialize(new
            {
                type      = "setlist_sync_ack",
                desktopId = result.SetlistId,
                name      = result.Name,
                updatedAt = result.UpdatedAt
            });
    }

    /// <summary>`setlist_delete` → `setlist_delete_ack` (JSON do odesłania) + informacja, czy zestaw istniał.</summary>
    public static async Task<(string Json, bool Existed)> HandleDeleteAsync(DatabaseService db, int desktopId)
    {
        var existed = await db.DeleteSetlistAsync(desktopId);
        var json = JsonSerializer.Serialize(new
        {
            type      = "setlist_delete_ack",
            desktopId,
            existed
        });
        return (json, existed);
    }
}
