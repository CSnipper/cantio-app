namespace Cantio.Services;

/// <summary>
/// Wybór portu serwera Pilota przy starcie (D3a): skonfigurowany, a gdy zajęty - zapasowy 8765 tylko na tę sesję
/// (ustawienie w bazie bez zmian); gdy i on zajęty - brak serwera, projekcja działa dalej.
/// </summary>
public static class PilotPortFallback
{
    public const int FallbackPort = 8765;

    public sealed record Choice(int? Port, bool UsedFallback, string? Message);

    /// <param name="fallback">Parametr tylko dla testów; host zawsze używa 8765.</param>
    /// <param name="tryStart">Próba uruchomienia serwera na porcie; true = działa (wyjątek bindowania zamienia host na false).</param>
    public static Choice Resolve(int configured, Func<int, bool> tryStart, int fallback = FallbackPort)
    {
        if (tryStart(configured)) return new Choice(configured, false, null);
        if (configured != fallback && tryStart(fallback))
            return new Choice(fallback, true,
                $"Port Pilota {configured} jest zajęty - serwer działa na porcie {fallback} tylko w tej sesji (ustawienie bez zmian).");
        return new Choice(null, false, configured == fallback
            ? $"Serwer Pilota nie działa: port {configured} jest zajęty."
            : $"Serwer Pilota nie działa: porty {configured} i {fallback} są zajęte.");
    }
}
