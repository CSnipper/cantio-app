using Cantio.Services;

namespace Cantio.Linux;

/// <summary>
/// Operacje okna operatora, które muszą dotrzeć do Pilota (D11, P6): przypinanie zestawów. Bez zależności od Avalonii
/// (harness kompiluje ten plik). Te same funkcje woła Pilot (<c>PinNextWeek</c>) i okno - jedna ścieżka, nie kopia.
/// <c>reloadPinned(true)</c> jest JEDYNYM miejscem odświeżenia listy w oknie i broadcastu podpisów obchodów.
/// </summary>
internal sealed class OperatorHost(DatabaseService db, RemoteControlServer server, Func<bool, Task> reloadPinned)
{
    /// <summary>Wysyłka bez czekania: wyjątek idzie do logu, nie ginie w niezaobserwowanym zadaniu.</summary>
    private async Task BroadcastAsync(string json)
    {
        try { await server.BroadcastJsonAsync(json); }
        catch (Exception ex) { AppLog.Write("Linux", $"Broadcast przypięcia: {ex.Message}"); }
    }

    /// <summary>Przypięcie/odpięcie z okna: zapis (bez UpdatedAt), JEDEN <c>setlist_pinned</c> do klientów (jak <c>SetlistPinChanged</c> w WPF), odświeżenie. false = zestawu już nie ma.</summary>
    public async Task<bool> SetPinnedAsync(int setlistId, bool pinned)
    {
        if (!await db.SetSetlistPinnedAsync(setlistId, pinned)) return false;
        _ = BroadcastAsync(PilotSetlistPin.BuildPinnedJson(setlistId, pinned, await db.IsSetlistWeeklyAsync(setlistId)));
        await reloadPinned(true);
        return true;
    }

    /// <summary>„Przypnij tydzień": wspólny rdzeń przycisku i komendy <c>pin_next_week</c> z Pilota.</summary>
    public async Task<PilotPinWeek.Result> PinNextWeekAsync()
    {
        var result = await PilotPinWeek.RunAsync(db, DateOnly.FromDateTime(DateTime.Today), await PilotPinWeek.DioceseAsync(db));
        foreach (var id in result.ChangedIds.Concat(result.AlsoBroadcastIds))
            _ = BroadcastAsync(PilotSetlistPin.BuildPinnedJson(id, true, result.WeeklyIds.Contains(id)));
        await reloadPinned(true);
        return result;
    }
}
