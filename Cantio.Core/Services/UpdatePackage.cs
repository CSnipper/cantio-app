using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Cantio.Services;

public enum UpdateCheck { Ok, NoSignature, BadSignature, BadManifest, NotNewer, Rejected, UnsafePath, TooLarge, NoSpace, IoError }

/// <summary>Wynik sprawdzenia paczki: Version z manifestu (tylko gdy odczytana), Message do logu.</summary>
public sealed record UpdateResult(UpdateCheck Check, Version? Version, string Message)
{
    public bool IsOk => Check == UpdateCheck.Ok;
}

/// <summary>
/// Sprawdzanie i rozpakowanie podpisanej paczki aktualizacji Linuksa (<c>tar.gz</c> + <c>.sig</c>).
/// Kolejność wołającego: <see cref="VerifySignature"/> → dopiero przy Ok <see cref="Extract"/>.
/// </summary>
public static class UpdatePackage
{
    public const string ManifestName = "cantio-paczka.json";
    public const string ExpectedArch = "linux-x64";
    public const string MainBinary = "Cantio.Linux";
    public const long MaxUnpackedBytes = 500L * 1024 * 1024;
    public const int MaxEntries = 2000;

    /// <summary>
    /// Podpis ECDSA P-256/SHA-256, r‖s (IEEE P1363, jak <c>VerifyData</c> w LicenseKey), base64 w jednej
    /// linii w <paramref name="sigPath"/>. Skrót liczony strumieniowo (paczka ~60 MB, słaby procesor).
    /// Brak pliku .sig = NoSignature; zła treść / zły klucz (także pusty) = BadSignature.
    /// </summary>
    public static UpdateResult VerifySignature(string packagePath, string sigPath, string publicKeyBase64)
    {
        if (!File.Exists(sigPath)) return Fail(UpdateCheck.NoSignature, "Brak pliku podpisu .sig.");
        try
        {
            byte[] sig;
            try { sig = Convert.FromBase64String(File.ReadAllText(sigPath).Trim()); }
            catch (FormatException) { return Fail(UpdateCheck.BadSignature, "Podpis nie jest poprawnym base64."); }
            if (sig.Length != 64) return Fail(UpdateCheck.BadSignature, $"Podpis ma {sig.Length} bajtów zamiast 64.");

            byte[] hash;
            using (var fs = File.OpenRead(packagePath)) hash = SHA256.HashData(fs);

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64), out _);
            return ecdsa.VerifyHash(hash, sig, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                ? new UpdateResult(UpdateCheck.Ok, null, "Podpis poprawny.")
                : Fail(UpdateCheck.BadSignature, "Podpis nie pasuje do paczki i klucza wydań.");
        }
        catch (IOException e) { return Fail(UpdateCheck.IoError, "Błąd odczytu: " + e.Message); }
        catch (UnauthorizedAccessException e) { return Fail(UpdateCheck.IoError, "Błąd odczytu: " + e.Message); }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException)
        { return Fail(UpdateCheck.BadSignature, "Klucz wydań niepoprawny lub pusty — paczka odrzucona."); }
    }

    /// <summary>
    /// Rozpakowuje paczkę do <paramref name="destDir"/> i sprawdza manifest. WOŁAĆ TYLKO PO udanym
    /// <see cref="VerifySignature"/> (i na kopii, nie na pliku z pendrive'a).
    /// destDir musi nie istnieć albo być pusty (niepusty = IoError, nic nie ruszamy). Przy każdym innym
    /// błędzie destDir jest usuwany. Przyjmowane są tylko zwykłe pliki i katalogi; dowiązania, pliki
    /// specjalne, ścieżki bezwzględne, segment <c>..</c> i wyjście poza destDir = UnsafePath.
    /// Na nie-Windows odbiera grupie i innym prawo zapisu (chmod go-w), zachowując bit wykonywania.
    /// Kolejność wersji: najpierw Rejected, potem NotNewer — wersja odrzucona ma dostać własny komunikat,
    /// choćby była też starsza. <paramref name="maxBytes"/>/<paramref name="maxEntries"/> to limity
    /// (parametry istnieją, by test nie musiał tworzyć 500 MB).
    /// </summary>
    public static UpdateResult Extract(string packagePath, string destDir, Version current,
        IReadOnlyCollection<Version> rejected, long maxBytes = MaxUnpackedBytes, int maxEntries = MaxEntries)
    {
        try
        {
            if (Directory.Exists(destDir) && Directory.EnumerateFileSystemEntries(destDir).Any())
                return Fail(UpdateCheck.IoError, "Katalog docelowy nie jest pusty.");
            var r = DoExtract(packagePath, destDir, current, rejected, maxBytes, maxEntries);
            if (!r.IsOk) TryDelete(destDir);
            return r;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            TryDelete(destDir);
            return Fail(UpdateCheck.IoError, "Błąd rozpakowania: " + e.Message);
        }
    }

    private static UpdateResult DoExtract(string packagePath, string destDir, Version current,
        IReadOnlyCollection<Version> rejected, long maxBytes, int maxEntries)
    {
        var root = Path.GetFullPath(destDir);
        var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);

        long total = 0;
        int count = 0;
        using var gz = new GZipStream(File.OpenRead(packagePath), CompressionMode.Decompress);
        using var tar = new TarReader(gz);
        TarEntry? entry;
        while ((entry = tar.GetNextEntry(copyData: false)) != null)
        {
            if (++count > maxEntries) return Fail(UpdateCheck.TooLarge, $"Więcej niż {maxEntries} wpisów.");
            var isDir = entry.EntryType == TarEntryType.Directory;
            if (!isDir && entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                return Fail(UpdateCheck.UnsafePath, $"Niedozwolony typ wpisu ({entry.EntryType}): {entry.Name}");

            var name = entry.Name.Replace('\\', '/');
            if (name.Length == 0 || name.StartsWith('/') || Path.IsPathRooted(name) || name.Split('/').Contains(".."))
                return Fail(UpdateCheck.UnsafePath, "Niedozwolona ścieżka w paczce: " + entry.Name);
            var full = Path.GetFullPath(Path.Combine(root, name));
            if (!full.StartsWith(rootPrefix, StringComparison.Ordinal) && !(isDir && full + Path.DirectorySeparatorChar == rootPrefix))
                return Fail(UpdateCheck.UnsafePath, "Ścieżka wychodzi poza katalog docelowy: " + entry.Name);

            if (isDir) { Directory.CreateDirectory(full); continue; }

            total += entry.Length;
            if (total > maxBytes) return Fail(UpdateCheck.TooLarge, $"Więcej niż {maxBytes} bajtów po rozpakowaniu.");
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            using (var outFs = new FileStream(full, FileMode.Create, FileAccess.Write))
                entry.DataStream?.CopyTo(outFs);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(full, entry.Mode & ~(UnixFileMode.GroupWrite | UnixFileMode.OtherWrite));
        }

        return CheckManifest(root, current, rejected);
    }

    private static UpdateResult CheckManifest(string root, Version current, IReadOnlyCollection<Version> rejected)
    {
        var path = Path.Combine(root, ManifestName);
        if (!File.Exists(path)) return Fail(UpdateCheck.BadManifest, "Brak " + ManifestName);
        Version? v;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var o = doc.RootElement;
            string? ver = o.ValueKind == JsonValueKind.Object && o.TryGetProperty("version", out var pv) && pv.ValueKind == JsonValueKind.String ? pv.GetString() : null;
            string? arch = o.ValueKind == JsonValueKind.Object && o.TryGetProperty("arch", out var pa) && pa.ValueKind == JsonValueKind.String ? pa.GetString() : null;
            if (!Version.TryParse(ver, out v)) return Fail(UpdateCheck.BadManifest, "Wersja w manifeście nieczytelna.");
            if (arch != ExpectedArch) return Fail(UpdateCheck.BadManifest, "Zła architektura w manifeście.");
        }
        catch (JsonException) { return Fail(UpdateCheck.BadManifest, "Manifest nie jest poprawnym JSON."); }
        if (!File.Exists(Path.Combine(root, MainBinary))) return Fail(UpdateCheck.BadManifest, "Brak pliku " + MainBinary + " w paczce.");

        if (IsRejected(rejected, v)) return new UpdateResult(UpdateCheck.Rejected, v, $"Wersja {v} była już odrzucona.");
        if (CompareVersions(v, current) <= 0) return new UpdateResult(UpdateCheck.NotNewer, v, $"Wersja {v} nie jest nowsza niż {current}.");
        return new UpdateResult(UpdateCheck.Ok, v, $"Paczka {v} gotowa.");
    }

    /// <summary>
    /// Jedyne porównanie wersji aktualizacji: brakujące składniki to 0 (<c>System.Version</c> uznaje 2.9.0 za nowszą
    /// niż 2.9). Wartości zostają w oryginalnym zapisie - trafiają do znaczników i komunikatów.
    /// </summary>
    public static int CompareVersions(Version a, Version b) => Full(a).CompareTo(Full(b));

    public static bool IsRejected(IReadOnlyCollection<Version> rejected, Version v) => rejected.Any(r => CompareVersions(r, v) == 0);

    private static Version Full(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    /// <summary>Czy dysk, na którym leży <paramref name="dir"/>, ma ≥ <paramref name="bytes"/> wolnego miejsca. Błąd = false.</summary>
    public static bool HasSpace(string dir, long bytes)
    {
        try { return new DriveInfo(Path.GetFullPath(dir)).AvailableFreeSpace >= bytes; }
        catch { return false; }
    }

    private static UpdateResult Fail(UpdateCheck c, string msg) => new(c, null, msg);

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}
