using System.Globalization;
using System.Text.Json;

namespace Cantio.Services;

/// <summary>Pozycja listy wyboru pliku. Rozmiar tylko dla plików.</summary>
public sealed record PickEntry(string Name, bool IsFolder, long Size, DateTime Modified);

/// <summary><c>Truncated</c> = pozycji jest więcej niż limit; <c>Unavailable</c> = katalogu nie da się odczytać (albo nie wolno).</summary>
public sealed record PickResult(IReadOnlyList<PickEntry> Entries, bool Truncated = false, bool Unavailable = false);

/// <summary>
/// Reguły listy wyboru pliku (pendrive, Pobrane, folder wymiany): tylko w głąb katalogu głównego, bez dowiązań
/// i pozycji ukrytych. Katalog główny daje program i jemu ufamy; wszystko poniżej sprawdzamy.
/// </summary>
public static class PickList
{
    public const int Limit = 500;
    public const int ScanLimit = 20_000;   // tyle pozycji katalogu czytamy najwyżej: ogromny katalog nie może zająć pamięci minipc

    private static bool IsHidden(string name) => name.StartsWith('.')
        || name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)
        || name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase);

    /// <summary>Pusta lista rozszerzeń = każdy plik.</summary>
    private static bool Matches(string name, IReadOnlyCollection<string> extensions)
        => extensions.Count == 0 || extensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Pełna ścieżka pozycji <paramref name="relative"/> ("" = katalog główny) albo null, gdy łamie reguły lub już jej nie ma.
    /// Wołane przed listowaniem i ponownie przed oddaniem wybranej ścieżki.
    /// </summary>
    public static string? Resolve(string root, string relative, bool folder, IReadOnlyCollection<string> extensions)
    {
        try
        {
            if (Path.IsPathRooted(relative)) return null;
            var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            var path = root;
            for (int i = 0; i < parts.Length; i++)
            {
                if (IsHidden(parts[i]) || Path.IsPathRooted(parts[i])) return null;   // ".", ".." też zaczynają się od kropki
                path = Path.Combine(path, parts[i]);
                bool isFile = !folder && i == parts.Length - 1;
                FileSystemInfo info = isFile ? new FileInfo(path) : new DirectoryInfo(path);
                if (!info.Exists || info.LinkTarget != null) return null;
                if (isFile && (!Matches(parts[i], extensions) || info is FileInfo { Length: 0 })) return null;
            }
            if (folder) return Directory.Exists(path) ? path : null;
            return parts.Length > 0 ? path : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>
    /// Foldery przed plikami, po polsku, bez wielkości liter. Plik o rozmiarze 0 pomijamy: nie ma czego wczytać, a tak samo
    /// wyglądają FIFO, gniazda i urządzenia, na których otwarcie by zawisło.
    /// </summary>
    public static PickResult List(string root, string relative, IReadOnlyCollection<string> extensions, int limit = Limit, int scanLimit = ScanLimit)
    {
        if (Resolve(root, relative, folder: true, extensions) is not { } folder) return new([], Unavailable: true);
        try
        {
            var found = new List<FileSystemInfo>();
            int seen = 0;
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            foreach (var info in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
            {
                if (++seen > scanLimit) break;
                try
                {
                    if (IsHidden(info.Name) || (info is FileInfo && !Matches(info.Name, extensions))) continue;
                    if (info.LinkTarget != null || info is FileInfo { Length: 0 }) continue;
                    found.Add(info);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            var polish = StringComparer.Create(CultureInfo.GetCultureInfo("pl-PL"), ignoreCase: true);
            var entries = new List<PickEntry>();
            foreach (var info in found.OrderBy(i => i is FileInfo).ThenBy(i => i.Name, polish).Take(limit))
            {
                try { entries.Add(new(info.Name, info is DirectoryInfo, info is FileInfo f ? f.Length : 0, info.LastWriteTime)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            return new(entries, Truncated: found.Count > limit || seen > scanLimit);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new([], Unavailable: true); }
    }

    /// <summary>Nazwa do pokazania: bez znaków sterujących i kierunku pisma, które udają inną nazwę albo rozszerzenie.</summary>
    public static string Display(string name) => string.Concat(name.Where(c =>
        char.GetUnicodeCategory(c) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)));

    /// <summary>Nazwa pendrive'a dla człowieka z <c>lsblk -J -l -o PATH,LABEL,SIZE</c>: etykieta, inaczej rozmiar.</summary>
    public static string DriveName(string? lsblkJson, string device)
    {
        try
        {
            using var doc = JsonDocument.Parse(lsblkJson ?? "");
            foreach (var d in doc.RootElement.GetProperty("blockdevices").EnumerateArray())
            {
                string? Text(string name) => d.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()?.Trim() : null;
                if (Text("path") != device) continue;
                if (Text("label") is { Length: > 0 } label) return label;
                if (Text("size") is { Length: > 0 } size) return size;
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
        return device;
    }
}
