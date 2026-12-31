using System.Text.Json;
using Cantio.Services;

namespace Cantio.Linux;

/// <summary>Stan serwera Pilota dla zakładki USTAWIENIA (te same dane, co pasek stanu).</summary>
internal sealed record PilotPanelInfo(bool Running, IReadOnlyList<string> Addresses, string Pin, int Connected, int Paired);

/// <summary>Czyste reguły zakładki USTAWIENIA, bez Avalonii (testuje je harness).</summary>
internal static class SettingsRules
{
    /// <param name="Sentence">null = pokazać listę ekranów; inaczej zdanie, dlaczego nie ma czego wybierać.</param>
    /// <param name="Selected">Ekran, na którym projekcja faktycznie jest.</param>
    public sealed record ScreenChoice(string? Sentence, int Selected);

    /// <summary>Jak <c>Startup.PickScreen</c>: przy 2+ ekranach główny (okno operatora) nigdy nie dostaje projekcji.</summary>
    public static ScreenChoice Screens(IReadOnlyList<PilotSystemSettings.ScreenInfo> screens, int saved)
    {
        var free = screens.Where(s => !s.Primary).Select(s => s.Index).ToList();
        int selected = screens.Count == 0 ? 0 : Math.Clamp(saved, 0, screens.Count - 1);
        if (screens.Count > 1 && screens[selected].Primary && free.Count > 0) selected = free[0];
        if (free.Count >= 2) return new(null, selected);
        return new(screens.Count > 1
            ? "Są dwa ekrany. Na głównym jest okno operatora, więc projekcja idzie zawsze na drugi i nie ma czego wybierać."
            : "Podłączony jest tylko jeden ekran, więc nie ma czego wybierać: projekcja pokazuje się na tym samym ekranie co okno operatora.",
            selected);
    }

    public static string SystemJson(string key, object value) => SetJson(PilotSystemSettings.SetCommand, key, value);

    public static string DisplayJson(string key, object value) => SetJson("set_display_settings", key, value);

    private static string SetJson(string type, string key, object value) =>
        JsonSerializer.Serialize(new { type, settings = new Dictionary<string, object> { [key] = value } });

    public static bool AckTrue(string? ack, string field = "ok")
    {
        if (ack == null) return false;
        using var doc = JsonDocument.Parse(ack);
        return doc.RootElement.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.True;
    }

    /// <summary>Komunikat po odmowie; sam ack nie trafia do logu ani na ekran (bywa w nim PIN).</summary>
    public static string Refusal(string? ack)
    {
        if (ack == null) return "Nie zapisano zmiany (szczegóły w logu).";
        using var doc = JsonDocument.Parse(ack);
        var reason = doc.RootElement.TryGetProperty("reason", out var r) ? r.GetString() : null;
        return reason == PilotSystemSettings.ReasonInvalidValue
            ? "Nie zapisano: niedozwolona wartość."
            : "Nie zapisano: tej zmiany nie da się teraz wykonać.";
    }
}
