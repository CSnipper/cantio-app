using Cantio.Models;

namespace Cantio.Services;

/// <summary>
/// „Utwórz zestawy na rok liturgiczny" — zakłada z góry puste zestawy pod nazwami, których szuka
/// „Przypnij tydzień". Nazwy i dopasowanie do istniejących zestawów pochodzą z tego samego kodu
/// (<see cref="DiocesanCalendarService.PinSetlistName"/>, <see cref="PilotPinWeek.FindForDay"/>).
/// </summary>
public static class LiturgicalYearSetlists
{
    /// <summary>
    /// Ile lat naprzód zbierać nazwy. Jeden rok nie wystarczy: niedziele mają cykl A/B/C, święta stałe
    /// wypierają co roku inne dni, a skrajne tygodnie okresów zdarzają się tylko przy skrajnej Wielkanocy.
    /// </summary>
    public const int Years = 40;

    /// <param name="Name">nazwa zestawu</param>
    /// <param name="SeasonKey">klucz okresu, jak w „Przypnij tydzień"</param>
    public readonly record struct NewSetlist(string Name, string SeasonKey);

    /// <param name="Main">brakujące niedziele, uroczystości i święta</param>
    /// <param name="Weekdays">brakujące dni powszednie i wspomnienia obowiązkowe</param>
    public readonly record struct Plan(IReadOnlyList<NewSetlist> Main, IReadOnlyList<NewSetlist> Weekdays);

    /// <summary>Czego brakuje w bibliotece. Niczego nie zapisuje.</summary>
    public static async Task<Plan> PlanAsync(DatabaseService db, DateOnly from, string diocese)
    {
        var existing = await db.GetAllSetlistsAsync();
        return await Task.Run(() => Build(existing, from, diocese));
    }

    private static Plan Build(List<Setlist> existing, DateOnly from, string diocese)
    {
        var celebrations = DiocesanCalendarService.WithOwnSetlist(diocese);
        // Obchód stały ma jeden zestaw niezależnie od okresu, dzień temporalny — osobny w każdym okresie.
        var seen = new Dictionary<(string Name, string Season), (NewSetlist Setlist, bool Main)>();
        var end = from.AddYears(Years);
        for (var date = from; date < end; date = date.AddDays(1))
        {
            var day = LiturgicalCalendarService.GetDay(date);
            var pin = DiocesanCalendarService.PinSetlistName(date, day, diocese, ignoreOverride: true);
            var key = (pin.Name, pin.FromCelebration ? "" : day.Group);
            bool main = date.DayOfWeek == DayOfWeek.Sunday || day.Rank >= Ranga.Swieto
                        || pin.Celebration?.Ranga >= Ranga.Swieto;
            if (seen.TryGetValue(key, out var known))
            {
                if (main && !known.Main) seen[key] = known with { Main = true };
                continue;
            }
            // Istniejący zestaw też zapamiętujemy (pusta nazwa), żeby nie szukać go co roku od nowa.
            var found = PilotPinWeek.FindForDay(existing, pin, day.Group, celebrations);
            seen[key] = (found == null ? new NewSetlist(pin.Name, day.Group) : default, main);
        }

        var missing = seen.Values.Where(v => v.Setlist.Name != null).ToList();
        return new Plan(
            missing.Where(v => v.Main).Select(v => v.Setlist).ToList(),
            missing.Where(v => !v.Main).Select(v => v.Setlist).ToList());
    }

    /// <summary>Zakłada zestawy (puste, nieprzypięte) w jednej transakcji: wszystkie albo żaden.</summary>
    public static async Task CreateAsync(DatabaseService db, IReadOnlyCollection<NewSetlist> setlists)
    {
        var groups = new Dictionary<string, string>();
        foreach (var season in setlists.Select(s => s.SeasonKey).Distinct())
        {
            groups[season] = await db.ResolveGroupNameAsync(season);
            await db.EnsureGroupAsync(groups[season]);
        }
        await db.AddSetlistsAsync(setlists.Select(s =>
            new Setlist { Name = s.Name, Group = groups[s.SeasonKey], SeasonKey = s.SeasonKey }));
    }
}
