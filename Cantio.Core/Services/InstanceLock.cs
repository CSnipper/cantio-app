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
    /// Zwraca uchwyt do trzymania do końca procesu (NIE zamykać), Held=false gdy blokuje inna kopia.
    /// Brak katalogu albo błąd inny niż zajęty plik = start bez blokady (nie tworzymy katalogów, nie blokujemy startu).
    /// </summary>
    public static (bool Held, FileStream? Handle) TryAcquire(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return (true, null);
            var fs = new FileStream(Path.Combine(dir, FileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return (true, fs);
        }
        catch (IOException) { return (false, null); }
        catch (Exception ex)
        {
            AppLog.Write("InstanceLock", $"blokada niedostępna ({ex.Message}) - start bez blokady");
            return (true, null);
        }
    }
}
