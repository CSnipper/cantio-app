using System.Globalization;
using Cantio.Models;

namespace Cantio.Services;

/// <summary>
/// Sortowanie list pieśni jak WPF (<c>DisplayViewModel.SortSongs</c>, reguła świadomie powielona).
/// SQLite sortuje binarnie (Ś/Ł/Ż za „Z"), więc sortujemy po stronie klienta polską kulturą.
/// </summary>
public static class SongSort
{
    private static readonly StringComparer PlComparer =
        StringComparer.Create(new CultureInfo("pl-PL"), ignoreCase: true);

    /// <param name="mode">"alpha" = po tytule; każda inna wartość = "number" (numerowane rosnąco, potem reszta alfabetycznie).</param>
    public static IEnumerable<Song> Apply(IEnumerable<Song> songs, string mode) =>
        mode == "alpha"
            ? songs.OrderBy(s => s.Title, PlComparer)
            : songs.OrderBy(s => s.Number == 0 ? 1 : 0)
                   .ThenBy(s => s.Number)
                   .ThenBy(s => s.Title, PlComparer);
}
