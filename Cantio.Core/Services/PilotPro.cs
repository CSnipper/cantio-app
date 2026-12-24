using System.Globalization;
using System.Text.Json;

namespace Cantio.Services;

/// <summary>
/// „Masz Pilota PRO, masz desktop PRO": telefon z aktywnym PRO zgłasza to komendą `pro_status`, a Cantio pamięta PRO przez
/// <see cref="GraceDays"/> dni od ostatniego zgłoszenia, żeby działało także przy wyłączonym telefonie.
/// Telefon bez PRO niczego nie odbiera: do jednego Cantio łączą się różne osoby.
/// </summary>
public static class PilotPro
{
    // shortcut: PRO na słowo telefonu, bez weryfikacji zakupu; przejść na token RevenueCat, gdy pojawią się nadużycia
    public const string StatusCommand = "pro_status";
    public const string StateType     = "pro_state";
    public const string SettingKey    = "pilot_pro_until";
    public const int    GraceDays     = 30;

    /// <summary>Czy komunikat zgłasza aktywne PRO.</summary>
    public static bool ReportsActive(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            return doc.RootElement.TryGetProperty("active", out var e) && e.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Nowy termin; nigdy wcześniejszy niż zapisany (Cantio odblokowane na stałe ma datę 9999-12-31).</summary>
    public static string Extend(string? setting, DateTime utcNow) =>
        IsActive(setting, utcNow.AddDays(GraceDays)) ? setting! : utcNow.AddDays(GraceDays).ToString("O", CultureInfo.InvariantCulture);

    public static bool IsActive(string? setting, DateTime utcNow) =>
        DateTime.TryParse(setting, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var until) && utcNow < until;

    public static string BuildStateJson(bool active) => JsonSerializer.Serialize(new { type = StateType, active });
}
