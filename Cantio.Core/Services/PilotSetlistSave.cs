using System.Text.Json;

namespace Cantio.Services;

/// <summary>
/// `setlist_save`: zapis BIEŻĄCEGO zestawu na polecenie strony pilota w przeglądarce. Zapisuje serwer, bo tylko on wie,
/// z którym rekordem lista jest powiązana; klient podaje <c>id</c>, które widział użytkownik, a rozjazd = odmowa.
/// </summary>
public static class PilotSetlistSave
{
    public const string Command = "setlist_save";

    public const string ReasonPro        = "pro_required";
    public const string ReasonBadRequest = "bad_request";     // brak id albo brak nazwy nowego zestawu
    public const string ReasonEmpty      = "empty";           // pusta lista skasowałaby pozycje zestawu
    public const string ReasonOther      = "other_setlist";   // wczytano inny zestaw niż ten, który widział użytkownik
    public const string ReasonConflict   = "conflict";        // rekord zmieniono z telefonu po wczytaniu; `force` nadpisuje

    public readonly record struct Request(int Id, bool AsNew, string Name, bool Force);

    /// <summary>null = niepoprawna komenda.</summary>
    public static Request? Parse(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            bool Flag(string n) => root.TryGetProperty(n, out var e) && e.ValueKind == JsonValueKind.True;
            if (!root.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out var id)) return null;
            var name = root.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString()!.Trim() : "";
            var asNew = Flag("asNew");
            return asNew ? (name.Length == 0 ? null : new Request(id, true, name, false))
                         : (id <= 0 ? null : new Request(id, false, "", Flag("force")));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>Powód odmowy albo null = wolno zapisać.</summary>
    public static string? Validate(Request r, int loadedId, int itemCount, bool changedInDatabase) =>
        r.Id != loadedId ? ReasonOther
        : itemCount == 0 ? ReasonEmpty
        : !r.AsNew && changedInDatabase && !r.Force ? ReasonConflict
        : null;
}
