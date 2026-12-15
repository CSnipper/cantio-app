using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Cantio.Helpers;
using Cantio.Services;
using Microsoft.EntityFrameworkCore;

namespace Cantio.Linux;

/// <summary>
/// Start bezpieczny: baza TYLKO istniejąca (nigdy nie tworzymy pustej), odmowa dla bazy nowszej niż program,
/// migracje starszej z kopią zapasową, tryb pracy z bazy tylko logowany (Linux zawsze = projekcja + serwer Pilota),
/// zestaw z <c>last_setlist_id</c>. Każda porażka: komunikat na ekranie + log, program czeka na zamknięcie.
/// </summary>
internal static class Startup
{
    /// <summary>true = projekcja i serwer działają (wtedy Esc w pełnym ekranie nie zamyka).</summary>
    public static bool Running { get; private set; }

    private static ProjectionCanvas _canvas = null!;
    private static Window? _window;
    private static RemoteControlServer? _server;
    private static string _notice = "";
    private static string _pin = "";
    private static readonly HashSet<System.Net.WebSockets.WebSocket> Connected = [];

    public static async Task RunAsync(Window window, ProjectionCanvas canvas)
    {
        _canvas = canvas;
        _window = window;
        window.Closed += (_, _) => { _server?.Stop(); AppLog.Write("Linux", "Zamknięto."); };
        AppLog.WriteSessionStart();
        try { await BootAsync(window, canvas); }
        catch (Exception ex)
        {
            AppLog.Write("Linux", $"BŁĄD STARTU: {ex}");
            Fail($"Błąd startu: {ex.Message}");
        }
    }

    private static void AddNotice(string text)
    {
        _notice = _notice.Length > 0 ? _notice + "\n" + text : text;
        AppLog.Write("Linux", text);
    }

    private static void Fail(string message)
    {
        AppLog.Write("Linux", message.Replace("\n", " "));
        Running = false; // Esc zamyka program także w pełnym ekranie
        _canvas.SetOverlay(message + "\n\nEsc lub Alt+F4 zamyka program.");
    }

    private static async Task BootAsync(Window window, ProjectionCanvas canvas)
    {
        var dbPath = AppPaths.DbPath;
        AppLog.Write("Linux", $"Baza: {dbPath}");

        // PRZED jakimkolwiek new CantioDbContext(): SQLite sam utworzyłby pusty plik.
        if (!File.Exists(dbPath))
        {
            var dir = Path.GetDirectoryName(dbPath) ?? ".";
            var other = Directory.Exists(dir)
                ? Directory.EnumerateFiles(dir).Select(Path.GetFileName)
                    .FirstOrDefault(n => n != null && n.Equals(Path.GetFileName(dbPath), StringComparison.OrdinalIgnoreCase))
                : null;
            Fail($"Brak bazy danych: {dbPath}" +
                 (other != null ? $"\nW tym katalogu jest plik \"{other}\" - nazwa musi mieć dokładnie taką wielkość liter." : ""));
            return;
        }
        if (new FileInfo(dbPath).Length == 0) { Fail($"Plik bazy jest pusty: {dbPath}"); return; }

        List<string> applied, known, pending;
        await using (var ctx = new CantioDbContext())
        {
            applied = (await ctx.Database.GetAppliedMigrationsAsync()).ToList();
            known = ctx.Database.GetMigrations().ToList();
            pending = (await ctx.Database.GetPendingMigrationsAsync()).ToList();
        }
        var unknown = applied.Except(known).ToList();
        if (unknown.Count > 0)
        {
            Fail($"Baza jest NOWSZA niż program (nieznane migracje: {string.Join(", ", unknown)}). Odmowa startu, baza nietknięta:\n{dbPath}");
            return;
        }
        if (pending.Count > 0)
        {
            var backup = DbBackup.CreateBeforeMigration(dbPath, pending);
            if (backup == null)
            {
                Fail($"Nie udało się zrobić kopii bazy przed aktualizacją - program nie zmieni bazy:\n{dbPath}");
                return;
            }
            AppLog.Write("Linux", $"Migracja starszej bazy ({pending.Count}); kopia: {backup}");
            await using var ctx = new CantioDbContext();
            await ctx.Database.MigrateAsync();
        }

        var db = new DatabaseService();
        var mode = await db.GetSettingAsync(AppMode.SettingKey);
        AppLog.Write("Linux", $"app_mode w bazie = \"{mode}\" - zignorowane (Linux: zawsze projekcja + serwer Pilota)");

        // Obszar pomiaru = obszar rysowania; dopasuje go Resized, gdy system zmieni rozmiar okna.
        var size = canvas.Bounds.Size;
        if (size.Width < 1 || size.Height < 1) size = window.ClientSize;
        if (size.Width < 1 || size.Height < 1) size = new Avalonia.Size(1920, 1080);
        var session = new ProjectionSession(db, new AvaloniaTextMeasurer(), size.Width, size.Height);
        canvas.Attach(session, db);
        canvas.Resized += s => { if (s.Width >= 1 && s.Height >= 1) session.Resize(s.Width, s.Height); };
        Running = true;

        await StartServerAsync(db, session);

        var idText = await db.GetSettingAsync("last_setlist_id");
        if (!int.TryParse(idText, out var setlistId) || setlistId <= 0)
        {
            AddNotice("Brak zestawu do wczytania (last_setlist_id puste).");
        }
        else if (!await session.LoadSetlistAsync(setlistId))
        {
            AddNotice($"Nie ma zestawu o id {setlistId} (last_setlist_id).");
        }
        else AppLog.Write("Linux", $"Zestaw {setlistId} \"{session.LoadedSetlistName}\": {session.SetlistItems.Count} pozycji, {session.Slides.Count} slajdów pierwszej");
        RefreshOverlay();
    }

    private static async Task StartServerAsync(DatabaseService db, ProjectionSession session)
    {
        var server = _server = new RemoteControlServer();
        int port = int.TryParse(await db.GetSettingAsync("pilot_port"), out var p) && p is > 0 and < 65536 ? p : 8765;
        server.RequirePin = await db.GetSettingAsync("pilot_require_pin") != "0";
        _pin = await db.GetSettingAsync("pilot_pin") ?? "";
        if (_pin.Length != 4)
        {
            _pin = RemoteControlServer.GeneratePin();
            await db.SaveSettingAsync("pilot_pin", _pin);
        }
        server.Pin = _pin;
        var tokensJson = await db.GetSettingAsync("pilot_tokens");
        if (!string.IsNullOrWhiteSpace(tokensJson))
        {
            try { server.SetTokens(JsonSerializer.Deserialize<List<string>>(tokensJson) ?? []); }
            catch { AppLog.Write("Linux", "pilot_tokens uszkodzone - parowanie od nowa."); }
        }

        var pilot = new PilotSessionController(server, session, a => Dispatcher.UIThread.Invoke(a));

        // Podpisy obchodów pod przypiętymi zestawami: przeliczane przy zmianie przypięć i przy każdym połączeniu klienta.
        var captions = new List<KeyValuePair<int, string>>();
        async Task ReloadPinnedAsync(bool broadcast)
        {
            var list = await db.GetPinnedSetlistsAsync();
            var map = PinnedCelebrations.Build(list.Select(s => new PinnedCelebrations.PinnedRef(s.Id, s.Name)),
                DateOnly.FromDateTime(DateTime.Today), PilotPinWeek.Days, await PilotPinWeek.DioceseAsync(db));
            captions = list.Where(s => map.ContainsKey(s.Id)).Select(s => new KeyValuePair<int, string>(s.Id, map[s.Id])).ToList();
            if (broadcast) _ = server.BroadcastJsonAsync(PilotPinWeek.BuildCelebrationsJson(captions));
        }
        var callbacks = new PilotHostCallbacks
        {
            PinnedCaptions   = () => captions,
            ApplyExternalPin = (_, _) => ReloadPinnedAsync(broadcast: true),
            SetlistDeleted   = id => { session.DetachSetlist(id); return ReloadPinnedAsync(broadcast: true); },
            PinNextWeek      = async () =>
            {
                var result = await PilotPinWeek.RunAsync(db, DateOnly.FromDateTime(DateTime.Today), await PilotPinWeek.DioceseAsync(db));
                foreach (var id in result.ChangedIds.Concat(result.AlsoBroadcastIds))
                    _ = server.BroadcastJsonAsync(PilotSetlistPin.BuildPinnedJson(id, true, result.WeeklyIds.Contains(id)));
                await ReloadPinnedAsync(broadcast: true);
                return result;
            },
            // Linux: projekcja otwarta = ekran niewygaszony; wygaszenie zastępuje „zdjęcie z ekranu".
            Status = () => new PilotStatusInfo(
                Version:          PilotStatus.AppVersion(),
                Mode:             AppMode.ToSettingValue(AppModeKind.Server),
                ProjectionOpen:   !session.ScreenBlanked,
                ProjectionScreen: session.ScreenBlanked ? -1 : 0,
                ScreenCount:      Math.Max(1, _window?.Screens?.ScreenCount ?? 1),
                PairedDevices:    server.Tokens.Count,
                UptimeSeconds:    PilotStatus.UptimeSeconds()),
            Projection       = open => { session.SetBlanked(!open); return Task.CompletedTask; },
        };
        _ = new PilotHostCommands(server, db, session, f => Dispatcher.UIThread.InvokeAsync(f), pilot,
            new PilotImages.UploadStore(), PilotImageScaler.Scale, callbacks);

        // Zapis tokenów: zawsze aktualna lista serwera (FIFO, max 20), zapisy jeden po drugim.
        var saveGate = new SemaphoreSlim(1, 1);
        server.TokenIssued += token => { _ = SaveTokensAsync(); };
        async Task SaveTokensAsync()
        {
            await saveGate.WaitAsync();
            try { await db.SaveSettingAsync("pilot_tokens", JsonSerializer.Serialize(server.Tokens)); }
            catch (Exception ex) { AppLog.Write("Linux", $"Zapis pilot_tokens: {ex.Message}"); }
            finally { saveGate.Release(); }
            Dispatcher.UIThread.Post(RefreshOverlay);
        }

        server.ClientConnected += async ws =>
        {
            Dispatcher.UIThread.Post(() => { Connected.Add(ws); RefreshOverlay(); });
            try
            {
                var cats = await db.GetCategoriesAsync();
                await server.SendToClientAsync(ws, PilotCategorySync.BuildCategoriesJson(cats));
                // Stan sesji czytany na wątku UI (kontynuacje po await wracają na UI), wysyłka asynchroniczna.
                await Dispatcher.UIThread.InvokeAsync(() => pilot.SendStateToAsync(ws));
                await ReloadPinnedAsync(broadcast: false);
                await server.SendToClientAsync(ws, PilotPinWeek.BuildCelebrationsJson(captions));
            }
            catch (Exception ex) { AppLog.Write("Linux", $"client_connected: {ex.Message}"); }
        };
        server.ClientDisconnected += ws => Dispatcher.UIThread.Post(() => { Connected.Remove(ws); RefreshOverlay(); });
        server.ClientRejected += info => AppLog.Write("Linux", $"Pilot odrzucony: {info}");

        try { server.Start(port); }
        catch (Exception ex)
        {
            AddNotice($"Serwer Pilota nie wystartował na porcie {port}: {ex.Message}");
            return;
        }
        AppLog.Write("Linux", $"Serwer Pilota: port {port}, {(server.RequirePin ? "PIN wymagany" : "PIN wyłączony")}, adresy {string.Join(", ", LocalIps())}, tokenów {server.Tokens.Count}");
    }

    /// <summary>Komunikat na wygaszonym ekranie: uwaga startowa + adres Pilota, dopóki nikt nie jest połączony (z PIN-em, gdy wymagany).</summary>
    private static void RefreshOverlay()
    {
        var lines = new List<string>();
        if (_notice.Length > 0) lines.Add(_notice);
        if (_server is { IsRunning: true } s && Connected.Count == 0)
        {
            if (lines.Count > 0) lines.Add("");
            lines.Add("Cantio - Pilot");
            foreach (var ip in LocalIps()) lines.Add($"{ip}:{s.Port}");
            // Inaczej niż WPF: PIN także przy zapamiętanych tokenach, bo Pilot trzyma token per IP:port,
            // więc telefon sparowany z innym komputerem (Windows) i tak poprosi tu o PIN.
            if (s.RequirePin) lines.Add($"PIN: {_pin}");
        }
        _canvas.SetOverlay(lines.Count == 0 ? null : string.Join("\n", lines));
    }

    /// <summary>IPv4 działających interfejsów bez pętli zwrotnej i APIPA (jak WPF) — mini PC bywa w LAN i Wi-Fi naraz.</summary>
    private static List<string> LocalIps()
    {
        var result = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = ua.Address.ToString();
                    if (!ip.StartsWith("169.254.") && !result.Contains(ip)) result.Add(ip);
                }
            }
        }
        catch { }
        if (result.Count == 0) result.Add("localhost");
        return result;
    }
}
