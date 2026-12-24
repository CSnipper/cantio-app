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
    public Func<Task>? RefreshCategories { get; set; }
    public Func<Task>? RefreshSetlistGroups { get; set; }
    /// <summary>Przypięcie zmienione z Pilota (id zestawu, przypięty).</summary>
    public Func<int, bool, Task>? ApplyExternalPin { get; set; }
    public Func<int, Task>? SetlistDeleted { get; set; }
    /// <summary>`pin_next_week`: wykonuje przypięcie i odświeża UI/broadcasty gospodarza, zwraca podsumowanie.</summary>
    public Func<Task<PilotPinWeek.Result>>? PinNextWeek { get; set; }
    public Func<PilotStatusInfo>? Status { get; set; }
    /// <summary>`open_projection` (true) / `close_projection` (false).</summary>
    public Func<bool, Task>? Projection { get; set; }
}

/// <summary>
/// Obsługa komend Pilota, które potrzebują tylko bazy i serwera (zestawy, śpiewnik, kategorie, edycja pieśni,
/// teksty, obrazki, status, projekcja, synchronizacja z telefonu) — jedna klasa dla WPF i Linuxa. Podpina hooki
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
    private readonly Action<Action> _invokeOnUi;
    private readonly PilotSessionController _pilot;
    private readonly PilotImages.UploadStore _uploads;
    private readonly PilotImages.Scaler? _scaler;
    private readonly PilotHostCallbacks _cb;
    private readonly SemaphoreSlim _setlistGate = new(1, 1);   // otwarcie i zapisy zestawu nie mogą się przeplatać
    private int _overwrittenId;                                // wczytany zestaw, którego rekord zmienił w bazie telefon

    public PilotHostCommands(RemoteControlServer server, DatabaseService db, IPilotSetlistHost host,
        Func<Func<Task>, Task> marshal, Action<Action> invokeOnUi, PilotSessionController pilot, PilotImages.UploadStore uploads,
        PilotImages.Scaler? scaler, PilotHostCallbacks callbacks)
    {
        _server = server; _db = db; _host = host; _marshal = marshal; _invokeOnUi = invokeOnUi; _pilot = pilot;
        _uploads = uploads; _scaler = scaler; _cb = callbacks;

        // Zmiany bieżącego zestawu
        server.SetlistRemoveRequested += idx => RunOnUi(() =>
        {
            if (idx >= 0 && idx < host.SetlistItems.Count) host.RemoveAt(idx);
        });
        server.SetlistMoveRequested += (from, to) => RunOnUi(() =>
        {
            var n = host.SetlistItems.Count;
            if (from >= 0 && to >= 0 && from < n && to < n && from != to) host.Move(from, to);
        });
        server.SetlistAddRequested += songId => Fire(async () =>
        {
            var song = await db.GetSongWithVersesAsync(songId);
            if (song != null) host.AddSong(song);
        });
        // Gest „w lewo" na liście PIEŚNI w Pilocie = oko 👁 w oknie: pieśń NA EKRANIE, ale NIE w zestawie.
        server.ShowSongRequested += songId => Fire(async () =>
        {
            var song = await db.GetSongWithVersesAsync(songId);
            if (song != null) host.ShowSong(song);
        });
        server.SetlistClearRequested += () => Fire(() => { host.Clear(); return Task.CompletedTask; });
        server.SetlistRestoreRequested += (items, activeIndex) => Fire(() => RestoreAsync(items, activeIndex));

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
        server.SetlistSyncPushRequested += async (ws, rawJson) =>
        {
            await _setlistGate.WaitAsync();
            try
            {
                // Konflikt (zmiana po obu stronach) → PilotSetlistSync zwraca setlist_sync_conflict zamiast acka
                var json = await PilotSetlistSync.HandlePushAsync(db, rawJson, id => { if (id == host.LoadedSetlistId) _overwrittenId = id; });
                if (json != null) await server.SendToClientAsync(ws, json);
            }
            catch (Exception ex)
            {
                AppLog.Write("Pilot", $"setlist_sync_push: {ex.GetType().Name}: {ex.Message}" +
                                      (ex.InnerException != null ? $" | wewnętrzny: {ex.InnerException.Message}" : ""));
            }
            finally { _setlistGate.Release(); }
        };
        server.SetlistDeleteRequested += async (ws, setlistId) =>
        {
            try
            {
                var (json, existed) = await PilotSetlistSync.HandleDeleteAsync(db, setlistId);
                if (existed && _cb.SetlistDeleted != null)
                    Fire(async () => await _cb.SetlistDeleted(setlistId));
                await server.SendToClientAsync(ws, json);
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"setlist_delete: {ex.Message}"); }
        };
        server.OpenSetlistRequested += (ws, setlistId) => _ = marshal(async () =>
        {
            await _setlistGate.WaitAsync();
            try
            {
                var setlist = await db.GetSetlistWithItemsAsync(setlistId);
                if (setlist == null) return;
                _overwrittenId = 0;
                await host.OpenSetlistAsync(setlist);
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"open_setlist: {ex.Message}"); }
            finally { _setlistGate.Release(); }
        });
        async Task<bool> ProAsync() => PilotPro.IsActive(await db.GetSettingAsync(PilotPro.SettingKey), DateTime.UtcNow);
        server.ClientConnected += async ws =>
        {
            try { await server.SendToClientAsync(ws, PilotPro.BuildStateJson(await ProAsync())); }
            catch (Exception ex) { AppLog.Write("Pilot", $"pro_state: {ex.Message}"); }
        };
        server.ProStatusRequested += async (_, raw) =>
        {
            try
            {
                if (!PilotPro.ReportsActive(raw)) return;
                await db.SaveSettingAsync(PilotPro.SettingKey, PilotPro.Extend(await db.GetSettingAsync(PilotPro.SettingKey), DateTime.UtcNow));
                await server.BroadcastJsonAsync(PilotPro.BuildStateJson(true));
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"pro_status: {ex.Message}"); }
        };
        server.SetlistSaveRequested += async (ws, raw) =>
        {
            string? reason = PilotSetlistSave.ReasonBadRequest;
            int savedId = 0;
            try
            {
                if (!await ProAsync()) reason = PilotSetlistSave.ReasonPro;
                else if (PilotSetlistSave.Parse(raw) is { } request)
                    await marshal(async () =>
                    {
                        await _setlistGate.WaitAsync();
                        try
                        {
                            reason = PilotSetlistSave.Validate(request, host.LoadedSetlistId, host.SetlistItems.Count,
                                _overwrittenId != 0 && _overwrittenId == host.LoadedSetlistId);
                            if (reason != null) return;
                            savedId = await host.SaveSetlistAsync(request.AsNew ? request.Name : host.LoadedSetlistName, request.AsNew);
                            _overwrittenId = 0;
                        }
                        finally { _setlistGate.Release(); }
                    });
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"setlist_save: {ex.Message}"); reason = "error"; }
            try { await server.SendToClientAsync(ws, PilotStatus.BuildAckJson(PilotSetlistSave.Command, reason == null, ("reason", reason), ("id", savedId > 0 ? savedId : null))); }
            catch (Exception ex) { AppLog.Write("Pilot", $"setlist_save ack: {ex.Message}"); }
        };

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

        // Śpiewnik
        server.GetSongsRequested += async (ws, offset, limit) =>
        {
            // Pilot MUSI dostać odpowiedź na KAŻDE get_songs (cisza = pusta biblioteka w Pilocie). Wyjątek z odczytu
            // z bazy → strona BEZ pola total, żeby Pilot nie wisiał i nie skasował pieśni na podstawie pustej strony.
            try
            {
                var (total, items) = await db.GetSongsForSyncAsync(offset, limit);
                await server.SendToClientAsync(ws, PilotSongSync.BuildSongsDataJson(offset, total, items));
            }
            catch (Exception ex)
            {
                AppLog.Write("Pilot", $"get_songs (offset={offset}, limit={limit}) nieudany — " +
                                      $"wysyłam stronę bez pola total: {ex.GetType().Name}: {ex.Message}");
                try { await server.SendToClientAsync(ws, PilotSongSync.BuildSongsReadErrorJson(offset)); }
                catch (Exception sendEx)
                {
                    AppLog.Write("Pilot", $"get_songs: nie udało się wysłać nawet pustej strony: {sendEx.Message}");
                }
            }
        };
        server.SyncPushRequested += async (ws, rawJson) =>
        {
            try
            {
                var mapping = await db.SyncPushSongsAsync(rawJson);
                AppLog.Write("Pilot", $"sync_push: przyjęto pieśni: {mapping.Count}");
                await server.SendToClientAsync(ws, PilotSongSync.BuildSyncPushAckJson(mapping));
            }
            catch (Exception ex)
            {
                AppLog.Write("Pilot", $"sync_push: {ex.GetType().Name}: {ex.Message}" +
                                      (ex.InnerException != null ? $" | wewnętrzny: {ex.InnerException.Message}" : ""));
            }
        };
        server.SongEditCommandRequested += async (ws, raw) =>
        {
            try
            {
                var result = await PilotSongEdit.HandleAsync(db, raw);
                if (result.Response  != null) await server.SendToClientAsync(ws, result.Response);
                if (result.Broadcast != null) await server.BroadcastJsonAsync(result.Broadcast);
                if (result.Change != PilotSongEdit.SongChange.None)
                    _ = marshal(async () =>
                    {
                        try { await host.OnSongEditedAsync(result.SongId, deleted: result.Change == PilotSongEdit.SongChange.Deleted); }
                        catch (Exception ex) { AppLog.Write("Pilot", $"Odświeżenie pieśni: {ex.Message}"); }
                    });
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"Komenda edytora pieśni: {ex.Message}"); }
        };

        // Kategorie i grupy zestawów: logika (parse → operacja → odpowiedź + broadcast) siedzi w PilotCategorySync.
        server.CategoryCommandRequested += async (ws, raw) =>
        {
            try
            {
                var result = await PilotCategorySync.HandleAsync(db, raw);
                if (result.Response  != null) await server.SendToClientAsync(ws, result.Response);
                if (result.Broadcast != null) await server.BroadcastJsonAsync(result.Broadcast);
                if (result.Scope != PilotCategorySync.RefreshScope.None)
                    _ = marshal(async () =>
                    {
                        try
                        {
                            var refresh = result.Scope == PilotCategorySync.RefreshScope.Categories
                                ? _cb.RefreshCategories : _cb.RefreshSetlistGroups;
                            if (refresh != null) await refresh();
                        }
                        catch (Exception ex) { AppLog.Write("Pilot", $"Odświeżenie list: {ex.Message}"); }
                    });
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"Komenda kategorii/grup: {ex.Message}"); }
        };

        // Tekst jednorazowy: mutacja dotyczy KOLEKCJI W PAMIĘCI (bieżący zestaw), nie bazy. Dodanie rozgłasza się
        // samo (zmiana zestawu), EDYCJA W MIEJSCU nie — stąd jawny broadcast.
        server.TextItemCommandRequested += async (ws, raw) =>
        {
            try
            {
                var request = PilotTextItem.Parse(raw);
                if (request.Operation == PilotTextItem.Kind.None) return;

                if (request.Denied)
                {
                    await server.SendToClientAsync(ws, PilotTextItem.BuildDenial(request, request.Reason!));
                    return;
                }

                string? reason = null;
                await marshal(() =>
                {
                    if (request.IsAdd)
                    {
                        host.ApplyText(null, request.Title, request.Text);
                        return Task.CompletedTask;
                    }

                    var items = host.SetlistItems;
                    var item = request.Index >= 0 && request.Index < items.Count ? items[request.Index] : null;
                    reason = PilotTextItem.ValidateTarget(request.Index, items.Count, item?.IsTextItem ?? false);
                    if (reason == null) host.ApplyText(item, request.Title, request.Text);
                    return Task.CompletedTask;
                });

                await server.SendToClientAsync(ws,
                    reason == null
                        ? PilotTextItem.BuildAck(request.Operation, true)
                        : PilotTextItem.BuildDenial(request, reason));

                if (reason == null && request.IsUpdate) await pilot.BroadcastSetlistStateAsync();
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"Komenda tekstu jednorazowego: {ex.Message}"); }
        };

        // Obrazki: logika i stan uploadów w PilotImages; skaler wpina gospodarz (koder obrazów zależy od platformy).
        server.ImageCommandRequested += async (ws, raw) =>
        {
            try
            {
                var result = PilotImages.Handle(raw, ws, uploads, scaler);
                if (result.AddedImageRef != null)
                    await marshal(() => { host.AddImage(result.AddedImageRef, insertAfterSelected: true); return Task.CompletedTask; });
                if (result.Response != null) await server.SendToClientAsync(ws, result.Response);
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"Komenda obrazka: {ex.Message}"); }
        };
        server.ClientDisconnected += ws => uploads.DropOwner(ws);

        // Status i projekcja (ack na open/close wysyła sam serwer, ZANIM tu dotrze)
        server.StatusRequested += async ws =>
        {
            try
            {
                if (_cb.Status == null) return;
                PilotStatusInfo info = default;
                await marshal(() => { info = _cb.Status(); return Task.CompletedTask; });
                await server.SendToClientAsync(ws, PilotStatus.BuildStatusJson(info));
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"status: {ex.Message}"); }
        };
        server.ProjectionRequested += (ws, open) =>
        {
            if (_cb.Projection == null) return;
            _ = marshal(async () =>
            {
                try { await _cb.Projection(open); }
                catch (Exception ex) { AppLog.Write("Pilot", $"Projekcja z Pilota: {ex.Message}"); }
            });
        };
    }

    // Remove/Move: synchronicznie jak PilotSessionController (odbiór serwera działa na wątku UI, więc Invoke idzie inline;
    // NIE czekać .Wait/GetResult na InvokeAsync z wątku UI — to zawieszało serwer Linuxa).
    private void RunOnUi(Action action) =>
        _invokeOnUi(() =>
        {
            try { action(); }
            catch (Exception ex) { AppLog.Write("Pilot", $"Komenda zestawu: {ex.Message}"); }
        });

    // Zadanie w tle bez awaitu: wyjątek trafia do logu zamiast do niezaobserwowanego Task.
    private void Fire(Func<Task> action) =>
        _ = _marshal(async () =>
        {
            try { await action(); }
            catch (Exception ex) { AppLog.Write("Pilot", $"Komenda z Pilota: {ex.Message}"); }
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
