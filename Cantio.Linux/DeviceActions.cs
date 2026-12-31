using System.Text.Json;
using Cantio.Models;
using Cantio.Services;
using Cantio.Services.Devices;

namespace Cantio.Linux;

/// <summary>Pola formularza dodawania; <c>Secret</c> = hasło PJLink albo klucz PSK Sony (nigdy do logu ani na ekran).</summary>
internal sealed record DeviceForm(string Kind, string Ip, string Port, string Secret, string Mac, string Name, string Label);

/// <summary>
/// Operacje na urządzeniach z okna operatora (panel w USTAWIENIACH i pasek S-P / S-L / ⏻), bez Avalonii (testuje je harness).
/// Idą tymi samymi komendami co Pilot (<c>PilotAdminCommands.ApplyDevicesAsync</c>). Porażka = <paramref name="say"/> i wpis w logu;
/// acki i hasła tam nie trafiają. Wołać z wątku UI.
/// </summary>
/// <param name="shown">Tekst stojący teraz w pasku stanu: swój komunikat kasujemy, cudzego nie.</param>
/// <param name="say">Czerwony komunikat w pasku stanu; pusty = wyczyść.</param>
internal sealed class DeviceActions(PilotAdminCommands admin, DevicesHost devices, Func<string> shown, Action<string> say)
{
    private string? _said;
    private readonly Dictionary<string, int> _powerCommands = [];   // numer ostatniej komendy zasilania per urządzenie

    /// <summary>Po tylu sekundach pytamy jeszcze raz urządzenie, które nie ma żądanego stanu.</summary>
    public TimeSpan RecheckDelay { get; init; } = TimeSpan.FromSeconds(6);
    /// <summary>Urządzenia w trakcie włączania/wyłączania - ich przyciski są nieaktywne.</summary>
    public HashSet<string> Busy { get; } = [];
    public event Action? BusyChanged;

    public DevicesHost Host => devices;

    public static string KindName(string kind) => kind switch
    {
        "samsung" => "Telewizor Samsung",
        "pjlink" => "Projektor (PJLink)",
        "sony" => "Telewizor Sony Bravia",
        _ => "Wake-on-LAN",
    };

    /// <summary>Napis na przycisku paska: oznaczenie, a gdy puste - numer porządkowy (od 1).</summary>
    public static string BarLabel(ProjectionDevice device, int number) =>
        string.IsNullOrWhiteSpace(device.Label) ? number.ToString() : device.Label;

    public static string StateText(DevicePowerState state) => state switch
    {
        DevicePowerState.On => "włączony",
        DevicePowerState.Off => "wyłączony",
        _ => "stan nieznany",
    };

    private void Fail(string message)
    {
        AppLog.Write("Linux", $"Urządzenia: {message}");
        say(_said = message);
    }

    /// <summary>Początek operacji: poprzedni komunikat o urządzeniach znika, jeśli nadal stoi w pasku.</summary>
    private void Begin()
    {
        if (_said != null && shown() == _said) say("");
        _said = null;
    }

    // ─── komendy ──────────────────────────────────────────────────────────────────────────────────────────

    private static string Command(string type, params (string Key, object Value)[] fields)
    {
        var json = new Dictionary<string, object> { ["type"] = type };
        foreach (var (key, value) in fields) json[key] = value;
        return JsonSerializer.Serialize(json);
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Refusal(string? ack)
    {
        if (ack == null) return "Nie udało się wykonać operacji na urządzeniu (szczegóły w logu).";
        using var doc = JsonDocument.Parse(ack);
        var reason = Text(doc.RootElement, "reason");
        return (reason, Text(doc.RootElement, "key")) switch
        {
            (PilotDevices.ReasonInvalidValue, "ip") => "Podaj poprawny adres IP.",
            (PilotDevices.ReasonInvalidValue, "mac") => "Podaj poprawny adres MAC.",
            (PilotDevices.ReasonInvalidValue, "psk") => "Podaj klucz PSK.",
            (PilotDevices.ReasonInvalidValue, "port") => "Port to liczba od 1 do 65535.",
            (PilotDevices.ReasonTooLong, _) => "Oznaczenie może mieć najwyżej 4 znaki.",
            (PilotDevices.ReasonDuplicate, _) => "To urządzenie jest już na liście.",
            (PilotDevices.ReasonNotFound, _) => "Tego urządzenia nie ma już na liście.",
            (PilotDevices.ReasonBusy, _) => "Wyszukiwanie już trwa.",
            _ => "Nie udało się wykonać operacji na urządzeniu (szczegóły w logu).",
        };
    }

    private async Task<bool> SendAsync(string command)
    {
        Begin();
        var ack = await admin.ApplyDevicesAsync(command);
        if (SettingsRules.AckTrue(ack)) return true;
        Fail(Refusal(ack));
        return false;
    }

    /// <summary>Komenda, której wynik przychodzi osobnym komunikatem (po acku); null = odmowa albo brak odpowiedzi.</summary>
    private async Task<JsonElement?> SendAndWaitAsync(string command, string resultType)
    {
        Begin();
        var done = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ack = await admin.ApplyDevicesAsync(command, message =>
        {
            using var doc = JsonDocument.Parse(message);
            if (Text(doc.RootElement, "type") == resultType) done.TrySetResult(doc.RootElement.Clone());
        });
        if (!SettingsRules.AckTrue(ack)) { Fail(Refusal(ack)); return null; }
        try { return await done.Task.WaitAsync(TimeSpan.FromSeconds(90)); }
        catch (TimeoutException) { Fail("Urządzenie nie odpowiedziało (szczegóły w logu)."); return null; }
    }

    public Task<bool> AddAsync(DeviceForm f)
    {
        var fields = new List<(string, object)>
        {
            ("kind", f.Kind), ("ip", f.Kind == "wol" ? "" : f.Ip.Trim()), ("name", f.Name.Trim()), ("label", f.Label.Trim()),
            ("mac", f.Kind == "pjlink" ? "" : f.Mac.Trim()),
        };
        if (f.Kind == "pjlink")
        {
            fields.Add(("password", f.Secret));
            fields.Add(("port", Port(f.Port) ?? 0));   // 0 = odmowa komendy, bez cichego 4352
        }
        if (f.Kind == "sony") fields.Add(("psk", f.Secret));
        return SendAsync(Command(PilotDevices.AddCommand, [.. fields]));
    }

    private static int? Port(string text) =>
        text.Trim().Length == 0 ? 4352 : int.TryParse(text.Trim(), out var p) && p is > 0 and <= 65535 ? p : null;

    /// <summary>Test przed dodaniem (PJLink / Sony) - te same <c>TestAsync</c> sterowników co przycisk „Testuj” w Windows.</summary>
    public async Task<string?> TestNewAsync(DeviceForm f)
    {
        Begin();
        var port = f.Kind == "sony" ? 4352 : Port(f.Port);
        if (port == null) { Fail("Port to liczba od 1 do 65535."); return null; }
        var device = new ProjectionDevice
        {
            Type = f.Kind, Ip = f.Ip.Trim(), Password = f.Kind == "sony" ? f.Secret.Trim() : f.Secret, Port = port.Value,
        };
        if (device.Ip.Length == 0) { Fail("Podaj poprawny adres IP."); return null; }
        var (ok, message) = f.Kind == "sony" ? await new SonyBraviaDriver().TestAsync(device) : await new PjLinkDriver().TestAsync(device);
        if (ok) return message;
        Fail($"Test nieudany: {message}");
        return null;
    }

    private async Task<bool> RespondsAsync(string id) =>
        SettingsRules.AckTrue(await admin.ApplyDevicesAsync(Command(PilotDevices.TestCommand, ("id", id))));

    public async Task<bool> TestAsync(string id)
    {
        Begin();
        if (await RespondsAsync(id)) return true;
        var name = Entry(id)?.Device.Name;
        Fail(name == null ? "Tego urządzenia nie ma już na liście." : $"{name}: urządzenie nie odpowiada.");
        return false;
    }

    /// <summary>„Odśwież stan”: test każdego urządzenia, jeden komunikat o wszystkich milczących.
    /// Wake-on-LAN nie zgłasza stanu, więc go nie pytamy.</summary>
    public async Task RefreshAsync()
    {
        Begin();
        var asked = devices.SnapshotForRemote().Where(e => e.Device.Type != "wol").ToList();
        var ok = await Task.WhenAll(asked.Select(e => RespondsAsync(e.Device.Id)));
        var silent = asked.Where((_, i) => !ok[i]).Select(e => e.Device.Name).ToList();
        if (silent.Count > 0) Fail($"Nie odpowiada: {string.Join(", ", silent)}.");
    }

    /// <summary>Pełna nazwa (w Windows ✎). Protokół Pilota jej nie ma, więc wprost do <see cref="DevicesHost"/>.</summary>
    public async Task<bool> SetNameAsync(string id, string name)
    {
        Begin();
        if (await devices.SetNameAsync(id, name)) return true;
        Fail("Tego urządzenia nie ma już na liście.");
        return false;
    }

    public Task<bool> RenameAsync(string id, string label) =>
        SendAsync(Command(PilotDevices.RenameCommand, ("id", id), ("label", label)));

    public Task<bool> RemoveAsync(string id) => SendAsync(Command(PilotDevices.RemoveCommand, ("id", id)));

    /// <summary>Wykryte telewizory: (discoveredId, nazwa, adres).</summary>
    public async Task<IReadOnlyList<(string Id, string Name, string Ip)>?> DiscoverAsync()
    {
        var result = await SendAndWaitAsync(Command(PilotDevices.DiscoverCommand), PilotDevices.FoundType);
        if (result is not { } r) return null;
        if (Text(r, "error") is { } error) Fail($"Wyszukiwanie nieudane: {error}");
        return [.. r.GetProperty("devices").EnumerateArray()
            .Select(d => (Text(d, "discoveredId") ?? "", Text(d, "name") ?? "", Text(d, "ip") ?? ""))];
    }

    /// <summary>Parowanie Samsunga: po wykryciu (<paramref name="discoveredId"/>) albo po adresie.</summary>
    public async Task<bool> PairAsync(string? discoveredId, string ip)
    {
        if (discoveredId == null && ip.Trim().Length == 0) { Fail("Podaj poprawny adres IP."); return false; }
        var command = discoveredId != null
            ? Command(PilotDevices.PairCommand, ("discoveredId", discoveredId))
            : Command(PilotDevices.PairCommand, ("ip", ip.Trim()));
        var result = await SendAndWaitAsync(command, PilotDevices.PairResultType);
        if (result is not { } r) return false;
        if (r.GetProperty("ok").GetBoolean()) return true;
        Fail(Text(r, "error") switch
        {
            "no_connection" => "Nie można połączyć z IP — sprawdź, czy komputer i TV są w tej samej sieci",
            null or "pair_failed" => "Parowanie nie powiodło się",
            var other => other,
        });
        return false;
    }

    // ─── zasilanie (panel i pasek) ────────────────────────────────────────────────────────────────────────

    private PilotDevices.DeviceEntry? Entry(string id)
    {
        foreach (var e in devices.SnapshotForRemote())
            if (e.Device.Id == id) return e;
        return null;
    }

    public async Task PowerAsync(string id, bool on)
    {
        if (!Busy.Add(id)) return;
        var sent = NextCommand(id);
        BusyChanged?.Invoke();
        bool done;
        try
        {
            var command = Command(PilotDevices.PowerCommand, ("id", id), ("on", on));
            done = await SendAndWaitAsync(command, PilotDevices.DataType) != null;
        }
        finally
        {
            Busy.Remove(id);
            BusyChanged?.Invoke();
        }
        if (done) await ConfirmAsync(on, [(id, sent)]);
    }

    /// <summary>Jak `devices_power_all` z telefonu.</summary>
    public async Task PowerAllAsync(bool on)
    {
        var ids = devices.SnapshotForRemote().Select(e => e.Device.Id).Where(Busy.Add).ToList();
        if (ids.Count == 0) return;
        var sent = ids.Select(id => (id, NextCommand(id))).ToList();
        BusyChanged?.Invoke();
        try
        {
            Begin();
            await devices.SetAllPowerAsync(on);
        }
        finally
        {
            Busy.ExceptWith(ids);
            BusyChanged?.Invoke();
        }
        await ConfirmAsync(on, sent);
    }

    /// <summary>Przycisk paska: włączone → wyłącz, w innym razie włącz (jak WPF <c>ToggleDevice</c>).</summary>
    public Task ToggleAsync(string id) => PowerAsync(id, Entry(id)?.State != DevicePowerState.On);

    /// <summary>⏻: cokolwiek włączone → wyłącz wszystkie; nic → włącz wszystkie (jak WPF i Pilot).</summary>
    public Task ToggleAllAsync() => PowerAllAsync(devices.GetAggregateState().state == "off");

    private int NextCommand(string id) => _powerCommands[id] = _powerCommands.GetValueOrDefault(id) + 1;

    // Sterowniki nie rzucają, więc porażkę widać tylko po stanie. Wake-on-LAN stanu nie ma, a wyłączony sprzęt
    // często przestaje odpowiadać, więc przy wyłączaniu „stan nieznany” nie jest porażką.
    private List<PilotDevices.DeviceEntry> NotDone(bool on, List<(string Id, int Sent)> commands) =>
        [.. devices.SnapshotForRemote().Where(e => e.Device.Type != "wol"
            && commands.Any(c => c.Id == e.Device.Id && c.Sent == _powerCommands[c.Id])   // nowsza komenda unieważnia starą
            && (on ? e.State != DevicePowerState.On : e.State == DevicePowerState.On))];

    /// <summary>Po niezgodności czeka i pyta jeszcze raz (telewizor wstaje wolno). Przyciski są w tym czasie czynne.</summary>
    private async Task ConfirmAsync(bool on, List<(string Id, int Sent)> commands)
    {
        var late = NotDone(on, commands);
        if (late.Count == 0) return;
        await Task.Delay(RecheckDelay);
        await Task.WhenAll(NotDone(on, commands).Select(e => devices.TestAsync(e.Device.Id)));
        var failed = NotDone(on, commands).Select(e => e.Device.Name).ToList();
        if (failed.Count > 0)
            Fail($"{string.Join(", ", failed)}: brak potwierdzenia {(on ? "włączenia" : "wyłączenia")}.");
    }
}
