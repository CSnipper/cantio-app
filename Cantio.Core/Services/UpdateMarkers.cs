using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cantio.Services;

/// <summary>Paczka znaleziona na nośniku; Version pochodzi z NAZWY pliku i służy tylko do wyboru (decyduje manifest).</summary>
public sealed record UsbPackage(string Device, string Path, Version Version);

/// <summary>
/// Kontrakt 6a program ↔ pętla ↔ skrypt aktualizacji: pliki w <c>&lt;dane&gt;/aktualizacja</c> oraz przygotowanie paczki
/// (kopia z nośnika → podpis na KOPII → rozpakowanie do <c>&lt;APP&gt;.new</c>). Bez UI.
/// Nazwy z nośnika są niezaufane: tylko katalog główny i tylko zwykłe pliki (nie dowiązania).
/// </summary>
public sealed class UpdateMarkers(string dataDir)
{
    private const int MaxSigBytes = 1024;   // podpis to 88 znaków base64; większy plik to nie podpis

    public string Dir { get; } = Path.Combine(dataDir, "aktualizacja");
    private string PendingPath => Path.Combine(Dir, "oczekuje");
    private string StagingDir => Path.Combine(Dir, "paczka");

    /// <summary>Trwa próba świeżo zainstalowanej wersji (plik <c>proba</c>; usuwa go tylko pętla).</summary>
    public static bool InTrial(string dataDir) => File.Exists(Path.Combine(dataDir, "aktualizacja", "proba"));

    /// <summary>Rezygnacja z przygotowanej paczki: <c>oczekuje</c>, kopia i <c>&lt;appDir&gt;.new</c> znikają.</summary>
    public void Discard(string appDir)
    {
        if (File.Exists(PendingPath)) File.Delete(PendingPath);
        DeleteDir(StagingDir);
        DeleteDir(NewDir(appDir));
    }

    private static string NewDir(string appDir) => Path.TrimEndingDirectorySeparator(appDir) + ".new";

    /// <summary>Zapis atomowy (plik tymczasowy obok + rename), linie kończone <c>\n</c>.</summary>
    public void WritePending(Version old, Version next)
    {
        CreatePrivate(Dir);
        var tmp = PendingPath + ".tmp";
        File.WriteAllText(tmp, $"stara={old}\nnowa={next}\n");
        File.Move(tmp, PendingPath, overwrite: true);
    }

    public IReadOnlyList<Version> ReadRejected()
    {
        var result = new List<Version>();
        try
        {
            var path = Path.Combine(Dir, "odrzucone");
            if (File.Exists(path))
                foreach (var line in File.ReadAllLines(path))
                    if (Version.TryParse(line.Trim(), out var v)) result.Add(v);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { AppLog.Write("Aktualizacja", "Odczyt 'odrzucone': " + e.Message); }
        return result;
    }

    /// <summary>Plik <c>powrot</c> czytany raz: po odczycie znika (także niepoprawny). null = brak komunikatu.</summary>
    public (Version Old, Version New)? TakeRollback()
    {
        var path = Path.Combine(Dir, "powrot");
        try
        {
            if (!File.Exists(path)) return null;
            var map = new Dictionary<string, string>();
            foreach (var line in File.ReadAllLines(path))
                if (line.Split('=', 2) is [var k, var v]) map[k.Trim()] = v.Trim();
            File.Delete(path);
            return Version.TryParse(map.GetValueOrDefault("stara"), out var old) && Version.TryParse(map.GetValueOrDefault("nowa"), out var next)
                ? (old, next) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AppLog.Write("Aktualizacja", "Odczyt 'powrot': " + e.Message);
            return null;
        }
    }

    /// <summary>
    /// <c>nieudana</c> (pisze skrypt po nieudanej zamianie, linia <c>nowa=X.Y</c>): tej wersji nie instalujemy, póki nośnik
    /// z nią jest włożony - inaczej restart w kółko. Gdy nośnika nie ma, plik znika. <paramref name="allMounted"/> = false:
    /// któraś partycja nie jest zamontowana, więc brak paczki nie dowodzi wyjęcia. Zwraca blokowaną wersję albo null.
    /// </summary>
    public Version? BlockedAfterFailure(IEnumerable<UsbPackage> packages, bool allMounted)
    {
        var path = Path.Combine(Dir, "nieudana");
        try
        {
            if (ReadFailedInstall() is not { } failed) return null;
            // shortcut: porównanie z wersją z NAZWY pliku; paczka nazwana inaczej niż jej manifest nie zostanie zablokowana.
            if (!allMounted || packages.Any(p => UpdatePackage.CompareVersions(p.Version, failed) == 0)) return failed;
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { AppLog.Write("Aktualizacja", "Znacznik 'nieudana': " + e.Message); }
        return null;
    }

    /// <summary>Wersja ze znacznika <c>nieudana</c> (bez kasowania) albo null.</summary>
    public Version? ReadFailedInstall()
    {
        try
        {
            var path = Path.Combine(Dir, "nieudana");
            if (!File.Exists(path)) return null;
            Version? failed = null;
            foreach (var line in File.ReadAllLines(path))
                if (line.Split('=', 2) is ["nowa", var v]) Version.TryParse(v.Trim(), out failed);
            return failed;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { AppLog.Write("Aktualizacja", "Znacznik 'nieudana': " + e.Message); return null; }
    }

    /// <summary>Przy starcie: <c>nieudana</c> z wersją ≤ bieżącej jest nieaktualna (usuwana); zwraca tylko nowszą.</summary>
    public Version? FailedInstallAtStart(Version current)
    {
        if (ReadFailedInstall() is not { } failed) return null;
        if (UpdatePackage.CompareVersions(failed, current) > 0) return failed;
        try { File.Delete(Path.Combine(Dir, "nieudana")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { AppLog.Write("Aktualizacja", "Znacznik 'nieudana': " + e.Message); }
        return null;
    }

    /// <summary>AC9: pętla <c>cantio-run.sh</c> obok programu zgłasza obsługę aktualizacji linią <c>PETLA_WERSJA=n</c>, n ≥ 1.</summary>
    public static bool LoopSupportsUpdates(string appDir)
    {
        try
        {
            var path = Path.Combine(appDir, "cantio-run.sh");
            if (!File.Exists(path)) return false;
            foreach (var line in File.ReadLines(path))
                if (Regex.Match(line, @"^PETLA_WERSJA=(\d+)\s*(#.*)?$") is { Success: true } m)
                    return int.TryParse(m.Groups[1].Value, out var n) && n >= 1;
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Najnowsza (liczbowo) paczka z podpisem w katalogu głównym nośnika albo null. Do <paramref name="unsigned"/>
    /// trafiają nazwy paczek bez <c>.sig</c> nowszych od zwróconej (wołający mówi o nich użytkownikowi).
    /// </summary>
    public static UsbPackage? FindPackage(string device, string root, ICollection<string>? unsigned = null)
    {
        try
        {
            UsbPackage? best = null;
            var noSig = new List<(string Name, Version Version)>();
            foreach (var file in new DirectoryInfo(root).EnumerateFiles())
            {
                var m = Regex.Match(file.Name, @"^Cantio\.Linux-(\d+(?:\.\d+){1,3})-linux-x64\.tar\.gz$");
                if (!m.Success || !Version.TryParse(m.Groups[1].Value, out var v)) continue;
                var sig = new FileInfo(file.FullName + ".sig");
                if (file.LinkTarget != null || sig.LinkTarget != null) continue;
                if (!sig.Exists) { noSig.Add((file.Name, v)); continue; }
                if (best == null || UpdatePackage.CompareVersions(v, best.Version) > 0) best = new UsbPackage(device, file.FullName, v);
            }
            foreach (var (name, v) in noSig)
                if (best == null || UpdatePackage.CompareVersions(v, best.Version) > 0) unsigned?.Add(name);
            return best;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AppLog.Write("Aktualizacja", $"Przegląd nośnika {root}: {e.Message}");
            return null;
        }
    }

    /// <summary>Partycje wymienne FAT32/exFAT z <c>lsblk -J -l -o PATH,RM,HOTPLUG,FSTYPE,MOUNTPOINT</c>. Zły JSON = wyjątek.</summary>
    public static List<(string Device, string? MountPoint)> RemovablePartitions(string lsblkJson)
    {
        using var doc = JsonDocument.Parse(lsblkJson);
        var result = new List<(string, string?)>();
        static string? Text(JsonElement o, string name)
            => o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        static bool Flag(JsonElement o, string name)   // nowy util-linux: true/false, starszy: "1"/"0"
            => o.TryGetProperty(name, out var p) && (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.String && p.GetString() == "1");
        foreach (var d in doc.RootElement.GetProperty("blockdevices").EnumerateArray())
        {
            var path = Text(d, "path");
            if (path == null || !path.StartsWith("/dev/", StringComparison.Ordinal)) continue;
            if (!Flag(d, "rm") && !Flag(d, "hotplug")) continue;
            if (Text(d, "fstype") is not ("vfat" or "exfat")) continue;
            result.Add((path, Text(d, "mountpoint")));
        }
        return result;
    }

    /// <summary>
    /// Kopia paczki na dysk (AC5: przerwanie = <see cref="CopyAborted"/>), sprawdzenie podpisu na KOPII i rozpakowanie do
    /// <c>&lt;appDir&gt;.new</c>. Nie pisze <c>oczekuje</c> — to robi wołający tuż przed wyjściem. Przy błędzie nic nie zostaje.
    /// </summary>
    public UpdateResult Prepare(UsbPackage package, string appDir, Version current, string publicKeyBase64,
        IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var newDir = NewDir(appDir);
        var copy = Path.Combine(StagingDir, "paczka.tar.gz");
        bool ok = false;
        try
        {
            CreatePrivate(Dir);
            Discard(appDir);
            CreatePrivate(StagingDir);

            var size = FromStick(() => new FileInfo(package.Path).Length);
            if (!UpdatePackage.HasSpace(StagingDir, 3 * size))
                return new(UpdateCheck.NoSpace, null, $"Za mało miejsca: potrzeba {3 * size} bajtów.");
            if (FromStick(() => new FileInfo(package.Path + ".sig").Length) > MaxSigBytes)
                return new(UpdateCheck.BadSignature, null, "Plik .sig jest za duży.");
            var sig = FromStick(() => File.ReadAllBytes(package.Path + ".sig"));
            File.WriteAllBytes(copy + ".sig", sig);
            using (var src = FromStick(() => File.OpenRead(package.Path)))
            using (var dst = File.Create(copy))
                CopyFromStick(src, dst, size, progress, ct);
            ct.ThrowIfCancellationRequested();

            var result = VerifyAndExtract(copy, newDir, current, publicKeyBase64);
            ok = result.IsOk;
            return result;
        }
        catch (Exception e) when (e is SourceReadException or OperationCanceledException)
        {
            AppLog.Write("Aktualizacja", "Odczyt z nośnika: " + e.Message);
            return new(UpdateCheck.IoError, null, CopyAborted);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(UpdateCheck.IoError, null, $"{WriteFailed}: {e.Message}");
        }
        finally
        {
            try
            {
                DeleteDir(StagingDir);
                if (!ok) DeleteDir(newDir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { AppLog.Write("Aktualizacja", "Sprzątanie: " + e.Message); }
        }
    }

    /// <summary>
    /// Paczka już leży w <c>paczka/</c> (wysłana z Pilota): ta sama kontrola co z nośnika. Bez <see cref="Discard"/>,
    /// które skasowałoby wysłany plik; kopia znika zawsze, <c>&lt;appDir&gt;.new</c> przy błędzie.
    /// </summary>
    public UpdateResult PrepareStaged(string packagePath, string appDir, Version current, string publicKeyBase64)
    {
        var newDir = NewDir(appDir);
        bool ok = false;
        try
        {
            DeleteDir(newDir);
            var result = VerifyAndExtract(packagePath, newDir, current, publicKeyBase64);
            ok = result.IsOk;
            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(UpdateCheck.IoError, null, $"{WriteFailed}: {e.Message}");
        }
        finally
        {
            try
            {
                DeleteDir(StagingDir);
                if (!ok) DeleteDir(newDir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { AppLog.Write("Aktualizacja", "Sprzątanie: " + e.Message); }
        }
    }

    private UpdateResult VerifyAndExtract(string package, string newDir, Version current, string publicKeyBase64)
    {
        var signature = UpdatePackage.VerifySignature(package, package + ".sig", publicKeyBase64);
        return signature.IsOk ? UpdatePackage.Extract(package, newDir, current, ReadRejected()) : signature;
    }

    /// <summary>Pusty katalog <c>paczka/</c> na wysyłkę z Pilota; zwraca ścieżkę pliku paczki (podpis obok, <c>.sig</c>).</summary>
    public string CreateStaging()
    {
        CreatePrivate(Dir);
        DeleteDir(StagingDir);
        CreatePrivate(StagingDir);
        return Path.Combine(StagingDir, "paczka.tar.gz");
    }

    public void DiscardStaging() => DeleteDir(StagingDir);

    public const string CopyAborted = "Wyjęto pendrive — aktualizacja przerwana";
    public const string WriteFailed = "Błąd zapisu na dysku minipc — aktualizacja przerwana";

    /// <summary>Błąd odczytu z nośnika - w odróżnieniu od błędu zapisu na dysk minipc.</summary>
    private sealed class SourceReadException(string message) : IOException(message);

    private static T FromStick<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SourceReadException(e.Message); }
    }

    /// <summary>Kopia z nośnika (publiczna dla testów). Błąd odczytu i ucięty plik to inny wyjątek niż błąd zapisu.</summary>
    public static void CopyFromStick(Stream src, Stream dst, long size, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var buffer = new byte[1 << 20];
        long done = 0;
        int read, last = -1;
        while ((read = FromStick(() => src.Read(buffer, 0, buffer.Length))) > 0)
        {
            ct.ThrowIfCancellationRequested();
            dst.Write(buffer, 0, read);
            done += read;
            int percent = (int)(done * 100 / Math.Max(1, size));
            if (percent != last) progress?.Report(last = percent);
        }
        if (done != size) throw new SourceReadException($"Skopiowano {done} z {size} bajtów.");
    }

    public static bool IsReadError(Exception e) => e is SourceReadException;

    /// <summary>Komunikat dla człowieka; szczegóły (<see cref="UpdateResult.Message"/>) idą do logu.</summary>
    public static string UserText(UpdateResult r) => r.Check switch
    {
        UpdateCheck.NoSignature => "Aktualizacja odrzucona: brak pliku podpisu.",
        UpdateCheck.BadSignature => "Aktualizacja odrzucona: podpis paczki się nie zgadza.",
        UpdateCheck.NotNewer => "Ta wersja jest już zainstalowana.",
        UpdateCheck.Rejected => "Ta wersja była już odrzucona.",
        UpdateCheck.NoSpace => "Za mało miejsca na dysku na aktualizację.",
        UpdateCheck.IoError when r.Message == CopyAborted => CopyAborted,
        UpdateCheck.IoError when r.Message.StartsWith(WriteFailed, StringComparison.Ordinal) => WriteFailed,
        UpdateCheck.IoError => "Błąd aktualizacji (szczegóły w logu).",
        _ => "Aktualizacja odrzucona: uszkodzona paczka.",
    };

    private static void CreatePrivate(string dir)
    {
        Directory.CreateDirectory(dir);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void DeleteDir(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
}

/// <summary>Które paczki proponować. Nośnik raz obsłużony (pytanie, błąd, stara wersja) milczy do wyjęcia.</summary>
public sealed class UpdateOffers
{
    private readonly HashSet<string> _handled = [];

    public void Handle(string device) => _handled.Add(device);

    /// <summary>Najnowsza nowsza i nieodrzucona paczka z nieobsłużonych nośników; <paramref name="present"/> = nośniki teraz włożone.</summary>
    public UsbPackage? Next(IReadOnlyCollection<string> present, IEnumerable<UsbPackage> packages, Version current,
        IReadOnlyCollection<Version> rejected, Action<string> log)
    {
        _handled.IntersectWith(present);
        UsbPackage? best = null;
        foreach (var p in packages)
        {
            if (_handled.Contains(p.Device)) continue;
            bool old = UpdatePackage.CompareVersions(p.Version, current) <= 0;
            if (old || UpdatePackage.IsRejected(rejected, p.Version))
            {
                Handle(p.Device);
                log($"Paczka {p.Version} na {p.Device}: " + (old ? $"nie jest nowsza niż {current}." : "wersja odrzucona."));
            }
            else if (best == null || UpdatePackage.CompareVersions(p.Version, best.Version) > 0) best = p;
        }
        return best;
    }

    /// <summary>Q5 b: nic nie jest pokazywane = brak sesji, ekran wygaszony albo projektor nie dostał jeszcze żadnego slajdu.</summary>
    public static bool NothingShown(bool blanked, object? frame) => blanked || frame == null;
}
