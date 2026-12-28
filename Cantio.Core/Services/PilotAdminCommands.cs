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

        server.DisplaySettingsCommandRequested += async (ws, raw) =>
        {
            try
            {
                var result = await PilotDisplaySettings.HandleAsync(db, raw);
                if (result.Response  != null) await server.SendToClientAsync(ws, result.Response);
                if (result.Broadcast != null) await server.BroadcastJsonAsync(result.Broadcast);
                if (result.Changed && _cb.DisplayChanged != null)
                    Fire(async () =>
                    {
                        try { await _cb.DisplayChanged(); }
                        catch (Exception ex) { AppLog.Write("Pilot", $"Odświeżenie wyglądu: {ex.Message}"); }
                    });
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"Komenda ustawień wyglądu: {ex.Message}"); }
        };

        server.SystemSettingsCommandRequested += async (ws, raw) =>
        {
            PilotSystemSettings.Result result;
            int expiry = 0;
            // Pod bramką tylko stan próby i baza; wysyłka do telefonu dopiero po zwolnieniu (wolny telefon nie może opóźnić wygasania próby).
            await _trialGate.WaitAsync();
            try
            {
                result = await PilotSystemSettings.HandleAsync(db, raw, Screens(), _trial);
                await SyncTrialKeyAsync();
                // Odliczanie: budzik „głupi" — po przebudzeniu pyta maszynę próby (przedłużenie lub potwierdzenie = nic do roboty).
                if (result.ApplyScreen != null && _trial.IsScreenPending(DateTime.UtcNow)) expiry = SystemSettingsTrial.DefaultSeconds + 1;
                if (result.ApplyPort != null && _trial.IsPortPending(DateTime.UtcNow)) expiry = SystemSettingsTrial.PortSeconds + 1;
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"Komenda ustawień systemowych: {ex.Message}"); return; }
            finally { _trialGate.Release(); }
            if (expiry > 0) ScheduleExpiry(expiry);   // przed wysyłką: zawieszony telefon nie może opóźnić budzika wygaśnięcia
            try { await DeliverAsync(result, ws); }
            catch (Exception ex) { AppLog.Write("Pilot", $"Odpowiedź ustawień systemowych: {ex.Message}"); }
        };

        server.MaintenanceCommandRequested += async (ws, raw) =>
        {
            try
            {
                var result = PilotMaintenance.Handle(_runner, db, raw);
                // Work musi wystartować zawsze — zwalnia blokadę „busy", nawet gdy tablet zniknął przed ack.
                try { if (result.Response != null) await server.SendToClientAsync(ws, result.Response); }
                finally { if (result.Work != null) _ = result.Work(json => server.BroadcastJsonAsync(json)); }
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"Komenda konserwacji: {ex.Message}"); }
        };

        server.DevicesCommandRequested += async (ws, raw) =>
        {
            try
            {
                var result = await PilotDevices.HandleAsync(raw);
                try { if (result.Response != null) await server.SendToClientAsync(ws, result.Response); }
                finally { if (result.Work != null) _ = result.Work(json => server.BroadcastJsonAsync(json)); }
            }
            catch (Exception ex) { AppLog.Write("Pilot", $"Komenda urządzeń: {ex.Message}"); }
        };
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

    private async Task DeliverAsync(PilotSystemSettings.Result result, WebSocket? ws = null)
    {
        if (result.Response != null && ws != null) await _server.SendToClientAsync(ws, result.Response);
        if (result.Broadcast != null) await _server.BroadcastJsonAsync(result.Broadcast);
        if (result.ParishNameChanged) await _server.BroadcastBaseInfoAsync();

        // Port i odpięcie urządzeń DOPIERO TERAZ — zrywają połączenia, a ack i broadcast muszą zdążyć wyjść wcześniej.
        if (result.ApplyPort is int newPort && PilotSystemSettings.PilotServer is { } ps)
            Fire(() => { ps.ApplyPort(newPort); return Task.CompletedTask; });
        if (result.ApplyForgetPin is string newPin && PilotSystemSettings.PilotServer is { } ps2)
            Fire(() => { ps2.ForgetDevices(newPin); return Task.CompletedTask; });

        if (!result.Refresh) return;
        Fire(async () =>
        {
            if (result.ApplyScreen is int screen && _cb.ApplyScreen != null) await _cb.ApplyScreen(screen);
            if (_cb.SystemChanged != null) await _cb.SystemChanged(result);
        });
    }

    private void ScheduleExpiry(int seconds) =>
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
            try { await DeliverAsync(result); }
            catch (Exception ex) { AppLog.Write("Pilot", $"Cofnięcie próbnej zmiany: {ex.Message}"); }
        });
}
