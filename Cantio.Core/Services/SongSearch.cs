using Cantio.Models;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Text;

namespace Cantio.Services;

/// <summary>
/// Wyszukiwanie pieśni po tytule i/lub numerze ze śpiewnika.
/// Logika wydzielona z <see cref="DatabaseService"/>, żeby dała się testować
/// na dowolnym <see cref="IQueryable{Song}"/> (także na kopii bazy).
/// </summary>
public static class SongSearch
{
    public const int Limit = 100;

    private static readonly StringComparer PlComparer =
        StringComparer.Create(new CultureInfo("pl-PL"), ignoreCase: true);

    /// <param name="NumberPrefix">Prefiks numeru (same cyfry) albo null, gdy zapytanie nie ma członu liczbowego.</param>
    /// <param name="TitleWords">Słowa, które muszą wystąpić w tytule w gałęzi tytułowej.</param>
    /// <param name="ExtraWords">Słowa nieliczbowe — dokładane do gałęzi numerycznej.</param>
    /// <param name="NumberOnly">Zapytanie to same cyfry → szukamy wyłącznie po numerze.</param>
    public readonly record struct ParsedQuery(
        string? NumberPrefix,
        string[] TitleWords,
        string[] ExtraWords,
        bool NumberOnly)
    {
        public bool IsEmpty => NumberPrefix is null && TitleWords.Length == 0;
    }

    /// <summary>Rozpoznaje intencję zapytania: numer, tytuł albo mieszane.</summary>
    public static ParsedQuery Parse(string? query)
    {
        var sb = new StringBuilder();
        foreach (var c in query ?? string.Empty)
            if (char.IsLetterOrDigit(c) || c == ' ') sb.Append(c);

        var words = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return new ParsedQuery(null, [], [], false);

        // Pierwszy człon złożony z samych cyfr traktujemy jako numer.
        var numberPrefix = words.FirstOrDefault(w => w.All(char.IsDigit));
        // Wiodące zera nie zmieniają numeru („012" == „12"), ale „0" samo w sobie to nie numer.
        numberPrefix = numberPrefix?.TrimStart('0');
        if (string.IsNullOrEmpty(numberPrefix)) numberPrefix = null;

        var extra = words.Where(w => !w.All(char.IsDigit)).ToArray();
        var numberOnly = numberPrefix != null && extra.Length == 0;

        return new ParsedQuery(numberPrefix, words, extra, numberOnly);
    }

    /// <summary>
    /// Klucz do porównań tytułów: wielkie litery bez ogonków. SQLite <c>LIKE</c> zna wielkość liter
    /// tylko w ASCII, więc dopasowanie robimy po stronie klienta. „ł" nie rozkłada się w FormD — osobno.
    /// </summary>
    public static string Fold(string? s)
    {
        var d = (s ?? string.Empty).Replace('ł', 'l').Replace('Ł', 'L').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var c in d)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(char.ToUpperInvariant(c));
        return sb.ToString();
    }

    /// <summary>Każde słowo zapytania występuje w tytule (bez wielkości liter i ogonków).</summary>
    public static bool TitleHas(string? title, IEnumerable<string> words)
    {
        var t = Fold(title);
        return words.All(w => t.Contains(Fold(w), StringComparison.Ordinal));
    }

    // Do dopasowania wystarczą Id/Number/Title — pełne encje dociągamy tylko dla wyników.
    private static async Task<List<Song>> LoadLiteAsync(IQueryable<Song> songs, CancellationToken ct)
    {
        var rows = await songs.Select(s => new { s.Id, s.Number, s.Title }).ToListAsync(ct);
        return rows.Select(r => new Song { Id = r.Id, Number = r.Number, Title = r.Title }).ToList();
    }

    private static bool NumberHas(Song s, string prefix)
        => s.Number > 0 && s.Number.ToString(CultureInfo.InvariantCulture).StartsWith(prefix, StringComparison.Ordinal);

    private static async Task<List<Song>> HydrateAsync(
        IQueryable<Song> songs, List<Song> hits, CancellationToken ct)
    {
        if (hits.Count == 0) return hits;
        var ids = hits.Select(s => s.Id).ToList();
        var full = (await songs.Where(s => ids.Contains(s.Id)).ToListAsync(ct)).ToDictionary(s => s.Id);
        return ids.Where(full.ContainsKey).Select(i => full[i]).ToList();
    }

    /// <summary>
    /// Pole „tytuł" + pole „numer" (okno główne). Tytuł: wszystkie słowa, cyfry to zwykły tekst.
    /// Numer: prefiks (wiodące zera ignorowane, 0 = bez numeru → brak wyników). Oba pola = warunek łączny.
    /// </summary>
    public static async Task<List<Song>> SearchAsync(
        IQueryable<Song> songs, string? title, string? number, CancellationToken ct = default)
    {
        var words = Parse(title).TitleWords;
        var digits = new string((number ?? string.Empty).Where(char.IsDigit).ToArray());
        if (words.Length == 0 && digits.Length == 0) return [];
        var prefix = digits.TrimStart('0');
        if (digits.Length > 0 && prefix.Length == 0) return [];

        var lite = await LoadLiteAsync(songs, ct);
        var hits = lite.Where(s => (digits.Length == 0 || NumberHas(s, prefix)) && TitleHas(s.Title, words)).ToList();
        var parsed = new ParsedQuery(digits.Length > 0 ? prefix : null, words, words, false);
        var merged = digits.Length > 0 ? Merge(hits, [], parsed) : Merge([], hits, parsed);
        return await HydrateAsync(songs, merged, ct);
    }

    /// <summary>
    /// Jedno pole (pulpit organisty niewidomego). Same cyfry → dopasowanie po prefiksie numeru
    /// (dokładne trafienie pierwsze). Litery → dopasowanie po tytule (wszystkie słowa).
    /// Mieszane → suma obu dopasowań, bez duplikatów.
    /// </summary>
    public static async Task<List<Song>> SearchAsync(
        IQueryable<Song> songs, string? query, CancellationToken ct = default)
    {
        var parsed = Parse(query);
        if (parsed.IsEmpty) return [];

        var lite = await LoadLiteAsync(songs, ct);
        // Gałąź numeryczna: Number > 0 (0 = „bez numeru"), prefiks po tekstowej reprezentacji.
        var numberHits = parsed.NumberPrefix is { } prefix
            ? lite.Where(s => NumberHas(s, prefix) && TitleHas(s.Title, parsed.ExtraWords)).ToList()
            : [];
        // Gałąź tytułowa: pomijana, gdy zapytanie to same cyfry.
        var titleHits = parsed.NumberOnly
            ? []
            : lite.Where(s => TitleHas(s.Title, parsed.TitleWords)).ToList();

        return await HydrateAsync(songs, Merge(numberHits, titleHits, parsed), ct);
    }

    /// <summary>Scala i porządkuje wyniki obu gałęzi (czysta funkcja — testowalna bez bazy).</summary>
    public static List<Song> Merge(
        IEnumerable<Song> numberHits, IEnumerable<Song> titleHits, ParsedQuery parsed)
    {
        var exact = parsed.NumberPrefix != null &&
                    int.TryParse(parsed.NumberPrefix, out var n) ? n : (int?)null;

        var ordered = numberHits
            .OrderBy(s => s.Number == exact ? 0 : 1)
            .ThenBy(s => s.Number)
            .ThenBy(s => s.Title, PlComparer)
            .ToList();

        var seen = ordered.Select(s => s.Id).ToHashSet();
        ordered.AddRange(titleHits
            .Where(s => seen.Add(s.Id))
            .OrderBy(s => s.Title, PlComparer));

        return ordered.Count > Limit ? ordered.GetRange(0, Limit) : ordered;
    }
}
