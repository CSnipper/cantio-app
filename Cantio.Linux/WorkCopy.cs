using System.IO;

namespace Cantio.Linux;

/// <summary>Odmowa z gotowym komunikatem dla operatora (bez danych parafii).</summary>
internal sealed class RefusedException(string message) : Exception(message);

/// <summary>
/// Kopia robocza pliku do przywrócenia albo importu ZIP: pendrive może w każdej chwili zniknąć albo zostać
/// podmieniony, więc kontrolujemy i wczytujemy to, co już leży w danych programu.
/// </summary>
internal static class WorkCopy
{
    public static long MaxBytes { get; set; } = 2L << 30;

    public static string Folder => Path.Combine(Cantio.Helpers.AppPaths.Root, "robocze");

    /// <returns>Ścieżka kopii.</returns>
    /// <exception cref="RefusedException"/>
    public static string Create(string source)
    {
        var info = new FileInfo(source);
        // Dziennik obok bazy skopiowanej ręcznie z działającego Cantio: są w nim ostatnie zmiany (SQLite dołączy je przy kontroli kopii).
        var parts = new[] { "", "-wal", "-journal" }.Where(s => s.Length == 0 || File.Exists(source + s)).ToList();
        if (parts.Any(s => new FileInfo(source + s).LinkTarget != null)) throw new RefusedException("To jest dowiązanie, nie plik. Wybierz właściwy plik.");
        long size = parts.Sum(s => new FileInfo(source + s).Length);
        if (size > MaxBytes) throw new RefusedException("Plik jest za duży.");
        var folder = Path.Combine(Folder, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        // Kopia robocza, plik oczekujący na start i kopia obecnej bazy muszą się zmieścić.
        long needed = 2 * size + new FileInfo(Cantio.Helpers.AppPaths.DbPath).Length + (100L << 20);
        if (new DriveInfo(folder).AvailableFreeSpace < needed) throw new RefusedException("Za mało miejsca na dysku komputera.");

        var target = Path.Combine(folder, info.Name);
        try
        {
            var buffer = new byte[1 << 16];
            foreach (var part in parts)
            {
                using var input = File.OpenRead(source + part);
                using var output = new FileStream(target + part, FileMode.CreateNew);
                int read;
                while ((read = input.Read(buffer)) > 0)
                {
                    if (output.Length + read > MaxBytes) throw new RefusedException("Plik jest za duży.");   // podmieniony w trakcie
                    output.Write(buffer, 0, read);
                }
            }
        }
        catch { Clean(); throw; }
        return target;
    }

    /// <summary>Po operacji, po rezygnacji i przy starcie programu.</summary>
    public static void Clean()
    {
        try { if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true); }
        catch (Exception ex) { Cantio.Services.AppLog.Write("Linux", $"Sprzątanie kopii roboczej: {ex.GetType().Name}"); }
    }
}
