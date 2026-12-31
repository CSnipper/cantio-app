using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Cantio.Services;

namespace Cantio.Linux;

internal enum WifiSecurity { Open, Psk, Sae, Unsupported }

internal sealed record WifiNetwork(string Ssid, WifiSecurity Security);

/// <summary>Z czym komputer jest połączony. <c>Hotspot</c> = nazwa sieci, którą nadaje sam; <c>SavedHotspot</c> = zapisana, może być wyłączona.</summary>
internal sealed record NetworkState(bool HasWifi, bool Cable, string? Wifi, string? Hotspot, string? SavedHotspot);

internal sealed record NmResult(int Code, string Output, string Error)
{
    public bool Ok => Code == 0;
}

/// <summary>
/// Zmiana sieci przez <c>nmcli</c>, bez sudo: Debian pozwala na to użytkownikowi zalogowanemu przy ekranie (grupa netdev),
/// tak samo jak na montowanie pendrive'a. Własna sieć to ten sam profil co w <c>cantio-tryb</c>.
/// Hasła idą wyłącznie przez stdin <c>nmcli connection edit</c>: nie ma ich w argumentach procesu ani w logu.
/// Wszystko blokuje wątek wołający, więc nigdy z wątku UI. Bez Avalonii (testuje harness z atrapą nmcli).
/// </summary>
internal sealed partial class Network(Func<string? /* stdin */, string[], NmResult> nmcli)
{
    public const string HotspotName = "cantio-hotspot";   // jak HS w cantio-tryb
    public const string WifiName = "cantio-wifi";         // jak w kreatorze (cantio-siec)

    public const string Denied = "System nie pozwala programowi zmienić sieci. Uruchom ponownie komputer.";
    private const string NoChange = "Sieć została bez zmian.";
    private const string NotRestored = "Poprzednia sieć też nie wróciła: włącz ją tu jeszcze raz albo uruchom komputer ponownie.";

    private static int _changing;

    /// <summary>true = trwa przełączanie; program nie może się wtedy skończyć, bo komputer zostałby bez sieci.</summary>
    public static bool Changing => Volatile.Read(ref _changing) > 0;

    private static T Change<T>(Func<T> work)
    {
        Interlocked.Increment(ref _changing);
        try { return work(); }
        finally { Interlocked.Decrement(ref _changing); }
    }

    private sealed record Profile(string Uuid, string Name, bool Active);

    public Network() : this(Run) { }

    // ─── reguły ───────────────────────────────────────────────────────────────

    /// <returns>null = nazwa dobra, inaczej zdanie dla człowieka.</returns>
    public static string? SsidProblem(string ssid) =>
        ssid.Trim().Length == 0 ? "Podaj nazwę sieci."
        : Encoding.UTF8.GetByteCount(ssid) > 32 ? "Nazwa sieci jest za długa (najwyżej 32 znaki, polskie litery liczą się podwójnie)."
        : ssid.Any(Unprintable) ? "Nazwa sieci zawiera niedozwolony znak." : null;

    public static string? PasswordProblem(string password) =>
        password.Length is < 8 or > 63 || password.Any(c => c is < ' ' or > '~') || password.Trim() != password
            ? "Hasło musi mieć od 8 do 63 znaków, bez polskich liter i bez spacji na początku i końcu." : null;

    /// <summary>Wyjście <c>-f SECURITY,SSID device wifi list</c> (najsilniejsze pierwsze); powtórki, ukryte i sieci firmowe odpadają.
    /// Otwarta sieć o nazwie sieci z hasłem to osobna pozycja, żeby podstawiona nie zastąpiła prawdziwej.</summary>
    public static List<WifiNetwork> ParseList(string output) => Lines(output)
        .Select(l => l.Split(':', 2))
        .Where(p => p.Length == 2 && p[1].Length > 0 && !p[1].Any(Unprintable))
        .Select(p => new WifiNetwork(p[1], ParseSecurity(p[0])))
        .Where(n => n.Security != WifiSecurity.Unsupported)
        .DistinctBy(n => (n.Ssid, n.Security)).Take(40).ToList();

    /// <summary>Znaki, którymi można udawać inną nazwę; łączniki U+200C i U+200D zostają, bo są w złożonych emoji.</summary>
    private static bool Unprintable(char c) => char.IsControl(c) || (char.GetUnicodeCategory(c) == UnicodeCategory.Format && c is not ('\u200C' or '\u200D'));

    private static WifiSecurity ParseSecurity(string text)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || words is ["--"]) return WifiSecurity.Open;
        if (words.Contains("802.1X")) return WifiSecurity.Unsupported;
        if (words.Contains("WPA1") || words.Contains("WPA2")) return WifiSecurity.Psk;
        return words.Contains("WPA3") ? WifiSecurity.Sae : WifiSecurity.Unsupported;   // WEP, OWE
    }

    /// <summary>Zdanie nad przyciskami; null = NetworkManager nie odpowiada.</summary>
    public static string Sentence(NetworkState? s)
    {
        if (s == null) return "Tym komputerem nie zarządza NetworkManager, więc sieci nie da się tu zmienić.";
        var parts = new List<string>();
        if (s.Hotspot != null) parts.Add($"własna sieć Cantio „{s.Hotspot}”");
        if (s.Wifi != null) parts.Add($"sieć Wi-Fi „{s.Wifi}”");
        if (s.Cable) parts.Add("kabel");
        var now = parts.Count == 0 ? "Teraz: brak połączenia z siecią." : $"Teraz: {string.Join(" i ", parts)}.";
        return s.HasWifi ? now : now + " Ten komputer nie ma karty Wi-Fi.";
    }

    // ─── czynności ────────────────────────────────────────────────────────────

    /// <returns>null = brak nmcli albo NetworkManager nie działa.</returns>
    public NetworkState? State()
    {
        var devices = Nm("-t", "-e", "no", "-f", "TYPE,STATE", "device");
        if (!devices.Ok) return null;
        var types = Lines(devices.Output).ToList();
        var profiles = WifiProfiles();
        var hotspot = profiles.Find(p => p.Name == HotspotName);
        var wifi = profiles.Find(p => p.Active && p.Name != HotspotName);
        var saved = hotspot == null ? null : Ssid(hotspot);
        return new(types.Any(t => t.StartsWith("wifi:")), types.Contains("ethernet:connected"),
            wifi == null ? null : Ssid(wifi), hotspot?.Active == true ? saved : null, saved);
    }

    /// <summary>Sieci w zasięgu. Działająca własna sieć jest na ten czas wyłączana: jedna karta nie nadaje i nie szuka naraz.</summary>
    /// <returns><c>Problem</c> = zdanie dla człowieka (także gdy sieci znaleziono, ale własna nie wróciła); null = w porządku.</returns>
    public (List<WifiNetwork> Found, string? Problem) Scan() => Change(() =>
    {
        const string failed = "Nie udało się poszukać sieci (szczegóły w logu).";
        var hotspot = WifiProfiles().Find(p => p.Name == HotspotName && p.Active);
        if (hotspot != null && Nm("-w", "20", "connection", "down", "uuid", hotspot.Uuid) is { Ok: false } down)
            return ([], IsDenied(down) ? Denied : failed);
        var list = List();
        if (hotspot != null)
        {
            if (list.Ok && ParseList(list.Output).Count == 0)
            {
                Thread.Sleep(RescanDelay);   // karta dopiero wychodzi z nadawania
                list = List();
            }
            if (!Up(hotspot.Uuid).Ok)
                return (ParseList(list.Output), "Własna sieć Cantio nie wróciła po szukaniu. Włącz ją przyciskiem poniżej albo połącz komputer z siecią z listy.");
        }
        return list.Ok ? (ParseList(list.Output), null) : ([], IsDenied(list) ? Denied : failed);

        NmResult List() => Nm("-t", "-e", "no", "-f", "SECURITY,SSID", "device", "wifi", "list", "--rescan", "yes");
    });

    public TimeSpan RescanDelay { get; init; } = TimeSpan.FromSeconds(4);

    public bool Knows(string ssid) => Saved(ssid) != null;

    /// <summary>Łączy z siecią; puste hasło = zapamiętane (albo sieć otwarta). Przy porażce wraca poprzednia sieć.</summary>
    /// <returns>null = połączono, inaczej zdanie dla człowieka.</returns>
    public string? Connect(WifiNetwork network, string password) => Change(() =>
    {
        var before = WifiProfiles();
        var saved = Saved(network.Ssid);
        bool useSaved = password.Length == 0 && saved != null;
        string? problem = null;
        if (!useSaved && network.Security != WifiSecurity.Open && (problem = PasswordProblem(password)) != null) return problem;

        // Zawsze NOWY profil: dotychczasowy (z dobrym hasłem) znika dopiero, gdy nowy zadziałał.
        var uuid = useSaved ? saved!.Uuid : AddWifi(network, password, out problem);
        if (uuid == null) return problem;

        var up = Up(uuid);
        if (up.Ok) up = Autoconnect(uuid, true);
        // Włączona własna sieć wygrywałaby po restarcie (priorytet 100)
        if (up.Ok && before.Find(p => p.Name == HotspotName) is { } hotspot) up = Autoconnect(hotspot.Uuid, false);
        if (!up.Ok)
        {
            if (!useSaved) Delete(uuid);
            bool restored = Restore(before);
            return IsDenied(up) ? Denied : "Nie udało się połączyć. Sprawdź hasło i zasięg. " + (restored ? NoChange : NotRestored);
        }
        if (!useSaved)
            foreach (var old in before.Where(p => p.Name == WifiName && Ssid(p) == network.Ssid)) Delete(old.Uuid);
        return null;
    });

    /// <summary>Włącza własną sieć; puste hasło = dotychczasowe. Przy porażce wracają stara nazwa, hasło i poprzednia sieć.</summary>
    public string? StartHotspot(string ssid, string password) => Change(() =>
    {
        if (SsidProblem(ssid) is { } badName) return badName;
        var before = WifiProfiles();
        var existing = before.Find(p => p.Name == HotspotName);
        if ((existing == null || password.Length > 0) && PasswordProblem(password) is { } badPassword) return badPassword;

        string? oldSsid = null, oldPassword = null, uuid = existing?.Uuid;
        NmResult step;
        if (existing != null)
        {
            // Zmiana w miejscu: cantio-tryb szuka profilu pod stałą nazwą pliku.
            oldSsid = Ssid(existing);
            if (password.Length > 0)
            {
                step = Nm("-s", "-e", "no", "-g", "802-11-wireless-security.psk", "connection", "show", "uuid", existing.Uuid);
                if (!step.Ok || step.Output.TrimEnd('\n').Length == 0) return Failure(step, true);
                oldPassword = step.Output.TrimEnd('\n');
            }
            step = Nm("connection", "modify", "uuid", existing.Uuid, "802-11-wireless.ssid", ssid);
        }
        else
        {
            step = Nm("connection", "add", "type", "wifi", "con-name", HotspotName, "ifname", "*", "autoconnect", "no", "ssid", ssid,
                "802-11-wireless.mode", "ap", "802-11-wireless.band", "bg", "802-11-wireless.powersave", "2",
                "connection.autoconnect-priority", "100", "connection.autoconnect-retries", "0",
                "802-11-wireless-security.key-mgmt", "wpa-psk", "802-11-wireless-security.proto", "rsn",
                "802-11-wireless-security.pairwise", "ccmp", "802-11-wireless-security.group", "ccmp",
                "ipv4.method", "shared", "ipv6.method", "ignore");
            uuid = Added(step);
        }
        if (step.Ok && uuid != null && password.Length > 0) step = SetPassword(uuid, password);
        if (step.Ok && uuid != null) step = Up(uuid);
        if (step.Ok && uuid != null) step = Autoconnect(uuid, true);
        if (step.Ok && uuid != null) return null;

        bool restored = true;
        if (existing == null) { if (uuid != null) Delete(uuid); }
        else
        {
            restored = Nm("connection", "modify", "uuid", existing.Uuid, "802-11-wireless.ssid", oldSsid!).Ok;
            if (oldPassword != null) restored &= SetPassword(existing.Uuid, oldPassword).Ok;
        }
        restored &= Restore(before);
        return Failure(step, restored);

        static string Failure(NmResult r, bool restored) => IsDenied(r) ? Denied
            : "Nie udało się włączyć własnej sieci (nie każda karta Wi-Fi to potrafi). " + (restored ? NoChange : NotRestored);
    });

    // ─── nmcli ────────────────────────────────────────────────────────────────

    private string? AddWifi(WifiNetwork network, string password, out string? problem)
    {
        var args = new List<string> { "connection", "add", "type", "wifi", "con-name", WifiName, "ifname", "*", "autoconnect", "no",
            "ssid", network.Ssid, "802-11-wireless.powersave", "2" };
        if (network.Security != WifiSecurity.Open)
            args.AddRange(["802-11-wireless-security.key-mgmt", network.Security == WifiSecurity.Sae ? "sae" : "wpa-psk"]);
        var step = Nm([.. args]);
        var uuid = Added(step);
        if (uuid != null && network.Security != WifiSecurity.Open)
        {
            step = SetPassword(uuid, password);
            if (!step.Ok) { Delete(uuid); uuid = null; }
        }
        problem = uuid != null ? null : IsDenied(step) ? Denied : "Nie udało się zapisać sieci (szczegóły w logu). " + NoChange;
        return uuid;
    }

    private NmResult SetPassword(string uuid, string password)
    {
        var r = nmcli($"set 802-11-wireless-security.psk {password}\nsave persistent\nquit\n", ["connection", "edit", "uuid", uuid]);
        // Edytor kończy się kodem 0 także po odmowie zapisu, więc liczy się to, co naprawdę jest w profilu.
        if (r.Ok && !IsDenied(r))
        {
            var saved = Nm("-s", "-e", "no", "-g", "802-11-wireless-security.psk", "connection", "show", "uuid", uuid);
            if (saved.Ok && saved.Output.TrimEnd('\n') == password) return saved;
        }
        AppLog.Write("Siec", $"nmcli connection edit: hasło niezapisane (kod {r.Code}).");   // bez wyjścia edytora: bywa w nim hasło
        return new(r.Ok ? 1 : r.Code, "", IsDenied(r) ? DeniedMark : "");
    }

    private NmResult Up(string uuid) => Nm("-w", "45", "connection", "up", "uuid", uuid);

    private NmResult Autoconnect(string uuid, bool on) =>
        Nm("connection", "modify", "uuid", uuid, "connection.autoconnect", on ? "yes" : "no");

    private void Delete(string uuid) => Nm("connection", "delete", "uuid", uuid);

    private bool Restore(List<Profile> before) => before.Where(p => p.Active).ToList().TrueForAll(p => Up(p.Uuid).Ok);

    private Profile? Saved(string ssid) => WifiProfiles().Where(p => p.Name != HotspotName && Ssid(p) == ssid)
        .OrderByDescending(p => p.Name == WifiName).FirstOrDefault();

    private string Ssid(Profile p) =>
        Nm("-e", "no", "-g", "802-11-wireless.ssid", "connection", "show", "uuid", p.Uuid).Output.TrimEnd('\n');

    private List<Profile> WifiProfiles() => Lines(Nm("-t", "-e", "no", "-f", "UUID,TYPE,ACTIVE,NAME", "connection", "show").Output)
        .Select(l => l.Split(':', 4))
        .Where(p => p.Length == 4 && p[1] is "wifi" or "802-11-wireless")
        .Select(p => new Profile(p[0], p[3], p[2] == "yes")).ToList();

    private static string? Added(NmResult r) => r.Ok && UuidPattern().Match(r.Output) is { Success: true } m ? m.Groups[1].Value : null;

    [GeneratedRegex(@"\(([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})\)")]
    private static partial Regex UuidPattern();

    private const string DeniedMark = "Insufficient privileges";

    private static bool IsDenied(NmResult r) =>
        (r.Error + r.Output).Contains(DeniedMark, StringComparison.OrdinalIgnoreCase)
        || (r.Error + r.Output).Contains("not authorized", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private NmResult Nm(params string[] args)
    {
        var r = nmcli(null, args);
        if (!r.Ok) AppLog.Write("Siec", string.Create(CultureInfo.InvariantCulture,
            $"nmcli {string.Join(' ', args.SkipWhile(a => a is not ("connection" or "device")).Take(2))}: kod {r.Code} {r.Error.Trim()}"));
        return r;
    }

    private static NmResult Run(string? input, string[] args)
    {
        var info = UsbDrives.Command("nmcli", args);
        info.RedirectStandardInput = true;
        info.StandardOutputEncoding = info.StandardErrorEncoding = info.StandardInputEncoding = new UTF8Encoding(false);
        info.Environment["LC_ALL"] = "C.UTF-8";   // stałe napisy do rozpoznania, polskie litery w nazwach sieci bez zmian
        try
        {
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (input != null) process.StandardInput.Write(input);
            process.StandardInput.Close();
            if (!process.WaitForExit(TimeSpan.FromSeconds(70)))
            {
                process.Kill(entireProcessTree: true);
                return new(-1, "", "brak odpowiedzi");
            }
            return new(process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
        }
        catch (Exception ex) { return new(-1, "", ex.GetType().Name); }   // np. brak nmcli
    }
}
