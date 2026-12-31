namespace Cantio.Linux;

/// <summary>Co z klawiszem robi zakładka inna niż WYŚWIETLANIE, zanim dojdzie do zwykłych reguł okna (etap 5c, D3).</summary>
internal enum TabKeyRoute { Normal, Swallow, LeaveText }

/// <summary>Czysta reguła bez Avalonii (testuje ją harness); wołana tylko, gdy nie ma otwartej nakładki.</summary>
internal static class OperatorKeys
{
    /// <summary>
    /// Tryb serwerowy: F2, potem Enter otwiera okno z ustawieniami. <paramref name="idle"/> = na ekranie widać komunikat z PIN-em
    /// (nic nie jest pokazywane, żaden telefon nie jest połączony). Każdy inny klawisz zamyka pytanie.
    /// </summary>
    public static (bool Asking, bool Yes) Server(bool idle, bool asking, string key) =>
        asking ? (false, idle && (key is "Enter" or "Return")) : (idle && key == "F2", false);

    /// <summary><paramref name="key"/> = nazwa z <c>Avalonia.Input.Key</c>.</summary>
    public static TabKeyRoute Route(bool displayTab, bool inText, string key, bool ctrl)
    {
        if (displayTab) return TabKeyRoute.Normal;
        // Enter w polu oddaje fokus oknu (zapis przy utracie fokusu); poza polem nic nie dodaje ani nie pokazuje
        if (key is "Enter" or "Return") return inText ? TabKeyRoute.LeaveText : TabKeyRoute.Swallow;
        if (ctrl && key == "S") return TabKeyRoute.Swallow;   // zapis zestawu i pytanie o nadpisanie tylko na WYŚWIETLANIU
        bool digit = key.Length > 0 && char.IsAsciiDigit(key[^1]) && (key[..^1] is "D" or "NumPad");
        return digit && !inText ? TabKeyRoute.Swallow : TabKeyRoute.Normal;   // cyfra bez widoku zwrotek nie przeskakuje
    }
}
