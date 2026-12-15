using System.Net.WebSockets;
using System.Text.Json;

namespace Cantio.Services;

/// <summary>
/// To, czego komendy zestawów/śpiewnika z Pilota potrzebują od gospodarza POZA bazą i serwerem —
/// odświeżenie jego UI i rzeczy zależne od okna. Pole null = brak (nic do odświeżenia).
/// Wywoływane na wątku UI (przez marshaller <see cref="PilotHostCommands"/>).
/// </summary>
public sealed class PilotHostCallbacks
{
    /// <summary>Podpisy obchodów pod przypiętymi zestawami (id → podpis); null = pusta lista.</summary>
    public Func<IEnumerable<KeyValuePair<int, string>>>? PinnedCaptions { get; set; }
    /// <summary>Przypięcie zmienione z Pilota (id zestawu, przypięty).</summary>
    public Func<int, bool, Task>? ApplyExternalPin { get; set; }
    public Func<int, Task>? SetlistDeleted { get; set; }
    /// <summary>`pin_next_week`: wykonuje przypięcie i odświeża UI/broadcasty gospodarza, zwraca podsumowanie.</summary>
    public Func<Task<PilotPinWeek.Result>>? PinNextWeek { get; set; }
}

/// <summary>
/// Obsługa komend Pilota, które potrzebują tylko bazy i serwera (zestawy: zmiany bieżącego, zapisane w bazie,
/// przypinanie) — jedna klasa dla WPF i Linuxa. Podpina hooki
/// <see cref="RemoteControlServer"/>; zmiany bieżącego zestawu idą przez <see cref="IPilotSetlistHost"/>, a odświeżenie
/// UI gospodarza przez <see cref="PilotHostCallbacks"/>. Stan sesji dotykany WYŁĄCZNIE przez <c>marshal</c>
/// (WPF: <c>Dispatcher.InvokeAsync</c>, Linux: <c>Dispatcher.UIThread.InvokeAsync</c>).
/// Kolejność odpowiedzi i broadcastów jest ta sama co w dawnym <c>MainWindow</c> (WPF ma jej nie zmienić).
/// </summary>
public sealed class PilotHostCommands
{
    private readonly RemoteControlServer _server;
    private readonly DatabaseService _db;
    private readonly IPilotSetlistHost _host;
    private readonly Func<Func<Task>, Task> _marshal;
    private readonly PilotSessionController _pilot;
    private readonly PilotHostCallbacks _cb;

    public PilotHostCommands(RemoteControlServer server, DatabaseService db, IPilotSetlistHost host,
        Func<Func<Task>, Task> marshal, PilotSessionController pilot, PilotHostCallbacks callbacks)
    {
        _server = server; _db = db; _host = host; _marshal = marshal; _pilot = pilot;
        _cb = callbacks;

        // Zmiany bieżącego zestawu
        server.SetlistRemoveRequested += idx => RunQueued(() =>
        {
            if (idx >= 0 && idx < host.SetlistItems.Count) host.RemoveAt(idx);
        });
        server.SetlistMoveRequested += (from, to) => RunQueued(() =>
        {
            var n = host.SetlistItems.Count;
            if (from >= 0 && to >= 0 && from < n && to < n && from != to) host.Move(from, to);
        });
        server.SetlistAddRequested += songId => _ = marshal(async () =>
        {
            var song = await db.GetSongWithVersesAsync(songId);
            if (song != null) host.AddSong(song);
        });
        server.SetlistClearRequested += () => _ = marshal(() => { host.Clear(); return Task.CompletedTask; });
        server.SetlistRestoreRequested += (items, activeIndex) => _ = marshal(() => RestoreAsync(items, activeIndex));

        // Zestawy zapisane w bazie
        server.GetSetlistsRequested += async ws =>
        {
            try { await server.SendToClientAsync(ws, await PilotSetlistSync.BuildSetlistsJsonAsync(db)); }
            catch (Exception ex) { AppLog.Write("Pilot", $"get_setlists: {ex.Message}"); }
        };
        server.GetSetlistDetailRequested += async (ws, setlistId) =>
        {
            try
            {
                var detail = await db.GetSetlistDetailAsync(setlistId);
                if (detail == null) return;
                await server.SendToClientAsync(ws, PilotSetlistSync.BuildSetlistDetailJson(detail.Value));
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"get_setlist_detail: {ex.Message}"); }
        };
        server.SetlistDeleteRequested += async (ws, setlistId) =>
        {
            try
            {
                var (json, existed) = await PilotSetlistSync.HandleDeleteAsync(db, setlistId);
                if (existed && _cb.SetlistDeleted != null)
                    _ = marshal(async () => await _cb.SetlistDeleted(setlistId));
                await server.SendToClientAsync(ws, json);
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"setlist_delete: {ex.Message}"); }
        };
        server.OpenSetlistRequested += (ws, setlistId) => _ = marshal(async () =>
        {
            try
            {
                var setlist = await db.GetSetlistWithItemsAsync(setlistId);
                if (setlist == null) return;
                await host.OpenSetlistAsync(setlist);
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"open_setlist: {ex.Message}"); }
        });

        // Przypinanie
        server.SetlistPinCommandRequested += async (ws, raw) =>
        {
            try
            {
                var result = await PilotSetlistPin.HandleAsync(db, raw);
                if (result.Response  != null) await server.SendToClientAsync(ws, result.Response);
                if (result.Broadcast != null) await server.BroadcastJsonAsync(result.Broadcast);
                if (result.Changed && _cb.ApplyExternalPin != null)
                    _ = marshal(async () =>
                    {
                        try { await _cb.ApplyExternalPin(result.DesktopId, result.Pinned); }
                        catch (Exception ex) { AppLog.Write("Pilot", $"Odświeżenie PRZYPIĘTYCH: {ex.Message}"); }
                    });
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"Komenda przypięcia: {ex.Message}"); }
        };
        server.PinNextWeekRequested += async ws =>
        {
            try
            {
                if (_cb.PinNextWeek == null) return;
                PilotPinWeek.Result result = default!;
                await marshal(async () => result = await _cb.PinNextWeek());
                await server.SendToClientAsync(ws, PilotPinWeek.BuildAckJson(result));
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"Komenda przypnij tydzień: {ex.Message}"); }
        };
    }

    /// <summary>Komunikat `pinned_celebrations` z bieżących podpisów gospodarza (broadcast i wysyłka przy połączeniu).</summary>
    public string BuildCelebrationsJson() =>
        PilotPinWeek.BuildCelebrationsJson(_cb.PinnedCaptions?.Invoke() ?? []);

    // Kolejność względem następnych komend zapewnia kolejka marshallera (FIFO), więc wątek serwera nie czeka na wykonanie.
    // (Blokujące czekanie na wątek UI Avalonii zawieszało serwer Linuxa; WPF dawniej czekał przez Dispatcher.Invoke.)
    private void RunQueued(Action action) =>
        _ = _marshal(() =>
        {
            try { action(); }
            catch (Exception ex) { AppLog.Write("Pilot", $"Komenda zestawu: {ex.Message}"); }
            return Task.CompletedTask;
        });

    private async Task RestoreAsync(PilotSetlistItems.Entry[] items, int activeIndex)
    {
        _host.Clear();
        foreach (var entry in items)
        {
            // Tekst jednorazowy wraca z pełną treścią (tą samą ścieżką co przycisk 📝), pieśń po ID.
            if (entry.IsText)
            {
                _host.ApplyText(null, entry.CustomTitle, entry.CustomText);
                continue;
            }
            // Obrazek wraca, o ile gospodarz MA jego plik — telefon przysyła sam ref.
            // Brak pliku = pozycja pomijana bez błędu (zestaw mógł powstać na innym PC).
            if (entry.IsImage)
            {
                if (PilotImages.RefExists(entry.ImageRef))
                    _host.AddImage(entry.ImageRef!, insertAfterSelected: false);
                else
                    AppLog.Write("Pilot", $"Wczytanie zestawu: pozycja-obrazek pominięta, brak pliku „{entry.ImageRef}”");
                continue;
            }
            var song = await _db.GetSongWithVersesAsync(entry.Id);
            if (song != null) _host.AddSong(song);
        }
        // Dodawanie zostawia aktywną OSTATNIĄ dodaną pozycję; aktywna ma być ta podświetlona na telefonie.
        var idx = SetlistRestore.ResolveActiveIndex(activeIndex, _host.SetlistItems.Count);
        if (idx >= 0) _host.ShowSetlistItem(idx);
    }
}
