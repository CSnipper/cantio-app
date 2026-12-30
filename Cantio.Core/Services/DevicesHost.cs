using Cantio.Models;
using Cantio.Services.Devices;

namespace Cantio.Services;

/// <summary>
/// Wykonawca komend urządzeń z Pilota bez okna (Linux; D7): lista z <c>projection_devices</c> (ten sam zapis co
/// <see cref="DeviceControlService"/>, więc baza zgodna z WPF w obie strony), odpytywanie w tle
/// <see cref="System.Threading.Timer"/> z regułą <see cref="DevicePollPolicy"/>, sterowniki wspólne.
/// Świadoma druga orkiestracja obok <c>DevicesViewModel</c> (ten jest spleciony z UI i zostaje nietknięty).
/// Bez wątku UI: stan pod własną blokadą, zdarzenie <see cref="DevicesChanged"/> leci z dowolnego wątku.
/// </summary>
public sealed class DevicesHost : IDisposable
{
    private sealed class Item(ProjectionDevice device)
    {
        public ProjectionDevice Device { get; } = device;
        public DevicePowerState State;
        public int Failures;
        public bool Busy;
    }

    private readonly DeviceControlService _control;
    private readonly SamsungTvDriver _samsung = new();
    private readonly TimeSpan _interval;
    private readonly List<Item> _items = [];
    private readonly System.Threading.Lock _lock = new();
    private Timer? _timer;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);   // jedno odpytanie naraz; tło pomija, jawne czeka
    private readonly SemaphoreSlim _persistGate = new(1, 1);   // zapisy listy jeden po drugim
    private bool _disposed;

    /// <summary>Zmiana listy lub stanu zasilania — sygnał do rozgłoszenia pilotom.</summary>
    public event Action? DevicesChanged;

    public DevicesHost(DeviceControlService control, TimeSpan? pollInterval = null)
    {
        _control = control;
        _interval = pollInterval ?? TimeSpan.FromSeconds(30);
    }

    /// <summary>Wczytanie listy z bazy i pierwsze (jawne) odpytanie.</summary>
    public async Task InitAsync()
    {
        var devices = await _control.GetDevicesAsync();
        lock (_lock) { _items.Clear(); _items.AddRange(devices.Select(d => new Item(d))); }
        UpdateTimer();
        await RefreshAsync(explicitPoll: true);
    }

    // Nie ma czego odpytywać, dopóki nie ma urządzeń.
    private void UpdateTimer()
    {
        lock (_lock)
        {
            bool any = _items.Count > 0 && !_disposed;
            if (any && _timer == null) _timer = new Timer(_ => _ = PollTickAsync(), null, _interval, _interval);
            else if (!any && _timer != null) { _timer.Dispose(); _timer = null; }
        }
    }

    private async Task PollTickAsync()
    {
        bool busy; lock (_lock) busy = _items.Any(i => i.Busy);
        if (busy) return;   // akcja operatora w toku — odczyt w środku włączania dałby mylący wynik
        try { await RefreshAsync(explicitPoll: false); }
        catch (Exception ex) { AppLog.Write("Devices", $"Odpytywanie: {ex.Message}"); }
    }

    public IReadOnlyList<PilotDevices.DeviceEntry> SnapshotForRemote()
    {
        lock (_lock) return [.. _items.Select(i => new PilotDevices.DeviceEntry(i.Device, i.State))];
    }

    /// <summary>Stan zbiorczy dla Pilota: <c>on|off|mixed</c> + liczba urządzeń (jak <c>DevicesViewModel.GetAggregateState</c>).</summary>
    public (string state, int count) GetAggregateState()
    {
        lock (_lock)
        {
            int count = _items.Count;
            if (count == 0) return ("off", 0);
            int on = _items.Count(i => i.State == DevicePowerState.On);
            return (on == 0 ? "off" : on == count ? "on" : "mixed", count);
        }
    }

    private void Notify() => DevicesChanged?.Invoke();

    /// <summary>Odpytuje wszystkie; w tle rozgłasza tylko realne zmiany, jawnie — zawsze.</summary>
    private async Task RefreshAsync(bool explicitPoll)
    {
        if (explicitPoll) await _refreshGate.WaitAsync();
        else if (!await _refreshGate.WaitAsync(0)) return;
        try
        {
            List<Item> snapshot; lock (_lock) snapshot = [.. _items];
            var changes = await Task.WhenAll(snapshot.Select(i => PollAsync(i, explicitPoll)));
            if (explicitPoll || changes.Any(c => c)) Notify();
        }
        finally { _refreshGate.Release(); }
    }

    private async Task<bool> PollAsync(Item item, bool explicitPoll)
    {
        DevicePowerState fresh;
        try { fresh = await _control.GetStateAsync(item.Device); }
        catch { fresh = DevicePowerState.Unknown; }

        bool changed;
        lock (_lock)
        {
            var decision = DevicePollPolicy.Decide(item.State, fresh, item.Failures, explicitPoll);
            item.Failures = decision.Failures;
            changed = decision.Changed;
            if (changed) item.State = decision.State;
        }
        if (changed) AppLog.Write("Devices", $"{item.Device.Name}: stan → {item.State}");
        return changed;
    }

    private Item? Find(string id) { lock (_lock) return _items.FirstOrDefault(i => i.Device.Id == id); }

    private async Task PersistAsync()
    {
        await _persistGate.WaitAsync();
        try
        {
            List<ProjectionDevice> list; lock (_lock) list = [.. _items.Select(i => i.Device)];
            await _control.SaveDevicesAsync(list);
        }
        finally { _persistGate.Release(); }
        UpdateTimer();
        Notify();
    }

    private static string TrimLabel(string? value)
    {
        var s = (value ?? "").Trim();
        return s.Length > 4 ? s[..4] : s;
    }

    /// <summary>`devices_power_all`: włącz/wyłącz wszystkie, potem jawne odpytanie (zawsze kończy się rozgłoszeniem).</summary>
    public async Task SetAllPowerAsync(bool on)
    {
        try { await _control.PowerAllAsync(on); } catch { }
        await RefreshAsync(explicitPoll: true);
    }

    public async Task<bool> SetPowerAsync(string id, bool on)
    {
        var item = Find(id);
        if (item is null) return false;
        lock (_lock) item.Busy = true;
        try
        {
            if (on) await _control.PowerOnAsync(item.Device); else await _control.PowerOffAsync(item.Device);
            await PollAsync(item, explicitPoll: true);
        }
        catch { }
        finally { lock (_lock) item.Busy = false; Notify(); }
        return true;
    }

    public async Task<bool> RenameAsync(string id, string label)
    {
        var item = Find(id);
        if (item is null) return false;
        item.Device.Label = TrimLabel(label);
        await PersistAsync();
        return true;
    }

    /// <summary>Pełna nazwa z okna operatora (WPF ✎): pusta = bez zmian. false = nie ma takiego id.</summary>
    public async Task<bool> SetNameAsync(string id, string name)
    {
        var item = Find(id);
        if (item is null) return false;
        name = (name ?? "").Trim();
        if (name.Length == 0) return true;
        item.Device.Name = name;
        await PersistAsync();
        return true;
    }

    public async Task<bool> RemoveAsync(string id)
    {
        var item = Find(id);
        if (item is null) return false;
        lock (_lock) _items.Remove(item);
        await PersistAsync();
        return true;
    }

    /// <summary>Test łączności: odpytanie stanu; <c>Ok=false</c> = nie odpowiada (stan nieznany), nie „wyłączone".</summary>
    public async Task<(bool Found, bool Ok, string Message)> TestAsync(string id)
    {
        var item = Find(id);
        if (item is null) return (false, false, "");
        lock (_lock) item.Busy = true;
        try
        {
            var state = await _control.GetStateAsync(item.Device);
            lock (_lock) { item.State = state; item.Failures = 0; }
            return (true, state != DevicePowerState.Unknown, PilotDevices.StateName(state));
        }
        catch (Exception ex)
        {
            AppLog.Write("Devices", $"Test urządzenia: {ex.Message}");
            return (true, false, "błąd testu");   // ack ok:false zamiast braku odpowiedzi
        }
        finally { lock (_lock) item.Busy = false; Notify(); }
    }

    public async Task<IReadOnlyList<PilotDevices.Found>> DiscoverAsync()
    {
        try
        {
            var found = await SamsungTvDriver.DiscoverAsync(TimeSpan.FromSeconds(4));
            return [.. found.Select(f => new PilotDevices.Found(f.name, f.ip, f.mac, "samsung"))];
        }
        catch { return []; }
    }

    public async Task<(bool Ok, string? Error)> PairAsync(string ip, string? name, string? mac)
    {
        ip = (ip ?? "").Trim();
        if (ip.Length == 0) return (false, "missing_ip");
        if (name is null || mac is null)
        {
            var (infoName, infoMac) = await SamsungTvDriver.GetInfoAsync(ip);
            if (infoName is null) return (false, "no_connection");
            name ??= infoName;
            mac ??= infoMac ?? "";
        }
        var device = new ProjectionDevice
        {
            Type = "samsung", Name = string.IsNullOrWhiteSpace(name) ? ip : name, Ip = ip, Mac = mac ?? ""
        };
        try
        {
            var (ok, token, error) = await _samsung.PairAsync(device);
            if (!ok) return (false, string.IsNullOrEmpty(error) ? "pair_failed" : error);
            device.Token = token ?? "";
            lock (_lock) _items.Add(new Item(device));
            await PersistAsync();
            _ = RefreshAsync(explicitPoll: true);
            return (true, null);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public async Task<string> AddAsync(PilotDevices.AddRequest request)
    {
        var name = (request.Name ?? "").Trim();
        var device = new ProjectionDevice
        {
            Type = request.Kind,
            Name = name.Length > 0 ? name : (request.Ip.Length > 0 ? request.Ip : request.Mac),
            Label = TrimLabel(request.Label),
            Ip = request.Ip,
            Mac = request.Mac,
            Password = request.Password ?? "",
            Port = request.Port
        };
        lock (_lock) _items.Add(new Item(device));
        await PersistAsync();
        _ = RefreshAsync(explicitPoll: true);
        return device.Id;
    }

    /// <summary>Port dla <see cref="PilotDevices.Port"/> — każda funkcja to metoda tej klasy.</summary>
    public PilotDevices.DevicesPort AsPort() => new(
        List:     () => Task.FromResult(SnapshotForRemote()),
        Power:    SetPowerAsync,
        Rename:   RenameAsync,
        Remove:   RemoveAsync,
        Test:     TestAsync,
        Discover: DiscoverAsync,
        Pair:     PairAsync,
        Add:      AddAsync);

    public void Dispose() { lock (_lock) { _disposed = true; _timer?.Dispose(); _timer = null; } }
}
