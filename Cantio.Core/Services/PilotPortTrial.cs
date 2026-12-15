using System.Globalization;

namespace Cantio.Services;

/// <summary>
/// Trwały ślad próby zmiany portu serwera Pilota (D3): uzbrojenie zapisuje w bazie poprzedni port, potwierdzenie
/// (albo cofnięcie) usuwa klucz, a start programu Z KLUCZEM = próba niepotwierdzona (proces padł lub został
/// zabity przed potwierdzeniem) → port wraca na poprzedni. Same decyzje, bez bazy i serwera.
/// </summary>
public static class PilotPortTrial
{
    public const string Key = "pilot_port_trial_prev";

    /// <summary>Port do przywrócenia przy starcie; null = nie było niepotwierdzonej próby (brak klucza albo wartość nie jest portem).</summary>
    public static int? RestoreOnStart(string? trialPrev) =>
        int.TryParse(trialPrev, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)
        && p is >= PilotSystemSettings.MinPilotPort and <= PilotSystemSettings.MaxPilotPort
            ? p
            : null;

    /// <summary>
    /// Co zrobić z kluczem po komendzie: wartość do zapisania (próba uzbrojona — poprzedni port z maszyny próby)
    /// albo null = klucz ma zniknąć (potwierdzono, cofnięto, wygasło).
    /// </summary>
    public static string? KeyValue(SystemSettingsTrial trial) =>
        trial.PreviousPort?.ToString(CultureInfo.InvariantCulture);
}
