using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Cantio.Helpers;
using Cantio.Services;
using Microsoft.EntityFrameworkCore;

namespace Cantio.Linux;

/// <summary>
/// Start bezpieczny: baza TYLKO istniejąca (nigdy nie tworzymy pustej), odmowa dla bazy nowszej niż program,
/// migracje starszej z kopią zapasową, tryb pracy rozstrzygnięty wcześniej w <c>Program</c> (serwer albo desktop z oknem
/// operatora), zestaw z <c>last_setlist_id</c>. Każda porażka: komunikat (serwer: na ekranie projekcji, desktop: w pasku
/// operatora) + log, program czeka na zamknięcie.
/// </summary>
internal static class Startup
{
    /// <summary>true = projekcja i serwer działają (wtedy Esc w pełnym ekranie nie zamyka).</summary>
    public static bool Running { get; private set; }

    /// <summary>true = pokazany ekran błędu startu (Esc kończy kodem "stop"); samo <c>!Running</c> bywa też zwykłym rozruchem.</summary>
    public static bool Failed { get; private set; }

    private static ProjectionCanvas _canvas = null!;
    private static Window? _window;
    private static OperatorWindow? _operator;   // null = tryb serwerowy; komunikaty i PIN idą wtedy na ekran projekcji (D4)
    private static ProjectionSession? _session;
    private static OperatorHost? _host;         // przypinanie z okna operatora (D11); ustawiany w StartServerAsync
    private static PilotAdminCommands? _admin;  // ustawienia z okna operatora; ustawiany w StartServerAsync
    private static DevicesHost? _devices;        // pasek i panel urządzeń w oknie operatora
    private static RemoteControlServer? _server;
    private static string _notice = "";
    private static string _pin = "";
    private static string? _serverFailure;
    private static Timer? _retryTimer;
    private static readonly HashSet<System.Net.WebSockets.WebSocket> Connected = [];
    // Serwer wstaje przed UsbUpdater: komendy update_* z tego okna czekają, zamiast ginąć w ciszy.
    private static readonly TaskCompletionSource<IPilotUpdateHost?> UpdateHost = new();

    public static async Task RunAsync(Window window, ProjectionCanvas canvas, OperatorWindow? op = null)
    {
        _canvas = canvas;
        _window = window;
        _operator = op;
        (op ?? window).Closed += (_, _) => { _retryTimer?.Dispose(); _server?.Stop(); NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged; AppLog.Write("Linux", "Zamknięto."); };
        AppLog.WriteSessionStart();
        try { await BootAsync(window, canvas); }
        catch (Exception ex)
        {
            AppLog.Write("Linux", $"BŁĄD STARTU: {ex}");
            Fail($"Błąd startu: {ex.Message}");
        }
        finally { UpdateHost.TrySetResult(null); }   // start urwany przed UsbUpdater: komendy update_* nie czekają w pamięci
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
        Failed = true;
        if (_operator != null) _operator.SetStatus(message + "\n\nEsc lub Ctrl+Q zatrzymuje program, X też (kod stop).", null, error: true);
        else _canvas.SetOverlay(message + "\n\nEsc zatrzymuje program (Alt+F4 zamyka go, ale pętla nadzorcza uruchomi go ponownie).");
        // AC7: błąd startu w próbie nowej wersji to awaria - pętla liczy wyjście kodem 1 i po 3 wraca do poprzedniej.
        if (UpdateMarkers.InTrial(AppPaths.Root))
        {
            AppLog.Write("Linux", "Błąd startu w próbie nowej wersji - wyjście kodem 1.");
            // Post: błąd może wypaść jeszcze przed główną pętlą Avalonii.
            Dispatcher.UIThread.Post(() => (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown(1));
        }
    }

    /// <summary>Po zamknięciu okien: operacja na bazie (także zlecona z telefonu) i zmiana sieci kończą się, zanim proces zniknie.</summary>
    public static void WaitForMaintenance()
    {
        var until = DateTime.UtcNow.AddMinutes(5);
        while ((_admin?.MaintenanceBusy == true || Network.Changing) && DateTime.UtcNow < until) Thread.Sleep(100);
    }

    private static async Task BootAsync(Window window, ProjectionCanvas canvas)
    {
        var dbPath = AppPaths.DbPath;
        AppLog.Write("Linux", $"Baza: {dbPath}");

        // Baza startowa z paczki została skopiowana w Program.Main (tryb zależy od bazy). PRZED jakimkolwiek new CantioDbContext(): SQLite sam utworzyłby pusty plik.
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

        WorkCopy.Clean();   // kopia robocza po przerwanym przywracaniu albo imporcie

        // D5: kopia przy każdym starcie, przed migracjami; nieudana nie blokuje startu.
        if (DbBackup.CreateAtStart(dbPath) == null)
            AddNotice("Nie udało się zrobić kopii bazy przy starcie (szczegóły w logu).");

        // Przywracanie bazy z Pilota jest odroczone (restart kodem 3): podmiana PO kopii startowej (zabezpiecza stan sprzed), PRZED otwarciem bazy.
        var restored = MaintenanceOps.ApplyPendingRestore(dbPath);
        if (restored != null) AddNotice(restored == "ok" ? "Baza zastąpiona (przywrócenie z kopii albo import ZIP)." : restored);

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
        await BaseIdentity.EnsureAsync(db);
        // Tryb żyje w initial_mode.cfg obok bazy (czyta go Program.Main); Pilot i okno zapisują tam, nie do bazy (D9).
        var dataDir = Path.GetDirectoryName(dbPath) ?? ".";
        PilotSystemSettings.Mode = new PilotSystemSettings.ModePort(
            () => AppMode.ParseLinux(AppMode.ReadConfigFile(dataDir)),
            mode => AppMode.WriteConfigFile(dataDir, mode));
        PilotSystemSettings.LoadLastSetlistWhenMissing = true;
        await PilotSystemSettings.KeepLoadingLastSetlistAsync(db);
        MaintenanceOps.DeferRestore = true;   // restore_db z Pilota: podmiana przy następnym starcie (zob. ApplyPendingRestore)
        // Autostart robi instalator (autostart Openboxa) - wartość stała true, zapis = unavailable.
        PilotSystemSettings.RunOnStartup = new PilotSystemSettings.RunOnStartupPort(() => true, _ => { }, Writable: false);

        // Ekran projekcji z bazy (jak WPF: indeks poza zakresem = ostatni ekran); serwer bez ustawienia zostaje, gdzie okno dał system,
        // desktop domyślnie ekran 1 (WPF: projection_screen ?? 1; operator jest na głównym).
        int? startScreen = int.TryParse(await db.GetSettingAsync("projection_screen"), out var ps) ? ps : _operator != null ? 1 : null;

        Avalonia.Size size;
        if (_operator != null) size = ProjectionSize(startScreen ?? 1);   // zminimalizowane okno ma 0x0, więc rozmiar bierzemy z ekranu
        else
        {
            // Obszar pomiaru = obszar rysowania; dopasuje go Resized, gdy system zmieni rozmiar okna.
            size = canvas.Bounds.Size;
            if (size.Width < 1 || size.Height < 1) size = window.ClientSize;
            if (size.Width < 1 || size.Height < 1) size = new Avalonia.Size(1920, 1080);
        }
        var session = _session = new ProjectionSession(db, new AvaloniaTextMeasurer(), size.Width, size.Height, prefetch: true);
        canvas.Attach(session, db);
        if (_operator == null) canvas.Resized += s => { if (s.Width >= 1 && s.Height >= 1) session.Resize(s.Width, s.Height); };
        Running = true;

        if (!Program.Windowed && startScreen is int screenIndex) await MoveToScreenAsync(screenIndex);

        await StartServerAsync(db, session);

        var idText = await db.GetSettingAsync("last_setlist_id");
        if (!PilotSystemSettings.LoadsLastSetlist(await db.GetSettingAsync(PilotSystemSettings.KeyLoadLastSetlist)))
        {
            AppLog.Write("Linux", "Wczytywanie ostatniego zestawu wyłączone (load_last_setlist).");
        }
        else if (!int.TryParse(idText, out var setlistId) || setlistId <= 0)
        {
            AddNotice("Brak zestawu do wczytania (last_setlist_id puste).");
        }
        else if (!await session.LoadSetlistAsync(setlistId))
        {
            AddNotice($"Nie ma zestawu o id {setlistId} (last_setlist_id).");
        }
        else AppLog.Write("Linux", $"Zestaw {setlistId} \"{session.LoadedSetlistName}\": {session.SetlistItems.Count} pozycji, {session.Slides.Count} slajdów pierwszej");
        if (_operator != null)
            await _operator.AttachAsync(session, db, _host, new SettingsContext(_admin!, _devices!, PilotPanel, RequestRestart));
        Perf.Mark("AttachAsync zakończone");
        RefreshOverlay();
        // Aktualizacja z pendrive'a (6a) i komunikat o powrocie do starej wersji: dopiero po udanym starcie.
        var updater = UsbUpdater.Start(session, _operator, canvas, (Window?)_operator ?? window);
        if (_operator != null) _operator.Updater = updater;
        UpdateHost.TrySetResult(updater);
        if (Perf.Auto)
        {
            if (!Program.MeasurementCopy) AppLog.Write("Perf", "CANTIO_PERF=auto pominięte – tylko na kopii w katalogu pomiar (--db <katalog>/pomiar/cantio.db).");
            else if (_operator != null) _ = PerfScenario.RunAsync(_operator, session, db);
            else AppLog.Write("Perf", "CANTIO_PERF=auto działa tylko w trybie desktop - pominięto.");
        }
    }

    private static async Task StartServerAsync(DatabaseService db, ProjectionSession session)
    {
        PilotSystemSettings.ForceRequirePin = true;   // Pilot ma widzieć to, co robi serwer (zawsze PIN)
        var server = _server = new RemoteControlServer();
        server.BaseInfoProvider = () => BaseIdentity.Read(db);
        // Próba portu niepotwierdzona przed zamknięciem programu (D3): wraca poprzedni port, klucz znika.
        if (PilotPortTrial.RestoreOnStart(await db.GetSettingAsync(PilotPortTrial.Key)) is int restoredPort)
        {
            await db.SaveSettingAsync("pilot_port", restoredPort.ToString());
            AddNotice($"Zmiana portu nie została potwierdzona - przywrócono port {restoredPort}.");
        }
        await db.DeleteSettingAsync(PilotPortTrial.Key);
        int port = int.TryParse(await db.GetSettingAsync("pilot_port"), out var p) && p is > 0 and < 65536 ? p : 8765;
        // Linux: minipc bez klawiatury, konserwacja (restore, clear) zdalnie - PIN/token wymagany zawsze, niezależnie od pilot_require_pin.
        if (await db.GetSettingAsync("pilot_require_pin") == "0") AppLog.Write("Linux", "pilot_require_pin=0 zignorowane (Linux zawsze wymaga PIN-u).");
        server.RequirePin = true;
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

        // Podpisy obchodów pod przypiętymi zestawami: przeliczane przy zmianie przypięć i przy każdym połączeniu klienta.
        var captions = new List<KeyValuePair<int, string>>();
        async Task ReloadPinnedAsync(bool broadcast)
        {
            var list = await db.GetPinnedSetlistsAsync();
            var map = PinnedCelebrations.Build(list.Select(s => new PinnedCelebrations.PinnedRef(s.Id, s.Name)),
                DateOnly.FromDateTime(DateTime.Today), PilotPinWeek.Days, await PilotPinWeek.DioceseAsync(db));
            captions = list.Where(s => map.ContainsKey(s.Id)).Select(s => new KeyValuePair<int, string>(s.Id, map[s.Id])).ToList();
            if (broadcast) _ = server.BroadcastJsonAsync(PilotPinWeek.BuildCelebrationsJson(captions));
            if (broadcast && _operator is { } op) await Dispatcher.UIThread.InvokeAsync(op.ReloadPinnedAsync);   // lista zestawów w oknie operatora (wątek UI)
        }
        // Jedna ścieżka przypinania dla Pilota (PinNextWeek) i okna operatora (D11/P6).
        var host = _host = new OperatorHost(db, server, ReloadPinnedAsync);
        var callbacks = new PilotHostCallbacks
        {
            ApplyExternalPin = (_, _) => ReloadPinnedAsync(broadcast: true),
            SetlistDeleted   = id => { session.DetachSetlist(id); return ReloadPinnedAsync(broadcast: true); },
            PinNextWeek      = host.PinNextWeekAsync,
            // Linux: projekcja otwarta = ekran niewygaszony; wygaszenie zastępuje „zdjęcie z ekranu".
            Status = () => new PilotStatusInfo(
                Version:          PilotStatus.AppVersion(),
                Mode:             AppMode.ToSettingValue(AppMode.Current),
                ProjectionOpen:   !session.ScreenBlanked,
                ProjectionScreen: session.ScreenBlanked ? -1 : CurrentScreenIndex(),
                ScreenCount:      Math.Max(1, ScreenSource?.Screens?.ScreenCount ?? 1),
                PairedDevices:    server.Tokens.Count,
                UptimeSeconds:    PilotStatus.UptimeSeconds()),
            Projection       = open => { session.SetBlanked(!open); return Task.CompletedTask; },
        };
        var devices = new DevicesHost(new DeviceControlService(db));
        var (pilot, admin) = PilotWiring.Wire(server, db, session, f => Dispatcher.UIThread.InvokeAsync(f), a => Dispatcher.UIThread.Invoke(a), devices, callbacks,
            new PilotAdminCallbacks
            {
                Screens       = BuildScreenList,
                ApplyScreen   = MoveToScreenAsync,
                DisplayChanged = session.RefreshAsync,
                SystemChanged = async r =>
                {
                    if (r.DioceseChanged) await ReloadPinnedAsync(broadcast: true);
                    if (r.LectionaryChanged) await session.RefreshAsync();
                },
                // Restart = zamknięcie programu kodem 3; pętla cantio-run.sh podniesie go po 2 s (bez Process.Start).
                Restart       = RequestRestart,
            }, UpdateHost.Task);

        _admin = admin;
        _devices = devices;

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

        // Ustawienia, konserwacja, urządzenia, restart (W4): klasy Core, host dostarcza tylko okno, proces i serwer.
        void ApplyPort(int p)
        {
            server.Stop();
            Connected.Clear();
            try { server.Start(p); _serverFailure = null; AppLog.Write("Linux", $"Serwer Pilota: port {p}"); }
            catch (Exception ex)
            {
                _serverFailure = $"Serwer Pilota nie działa na porcie {p}: {ex.Message}";
                AppLog.Write("Linux", _serverFailure);
                RequestRestart();   // martwy serwer = nikt nie sterowałby minipc; start czyta zapisany port (próba niepotwierdzona wraca na poprzedni)
            }
            RefreshOverlay();
        }
        PilotSystemSettings.PilotServer = new PilotSystemSettings.PilotServerPort(
            IsRunning:        () => server.IsRunning,
            PairedDevices:    () => server.Tokens.Count,
            SetPin:           p => { _pin = p; server.Pin = p; RefreshOverlay(); },
            EnableRequirePin: () =>
            {
                if (!server.RequirePin) { server.RequirePin = true; server.DisconnectAllClients(); }
                RefreshOverlay();
            },
            ApplyPort:        ApplyPort,
            ForgetDevices:    p =>
            {
                _pin = p;
                server.ClearTokens();
                server.Pin = p;
                server.DisconnectAllClients();
                _ = SaveTokensAsync();
                RefreshOverlay();   // nowy PIN w pasku także bez połączonych telefonów
            });
        _ = InitDevicesAsync();
        async Task InitDevicesAsync()
        {
            try { await devices.InitAsync(); }
            catch (Exception ex) { AppLog.Write("Linux", $"Urządzenia: {ex.Message}"); }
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
                await admin.SendDevicesStateAsync(ws);
            }
            catch (Exception ex) { AppLog.Write("Linux", $"client_connected: {ex.Message}"); }
        };
        server.ClientDisconnected += ws => Dispatcher.UIThread.Post(() => { Connected.Remove(ws); RefreshOverlay(); });
        server.ClientRejected += info => AppLog.Write("Linux", $"Pilot odrzucony: {info}");
        // Hotspot (NetworkManager) może wstać już po starcie programu, więc adres Pilota na ekranie odświeżamy przy zmianie sieci.
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;

        // D3a: zajęty port z bazy = zapasowy 8765 tylko na tę sesję; zajęty też = program działa bez serwera
        // (komunikat na ekranie i w logu), a start serwera jest ponawiany co 15 s tym samym Resolve.
        Func<int, bool> TryStart(bool quiet) => pt =>
        {
            try { server.Start(pt); return true; }
            catch (Exception ex) { if (!quiet) AppLog.Write("Linux", $"Port {pt}: {ex.Message}"); return false; }
        };
        void Started(int p, string? message)
        {
            if (message != null) AddNotice(message);
            AppLog.Write("Linux", $"Serwer Pilota: port {p}, {(server.RequirePin ? "PIN wymagany" : "PIN wyłączony")}, adresy {string.Join(", ", LocalIps())}, tokenów {server.Tokens.Count}");
        }
        var choice = PilotPortFallback.Resolve(port, TryStart(quiet: false));
        if (choice.Port is int started) { Started(started, choice.Message); return; }
        _serverFailure = choice.Message; AppLog.Write("Linux", choice.Message + " - ponawiam co 15 s.");
        int busy = 0;
        _retryTimer = new Timer(_ =>
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            try
            {
                var c = PilotPortFallback.Resolve(port, TryStart(quiet: true));
                if (c.Port is not int p2) return;
                _retryTimer?.Dispose(); _retryTimer = null;
                Dispatcher.UIThread.Post(() => { _serverFailure = null; Started(p2, c.Message); RefreshOverlay(); });
            }
            finally { Interlocked.Exchange(ref busy, 0); }
        }, null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    /// <summary>Źródło listy ekranów: w desktopie operator (okno projekcji może nie być pokazane przy jednym ekranie).</summary>
    private static Window? ScreenSource => (Window?)_operator ?? _window;

    private static int _restarting;

    /// <summary>Restart = zamknięcie programu kodem 3 (pętla <c>cantio-run.sh</c> podniesie go po 2 s, bez Process.Start); tylko raz.</summary>
    private static void RequestRestart()
    {
        if (Interlocked.Exchange(ref _restarting, 1) == 1) return;
        Dispatcher.UIThread.Post(() =>
            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown(RestartExitCode));
    }

    /// <summary>Kod wyjścia „restart": pętla <c>cantio-run.sh</c> uruchamia program ponownie (każdy kod poza 10).</summary>
    public const int RestartExitCode = 3;

    /// <summary>Kod wyjścia „stop" (Ctrl+Q): pętla <c>cantio-run.sh</c> kończy pracę.</summary>
    public const int StopExitCode = 10;

    /// <summary>Lista ekranów dla Pilota (etykieta po polsku, wymiary w pikselach fizycznych).</summary>
    private static IReadOnlyList<PilotSystemSettings.ScreenInfo> BuildScreenList() =>
        Dispatcher.UIThread.Invoke(() =>
        {
            var all = ScreenSource?.Screens?.All;
            if (all == null) return (IReadOnlyList<PilotSystemSettings.ScreenInfo>)[];
            return all.Select((s, i) => new PilotSystemSettings.ScreenInfo(i,
                $"Ekran {i + 1}{(s.IsPrimary ? " (główny)" : "")}  {s.Bounds.Width}×{s.Bounds.Height}",
                s.Bounds.Width, s.Bounds.Height, s.IsPrimary)).ToList();
        });

    private static int CurrentScreenIndex()
    {
        var all = ScreenSource?.Screens?.All;
        var cur = _window == null ? null : ScreenSource?.Screens?.ScreenFromWindow(_window is { IsVisible: true } ? _window : ScreenSource!);
        if (all == null || cur == null) return 0;
        for (int i = 0; i < all.Count; i++) if (all[i].Bounds == cur.Bounds) return i;
        return 0;
    }

    /// <summary>Indeks ekranu projekcji: poza zakresem = ostatni (jak WPF); w desktopie przy 2+ ekranach nigdy główny (tam jest operator) - pierwszy niegłówny.</summary>
    private static int PickScreen(IReadOnlyList<Avalonia.Platform.Screen> all, int index)
    {
        int i = Math.Clamp(index, 0, all.Count - 1);
        if (_operator != null && all.Count > 1 && all[i].IsPrimary)
        {
            for (int k = 0; k < all.Count; k++) if (!all[k].IsPrimary) return k;
        }
        return i;
    }

    /// <summary>Rozmiar slajdu desktopu: okno próbne 1280x720, inaczej wymiary ekranu projekcji w DIP.</summary>
    private static Avalonia.Size ProjectionSize(int index)
    {
        if (Program.Windowed) return new Avalonia.Size(1280, 720);
        var all = ScreenSource?.Screens?.All;
        if (all == null || all.Count == 0) return new Avalonia.Size(1920, 1080);
        var scr = all[PickScreen(all, index)];
        return new Avalonia.Size(scr.Bounds.Width / scr.Scaling, scr.Bounds.Height / scr.Scaling);
    }

    /// <summary>Przenosi okno na ekran o indeksie (poza zakresem = ostatni, jak WPF); pełny ekran wraca na nowym ekranie.</summary>
    private static Task MoveToScreenAsync(int index)
    {
        var w = _window;
        var all = w?.Screens?.All;
        if (w == null || all == null || all.Count == 0) return Task.CompletedTask;
        index = PickScreen(all, index);
        var target = all[index];
        bool full = w.WindowState == WindowState.FullScreen;
        if (full) w.WindowState = WindowState.Normal;
        w.Position = target.WorkingArea.Position;
        if (full) w.WindowState = WindowState.FullScreen;
        if (_operator != null && _session != null) { var size = ProjectionSize(index); _session.Resize(size.Width, size.Height); }
        AppLog.Write("Linux", $"Okno na ekranie {index} ({target.Bounds.Width}x{target.Bounds.Height})");
        return Task.CompletedTask;
    }

    private static bool _askWindow;   // tryb serwerowy: na ekranie pytanie o przejście do okna z ustawieniami

    /// <summary>
    /// Tryb serwerowy bez telefonu (np. inna sieć po przeniesieniu komputera): F2, potem Enter włącza tryb z oknem i restartuje program.
    /// Działa tylko, gdy na ekranie jest komunikat z PIN-em, więc przypadkowy klawisz w trakcie mszy nic nie zrobi.
    /// </summary>
    public static void ServerKey(Avalonia.Input.Key key)
    {
        bool idle = Running && Connected.Count == 0 && _session?.ScreenBlanked == true && _canvas.Notice == null;
        bool asked = _askWindow;
        (_askWindow, bool yes) = OperatorKeys.Server(idle, asked, key.ToString());
        if (!asked && !_askWindow) return;
        // Pytanie po przypadkowym F2 nie może zostać na rzutniku
        if (_askWindow) DispatcherTimer.RunOnce(() => { if (_askWindow) { _askWindow = false; RefreshOverlay(); } }, TimeSpan.FromSeconds(30));
        if (yes)
        {
            try
            {
                AppMode.WriteConfigFile(Path.GetDirectoryName(AppPaths.DbPath) ?? ".", AppModeKind.Dual);
                AppLog.Write("Linux", "F2: przejście do trybu z oknem.");
                RequestRestart();
            }
            catch (Exception ex)
            {
                AppLog.Write("Linux", $"F2: {ex.Message}");
                AddNotice("Nie udało się zmienić trybu (szczegóły w logu).");
            }
        }
        RefreshOverlay();
    }

    /// <summary>Komunikat na wygaszonym ekranie: uwaga startowa + adres Pilota, dopóki nikt nie jest połączony (z PIN-em, gdy wymagany).</summary>
    private static void RefreshOverlay()
    {
        var lines = new List<string>();
        if (_notice.Length > 0) lines.Add(_notice);
        if (_serverFailure != null) lines.Add(_serverFailure);
        if (_operator != null)
        {
            // Desktop (D4/D5): komunikaty, adres i PIN tylko w pasku operatora - projekcja nigdy ich nie dostaje.
            string? pilot = _server is { IsRunning: true } srv
                ? $"Pilot: {string.Join(", ", LocalIps().Select(ip => $"{ip}:{srv.Port}"))}   PIN: {_pin}   Połączone: {Connected.Count}" : null;
            _operator.SetStatus(string.Join("\n", lines), pilot, error: _serverFailure != null);
            _operator.PilotChanged();
            return;
        }

        if (Connected.Count > 0) _askWindow = false;
        if (_askWindow)
        {
            _canvas.SetOverlay("Otworzyć okno z ustawieniami?\nCantio uruchomi się ponownie w trybie z oknem.\n\nEnter: tak     Esc: nie");
            return;
        }
        if (_server is { IsRunning: true } s && Connected.Count == 0)
        {
            if (lines.Count > 0) lines.Add("");
            lines.Add("Cantio - Pilot");
            foreach (var ip in LocalIps()) lines.Add($"{ip}:{s.Port}");
            // Inaczej niż WPF: PIN także przy zapamiętanych tokenach, bo Pilot trzyma token per IP:port,
            // więc telefon sparowany z innym komputerem (Windows) i tak poprosi tu o PIN.
            if (s.RequirePin) lines.Add($"PIN: {_pin}");
        }
        if (Connected.Count == 0) { lines.Add(""); lines.Add("Ustawienia i zmiana sieci: klawisz F2"); }
        _canvas.SetOverlay(lines.Count == 0 ? null : string.Join("\n", lines));
    }

    /// <summary>Dane dla kolumny PILOT w USTAWIENIACH: te same co w pasku stanu.</summary>
    private static PilotPanelInfo PilotPanel() => new(
        _server?.IsRunning == true, LocalIps().Select(ip => $"http://{ip}:{_server?.Port}").ToList(),
        _pin, Connected.Count, _server?.Tokens.Count ?? 0);

    /// <summary>Zdarzenie sieciowe przychodzi z wątku tła, dlatego napis przeliczamy na wątku UI.</summary>
    private static void OnNetworkAddressChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(RefreshOverlay);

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
