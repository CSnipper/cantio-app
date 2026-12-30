using System.IO;

namespace Cantio.Linux;

internal enum UsbCopyResult { Done, NoDrive, ForeignMount, NoSpace, UnmountFailed, MountFailed, WriteFailed, NotUnmounted, StillMounted, UpdateBusy, Busy }

/// <summary>Stan nośnika w chwili zapisu; <c>ReadOnly</c> = zamontowany tylko do odczytu, czyli przez nas.</summary>
internal sealed record UsbState(bool Present, string? MountPoint, bool ReadOnly);

/// <summary>
/// Czynności na nośniku. Montowanie daje <see cref="UsbDrives"/>; pliki to zwykły dysk, więc w testach
/// „punktem montowania” jest katalog, a udisksctl zastępują funkcje.
/// </summary>
internal sealed record UsbIo(Func<UsbState> State, Func<bool> Unmount, Func<bool, string?> Mount)
{
    public Func<string, long> Free { get; init; } = path => new DriveInfo(path).AvailableFreeSpace;
    public Action<string, string> Write { get; init; } = UsbCopy.WriteDurable;
    public Action<string, string> Rename { get; init; } = (from, to) => File.Move(from, to, overwrite: false);
}

/// <summary>Kopia pliku na pendrive (plan 5c D6). Wołać pod <c>UsbDrives.Gate</c>, poza wątkiem UI.</summary>
internal static class UsbCopy
{
    /// <summary>
    /// Całe kopiowanie z okna (wołać z wątku UI): nie w trakcie aktualizacji ani innej operacji na bazie, praca poza wątkiem UI,
    /// pod blokadą nośników. <paramref name="beginWrite"/> i <paramref name="hold"/> dają null, gdy zajęte.
    /// </summary>
    public static async Task<(UsbCopyResult Result, string? Name)> RunGuardedAsync(
        Func<Action?> beginWrite, Func<IDisposable?> hold, UsbIo io, string source)
    {
        var release = beginWrite();
        if (release == null) return (UsbCopyResult.UpdateBusy, null);
        try
        {
            // Blokada bazy brana i zwalniana poza wątkiem UI: przy zamykaniu programu pętla okien już nie działa,
            // a Startup.WaitForMaintenance czeka na zwolnienie.
            return await Task.Run<(UsbCopyResult, string?)>(() =>
            {
                using var held = hold();
                if (held == null) return (UsbCopyResult.Busy, null);
                lock (UsbDrives.Gate) return Run(io, source);
            });
        }
        catch (Exception ex)
        {
            Cantio.Services.AppLog.Write("Linux", $"Zapis na pendrive: {ex.GetType().Name}");
            return (UsbCopyResult.WriteFailed, null);
        }
        finally { release(); }
    }

    /// <returns><c>Name</c> = nazwa na nośniku, gdy plik tam jest (<c>Done</c> albo <c>NotUnmounted</c>).</returns>
    public static (UsbCopyResult Result, string? Name) Run(UsbIo io, string source)
    {
        var state = io.State();
        if (!state.Present) return (UsbCopyResult.NoDrive, null);
        if (state.MountPoint != null && !state.ReadOnly) return (UsbCopyResult.ForeignMount, null);
        long needed = new FileInfo(source).Length + (1 << 20);
        if (state.MountPoint != null)
        {
            if (io.Free(state.MountPoint) < needed) return (UsbCopyResult.NoSpace, null);
            if (!io.Unmount()) return (UsbCopyResult.UnmountFailed, null);
        }

        var root = io.Mount(false);
        if (root == null)
        {
            io.Unmount();   // mógł się zamontować, a my nie poznaliśmy gdzie: nie zostawiamy go w trybie zapisu
            io.Mount(true);
            return (UsbCopyResult.MountFailed, null);
        }

        var result = UsbCopyResult.WriteFailed;
        string? name = null, part = null;
        try
        {
            if (io.Free(root) < needed) result = UsbCopyResult.NoSpace;
            else
            {
                part = Path.Combine(root, $".cantio-{Guid.NewGuid():N}.part");   // ukryty: lista plików go nie pokaże
                io.Write(source, part);
                var free = FreeName(root, Path.GetFileName(source));
                io.Rename(part, Path.Combine(root, free));
                (part, name, result) = (null, free, UsbCopyResult.Done);
            }
        }
        catch (Exception ex) { Cantio.Services.AppLog.Write("Linux", $"Zapis na pendrive: {ex.GetType().Name}"); }
        finally
        {
            if (part != null) try { File.Delete(part); } catch { }
        }

        // Udane odmontowanie = bufor opróżniony; dopiero wtedy wolno powiedzieć, że można wyjąć.
        if (!io.Unmount()) return (result == UsbCopyResult.Done ? UsbCopyResult.NotUnmounted : UsbCopyResult.StillMounted, name);
        io.Mount(true);
        return (result, name);
    }

    public static void WriteDurable(string source, string target)
    {
        using var input = File.OpenRead(source);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        output.Flush(true);
    }

    /// <summary>Nigdy nie nadpisujemy: „nazwa.db”, „nazwa (2).db”…</summary>
    private static string FreeName(string folder, string name)
    {
        var candidate = name;
        for (int n = 2; Path.Exists(Path.Combine(folder, candidate)); n++)
            candidate = $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}";
        return candidate;
    }

    /// <summary>Komunikat dla operatora; <paramref name="exchange"/> = folder wymiany, w którym kopia leży w każdym przypadku.</summary>
    public static string Message(UsbCopyResult result, string? name, string exchange) => result switch
    {
        UsbCopyResult.Done => $"Skopiowano na pendrive jako {name}. Można wyjąć pendrive.",
        UsbCopyResult.NotUnmounted => $"Kopia {name} jest zapisana, ale nie udało się odmontować pendrive'a. NIE wyjmuj go teraz: " +
                                      "zamknij Cantio, wyłącz komputer i dopiero wtedy wyjmij.",
        _ => result switch
        {
            UsbCopyResult.NoDrive => "Nie widzę już tego pendrive'a.",
            UsbCopyResult.UpdateBusy => "Trwa albo czeka aktualizacja, więc teraz nie zapisuję na pendrive.",
            UsbCopyResult.Busy => "Trwa inna operacja na bazie. Spróbuj za chwilę.",
            UsbCopyResult.ForeignMount => "Pendrive jest już otwarty do zapisu (przez inny program albo po nieudanym kopiowaniu). Zamknij go tam albo uruchom komputer ponownie.",
            UsbCopyResult.StillMounted => "Zapis na pendrive się nie udał i nie da się go odmontować. NIE wyjmuj go teraz: zamknij Cantio, wyłącz komputer i dopiero wtedy wyjmij.",
            UsbCopyResult.NoSpace => "Na pendrivie jest za mało miejsca.",
            UsbCopyResult.UnmountFailed => "Pendrive jest zajęty i nie da się go przełączyć do zapisu.",
            UsbCopyResult.MountFailed => "Nie udało się otworzyć pendrive'a do zapisu (może być chroniony przed zapisem).",
            _ => "Zapis na pendrive się nie udał.",
        } + $" Kopia nadal jest w folderze wymiany: {exchange}",
    };
}
