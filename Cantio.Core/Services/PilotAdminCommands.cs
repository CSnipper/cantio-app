using System.Net.WebSockets;
using System.Text.Json;

namespace Cantio.Services;

/// <summary>Co komendy ustawień/konserwacji potrzebują od gospodarza (okno, serwer Pilota, proces). Pole null = brak.</summary>
public sealed class PilotAdminCallbacks
{
    /// <summary>Lista ekranów gospodarza (puste = jeden domyślny).</summary>
    public Func<IReadOnlyList<PilotSystemSettings.ScreenInfo>>? Screens { get; set; }
    /// <summary>Przeniesienie okna projekcji na ekran o podanym indeksie (wołane przez marshaller).</summary>
    public Func<int, Task>? ApplyScreen { get; set; }
    /// <summary>Wygląd zmieniony z Pilota — przebudowa slajdów z zachowaniem pozycji (D10).</summary>
    public Func<Task>? DisplayChanged { get; set; }
    /// <summary>Ustawienia systemowe zmienione (diecezja / lekcjonarz) — odświeżenie tego, co od nich zależy.</summary>
    public Func<PilotSystemSettings.Result, Task>? SystemChanged { get; set; }
    /// <summary>Restart procesu (Linux: wyjście kodem 3 — pętla <c>cantio-run.sh</c> go podniesie).</summary>
    public Action? Restart { get; set; }
}

/// <summary>Kto zmienił ustawienia: okno operatora (metody <c>Apply*Async</c>) czy telefon (WebSocket).</summary>
public enum PilotChangeSource { Window, Phone }

/// <summary>Co się zmieniło. <c>Pin</c> = zmienił się PIN (w tej samej komendzie mogły też zmienić się inne ustawienia systemowe).</summary>
public enum PilotChangeKind { System, Display, Pin }

/// <summary>
/// Komendy ustawień wyglądu i systemu (z bezpiecznikiem ekranu i portu), konserwacji, urządzeń i restartu dla
/// gospodarza bez WPF (Linux) — na tych samych klasach Core co <c>MainWindow</c> (<see cref="PilotDisplaySettings"/>,
/// <see cref="PilotSystemSettings"/>, <see cref="PilotMaintenance"/>, <see cref="PilotDevices"/>). WPF ma te hooki w
/// <c>MainWindow</c>, spięte z jego ViewModelami i kolejnością, której nie ruszamy. Statyczne porty Core
/// (<c>PilotDevices.Port</c>, <c>PilotMaintenance.Restart</c>) ustawia konstruktor.
/// Próba portu jest trwała w bazie (<see cref="PilotPortTrial"/>), żeby padnięcie procesu też cofnęło port przy starcie.
/// </summary>
public sealed class PilotAdminCommands
{
    private readonly RemoteControlServer _server;
    private readonly DatabaseService _db;
    private readonly Func<Func<Task>, Task> _marshal;
    private readonly DevicesHost _devices;
    private readonly PilotAdminCallbacks _cb;
    private readonly SystemSettingsTrial _trial;
    private readonly PilotMaintenance.Runner _runner = new();
    // Próba portu/ekranu: komenda z Pilota i budzik wygaśnięcia nie mogą nakładać zapisu śladu w bazie i cofania.
    private readonly SemaphoreSlim _trialGate = new(1, 1);

    public PilotAdminCommands(RemoteControlServer server, DatabaseService db, Func<Func<Task>, Task> marshal,
        DevicesHost devices, PilotAdminCallbacks callbacks, SystemSettingsTrial? trial = null)
    {
        _server = server; _db = db; _marshal = marshal; _devices = devices; _cb = callbacks;
        _trial = trial ?? new SystemSettingsTrial();

        PilotDevices.Port = devices.AsPort();
        PilotMaintenance.Restart = () => callbacks.Restart?.Invoke();
        PilotSystemSettings.PortTrialArm = prev => db.SaveSettingAsync(PilotPortTrial.Key, prev.ToString(System.Globalization.CultureInfo.InvariantCulture));
        devices.DevicesChanged += () => _ = BroadcastDevicesAsync();

        server.DisplaySettingsCommandRequested += async (ws, raw) => await RunDisplayAsync(ws, raw);
        server.SystemSettingsCommandRequested += async (ws, raw) => await RunSystemAsync(ws, raw);

        server.MaintenanceCommandRequested += async (ws, raw) =>
        {
            try
            {
                var result = PilotMaintenance.Handle(_runner, db, raw);
                // Work musi wystartować zawsze — zwalnia blokadę „busy", nawet gdy tablet zniknął przed ack.
                try { if (result.Response != null) await server.SendToClientAsync(ws, result.Response).WaitAsync(TimeSpan.FromSeconds(5)); }
                finally { if (result.Work != null) _ = result.Work(json => server.BroadcastJsonAsync(json)); }
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"Komenda konserwacji: {ex.Message}"); }
        };

        server.DevicesCommandRequested += async (ws, raw) => await RunDevicesAsync(ws, raw, null);
        server.DevicesPowerAllRequested += async on =>
        {
            try { await devices.SetAllPowerAsync(on); }
            catch (Exception ex) { AppLog.Write("Pilot", $"devices_power_all: {ex.Message}"); }
        };

        // Ack na restart wysyła sam serwer, ZANIM tu dotrze.
        server.RestartAppRequested += ws => Fire(() =>
        {
            AppLog.Write("Pilot", "Restart aplikacji na żądanie Pilota");
            _cb.Restart?.Invoke();
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Ustawienia się zmieniły (z okna albo z telefonu; także cofnięcie próby po wygaśnięciu i jej potwierdzenie).
    /// Może przyjść z DOWOLNEGO wątku — okno przerzuca na wątek UI samo.
    /// </summary>
    public event Action<PilotChangeSource, PilotChangeKind>? Changed;

    /// <summary>Czy trwa próba ekranu (okno zamyka pytanie, gdy potwierdził telefon albo minął czas).</summary>
    public bool ScreenTrialPending => _trial.IsScreenPending(DateTime.UtcNow);

    /// <summary>Komenda <c>PilotSystemSettings</c> z okna — ta sama ścieżka co z telefonu. Zwraca ack (JSON) albo null (błąd, w logu).</summary>
    public Task<string?> ApplySystemAsync(string rawJson) => RunSystemAsync(null, rawJson);

    /// <summary>Komenda <c>PilotDisplaySettings</c> z okna — ta sama ścieżka co z telefonu. Zwraca ack (JSON) albo null.</summary>
    public Task<string?> ApplyDisplayAsync(string rawJson) => RunDisplayAsync(null, rawJson);

    /// <summary>
    /// Komenda <c>PilotDevices</c> z okna — ta sama walidacja co z telefonu. Zwraca ack (JSON) albo null.
    /// <paramref name="onMessage"/> dostaje to, co komenda rozgłasza po acku (lista, wynik wykrywania i parowania), z dowolnego wątku.
    /// </summary>
    public Task<string?> ApplyDevicesAsync(string rawJson, Action<string>? onMessage = null) => RunDevicesAsync(null, rawJson, onMessage);

    /// <summary>Konserwacja z okna: ta sama blokada „jedna naraz" co komendy telefonu; telefony widzą postęp.</summary>
    public Task<PilotMaintenance.LocalResult> RunMaintenanceAsync(PilotMaintenance.LocalRequest request, Action<int>? progress = null) =>
        PilotMaintenance.RunLocalAsync(_runner, _db, request, progress, json => _server.BroadcastJsonAsync(json));

    /// <summary>true = trwa operacja na bazie (z okna albo z telefonu) — programu nie wolno wtedy urwać.</summary>
    public bool MaintenanceBusy => _runner.IsBusy;

    /// <summary>Ta sama blokada dla operacji okna spoza konserwacji (zestawy na rok, zapis na pendrive). null = zajęte.</summary>
    public IDisposable? TryHoldMaintenance() => _runner.TryStart(out var id) ? new Hold(_runner, id) : null;

    private sealed class Hold(PilotMaintenance.Runner runner, string id) : IDisposable
    {
        public void Dispose() => runner.Finish(id);
    }

    private static PilotChangeSource SourceOf(WebSocket? ws) => ws == null ? PilotChangeSource.Window : PilotChangeSource.Phone;

    private void RaiseChanged(PilotChangeSource source, PilotChangeKind kind) =>
        Fire(() => { Changed?.Invoke(source, kind); return Task.CompletedTask; });

    private async Task<string?> RunDisplayAsync(WebSocket? ws, string raw)
    {
        try
        {
            var result = await PilotDisplaySettings.HandleAsync(_db, raw);
            if (result.Response  != null && ws != null) await _server.SendToClientAsync(ws, result.Response);
            if (result.Broadcast != null) await _server.BroadcastJsonAsync(result.Broadcast);
            if (result.Changed && _cb.DisplayChanged != null)
                Fire(async () =>
                {
                    try { await _cb.DisplayChanged(); }
                    catch (Exception ex) { AppLog.Write("Pilot", $"Odświeżenie wyglądu: {ex.Message}"); }
                });
            if (result.Changed) RaiseChanged(SourceOf(ws), PilotChangeKind.Display);
            return result.Response;
        }
        catch (Exception ex) { AppLog.Write("Pilot", $"Komenda ustawień wyglądu: {ex.Message}"); return null; }
    }

    private async Task<string?> RunSystemAsync(WebSocket? ws, string raw)
    {
        var source = SourceOf(ws);
        PilotSystemSettings.Result result;
        PilotChangeKind? changed = null;
        int expiry = 0;
        // Pod bramką tylko stan próby i baza; wysyłka do telefonu dopiero po zwolnieniu (wolny telefon nie może opóźnić wygasania próby).
        await _trialGate.WaitAsync();
        try
        {
            var pinBefore = await _db.GetSettingAsync(PilotSystemSettings.KeyPilotPin);
            bool pendingBefore = TrialPending();
            result = await PilotSystemSettings.HandleAsync(_db, raw, Screens(), _trial);
            await SyncTrialKeyAsync();
            // Odliczanie: budzik „głupi" — po przebudzeniu pyta maszynę próby (przedłużenie lub potwierdzenie = nic do roboty).
            if (result.ApplyScreen != null && _trial.IsScreenPending(DateTime.UtcNow)) expiry = SystemSettingsTrial.DefaultSeconds + 1;
            if (result.ApplyPort != null && _trial.IsPortPending(DateTime.UtcNow)) expiry = SystemSettingsTrial.PortSeconds + 1;
            if (result.Broadcast != null || (pendingBefore && !TrialPending()))
                changed = result.ApplyForgetPin != null || pinBefore != await _db.GetSettingAsync(PilotSystemSettings.KeyPilotPin)
                    ? PilotChangeKind.Pin : PilotChangeKind.System;
        }
        catch (Exception ex) { AppLog.Write("Pilot", $"Komenda ustawień systemowych: {ex.Message}"); return null; }
        finally { _trialGate.Release(); }
        if (expiry > 0) ScheduleExpiry(expiry, source);   // przed wysyłką: zawieszony telefon nie może opóźnić budzika wygaśnięcia
        try { await DeliverAsync(result, source, changed, ws); }
        catch (Exception ex) { AppLog.Write("Pilot", $"Odpowiedź ustawień systemowych: {ex.Message}"); }
        return result.Response;
    }

    private bool TrialPending() => _trial.IsScreenPending(DateTime.UtcNow) || _trial.IsPortPending(DateTime.UtcNow);

    private async Task<string?> RunDevicesAsync(WebSocket? ws, string raw, Action<string>? onMessage)
    {
        try
        {
            var result = await PilotDevices.HandleAsync(raw);
            try { if (result.Response != null && ws != null) await _server.SendToClientAsync(ws, result.Response); }
            finally
            {
                if (result.Work != null)
                    _ = result.Work(async json => { await _server.BroadcastJsonAsync(json); onMessage?.Invoke(json); });
            }
            return result.Response;
        }
        catch (Exception ex) { AppLog.Write("Pilot", $"Komenda urządzeń: {ex.Message}"); return null; }
    }

    private IReadOnlyList<PilotSystemSettings.ScreenInfo> Screens() => _cb.Screens?.Invoke() ?? [];

    private void Fire(Func<Task> action) =>
        _ = _marshal(async () =>
        {
            try { await action(); }
            catch (Exception ex) { AppLog.Write("Pilot", $"Komenda z Pilota: {ex.Message}"); }
        });

    /// <summary>Stan zbiorczy `devices` + pełna lista `devices_data` (jedno miejsce — zmiana z komendy i z odpytywania).</summary>
    private async Task BroadcastDevicesAsync()
    {
        try
        {
            var (state, count) = _devices.GetAggregateState();
            await _server.BroadcastDevicesAsync(state, count);
            await _server.BroadcastJsonAsync(PilotDevices.BuildDevicesJson(_devices.SnapshotForRemote()));
        }
        catch (Exception ex) { AppLog.Write("Pilot", $"Broadcast urządzeń: {ex.Message}"); }
    }

    /// <summary>Stan urządzeń dla świeżo połączonego Pilota (jak w <c>MainWindow</c>: `devices`, potem `devices_data`).</summary>
    public async Task SendDevicesStateAsync(WebSocket ws)
    {
        var (state, count) = _devices.GetAggregateState();
        await _server.SendToClientAsync(ws, JsonSerializer.Serialize(new { type = "devices", state, count }));
        await _server.SendToClientAsync(ws, PilotDevices.BuildDevicesJson(_devices.SnapshotForRemote()));
    }

    /// <summary>
    /// Ślad próby portu w bazie (wołać pod <c>_trialGate</c>, PRZED wysyłką odpowiedzi): uzbrojona → poprzedni port
    /// (przy zmianie portu zapisany już wcześniej, przed samym <c>pilot_port</c> — zob. PilotSystemSettings.PortTrialArm),
    /// rozbrojona (potwierdzenie/cofnięcie/wygaśnięcie) → klucz znika.
    /// </summary>
    private async Task SyncTrialKeyAsync()
    {
        var armed = PilotPortTrial.KeyValue(_trial);
        if (armed != null) await _db.SaveSettingAsync(PilotPortTrial.Key, armed);
        else if (await _db.GetSettingAsync(PilotPortTrial.Key) != null) await _db.DeleteSettingAsync(PilotPortTrial.Key);
    }

    private async Task DeliverAsync(PilotSystemSettings.Result result, PilotChangeSource source, PilotChangeKind? changed,
        WebSocket? ws = null)
    {
        if (result.Response != null && ws != null) await _server.SendToClientAsync(ws, result.Response);
        if (result.Broadcast != null) await _server.BroadcastJsonAsync(result.Broadcast);
        if (result.ParishNameChanged) await _server.BroadcastBaseInfoAsync();

        // Port i odpięcie urządzeń DOPIERO TERAZ — zrywają połączenia, a ack i broadcast muszą zdążyć wyjść wcześniej.
        if (result.ApplyPort is int newPort && PilotSystemSettings.PilotServer is { } ps)
            Fire(() => { ps.ApplyPort(newPort); return Task.CompletedTask; });
        if (result.ApplyForgetPin is string newPin && PilotSystemSettings.PilotServer is { } ps2)
            Fire(() => { ps2.ForgetDevices(newPin); return Task.CompletedTask; });

        if (result.Refresh)
            Fire(async () =>
            {
                if (result.ApplyScreen is int screen && _cb.ApplyScreen != null) await _cb.ApplyScreen(screen);
                if (_cb.SystemChanged != null) await _cb.SystemChanged(result);
            });

        // Po porcie i odpięciu w kolejce gospodarza: okno czyta już nowy port i liczbę urządzeń.
        if (changed is { } kind) RaiseChanged(source, kind);
    }

    private void ScheduleExpiry(int seconds, PilotChangeSource source) =>
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            PilotSystemSettings.Result result;
            await _trialGate.WaitAsync();
            try
            {
                result = await PilotSystemSettings.ExpireTrialAsync(_db, Screens(), _trial);
                await SyncTrialKeyAsync();
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"Cofnięcie próbnej zmiany: {ex.Message}"); return; }
            finally { _trialGate.Release(); }
            try { await DeliverAsync(result, source, result.Broadcast != null ? PilotChangeKind.System : null); }
            catch (Exception ex) { AppLog.Write("Pilot", $"Cofnięcie próbnej zmiany: {ex.Message}"); }
        });
}
