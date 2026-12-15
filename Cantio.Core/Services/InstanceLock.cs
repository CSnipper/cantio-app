using System.IO;

namespace Cantio.Services;

/// <summary>
/// Jedna kopia programu na katalog bazy (D11): blokada systemowa pliku <c>cantio.lock</c> trzymana do końca procesu.
/// Blokada, a nie samo istnienie pliku: po <c>kill -9</c> system zwalnia ją sam, więc kolejny start nie widzi "śmieci".
/// </summary>
public static class InstanceLock
{
    public const string FileName = "cantio.lock";

    /// <summary>Kod wyjścia drugiej kopii ("już działa").</summary>
    public const int AlreadyRunningExitCode = 11;

    /// <summary>
    /// Czy wyjątek to konflikt blokady (inna kopia trzyma plik), a nie pełny dysk / system plików tylko do odczytu / zła ścieżka.
    /// Oparte na HResult sprawdzonym empirycznie: Windows = ERROR_SHARING_VIOLATION (32) lub ERROR_LOCK_VIOLATION (33) w dolnych 16 bitach,
    /// Linux (.NET, flock) = errno EWOULDBLOCK (11); EROFS daje 30, PathTooLong ma własny HResult. Komunikat nie jest brany pod uwagę (zależy od języka).
    /// Próba "otwórz ten sam plik tylko do odczytu" nie rozróżnia: przy blokadzie nadzorowanej flockiem/FileShare.None pada tak samo.
    /// </summary>
    public static bool IsLockConflict(IOException ex) =>
        OperatingSystem.IsWindows() ? (ex.HResult & 0xFFFF) is 32 or 33 : ex.HResult == 11;

    /// <summary>
    /// Zwraca uchwyt do trzymania do końca procesu (NIE zamykać), Held=false gdy blokuje inna kopia (<see cref="IsLockConflict"/>).
    /// Brak katalogu albo błąd inny niż konflikt blokady = start bez blokady (nie tworzymy katalogów, nie blokujemy startu).
    /// </summary>
    public static (bool Held, FileStream? Handle) TryAcquire(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return (true, null);
            var path = Path.Combine(dir, FileName);
            try { return (true, new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
            // Plik blokady cudzy (np. roota, 644): do zapisu nie wejdziemy, ale blokada działa też na uchwycie tylko do odczytu.
            catch (UnauthorizedAccessException) when (File.Exists(path))
            { return (true, new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)); }
        }
        catch (IOException ex) when (IsLockConflict(ex)) { return (false, null); }
        catch (Exception ex)
        {
            AppLog.Write("InstanceLock", $"blokada niedostępna ({ex.Message}) - start bez blokady");
            return (true, null);
        }
    }
}
