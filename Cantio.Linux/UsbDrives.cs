using System.Diagnostics;
using Cantio.Helpers;
using Cantio.Services;

namespace Cantio.Linux;

/// <summary>Pendrive: partycja, nazwa dla człowieka i miejsce zamontowania.</summary>
internal sealed record UsbDrive(string Device, string Name, string MountPoint);

/// <summary><c>Drives</c> null = błąd lsblk; <c>Denied</c> = pendrive jest, ale system nie dał prawa go otworzyć.</summary>
internal sealed record UsbScan(List<UsbDrive>? Drives, bool Denied)
{
    /// <summary>Dlaczego nie ma czego wybrać; null = są pendrive'y.</summary>
    public string? Problem =>
        Drives == null ? "Nie udało się sprawdzić pendrive'ów."
        : Drives.Count > 0 ? null
        : Denied ? "Pendrive jest włożony, ale system nie pozwala programowi go otworzyć. Uruchom ponownie komputer."
        : "Nie widzę pendrive'a. Włóż go (FAT32 albo exFAT).";
}

/// <summary>
/// Pendrive'y przez <c>lsblk</c> i <c>udisksctl</c>: skan aktualizacji (<see cref="UsbUpdater"/>) i wybór pliku
/// (<see cref="FilePicker"/>). Wszystko blokuje wątek wołający, więc nigdy z wątku UI.
/// </summary>
internal static class UsbDrives
{
    /// <summary>Jedno montowanie naraz. Pod blokadą nie wolno wchodzić na wątek UI (<c>Dispatcher.Invoke</c>).</summary>
    public static readonly object Gate = new();

    private static readonly HashSet<string> Logged = [];

    /// <returns>null = błąd lsblk (to nie to samo co brak pendrive'ów).</returns>
    public static List<(string Device, string? MountPoint)>? Partitions()
        => Run(5, "lsblk", "-J", "-l", "-o", "PATH,RM,HOTPLUG,FSTYPE,MOUNTPOINT") is { } json ? UpdateMarkers.RemovablePartitions(json) : null;

    public static bool MountReadOnly(string device) => MountReadOnly(device, out _);

    private static bool MountReadOnly(string device, out bool denied)
    {
        bool ok = Run(20, out var error, "udisksctl", "mount", "-b", device, "-o", "ro", "--no-user-interaction") != null;
        denied = IsDenied(error);
        return ok;
    }

    /// <summary>Odmowa polkit (NotAuthorized, NotAuthorizedCanObtain…), np. program uruchomiony zdalnie, poza sesją ekranu.</summary>
    public static bool IsDenied(string error) => error.Contains("UDisks2.Error.NotAuthorized", StringComparison.Ordinal);

    public static void Unmount(string device)
    {
        lock (Gate) Run(20, "udisksctl", "unmount", "-b", device, "--no-user-interaction");
    }

    /// <summary>Pendrive'y do wyboru pliku; niezamontowane montuje tylko do odczytu.</summary>
    public static UsbScan Mounted()
    {
        lock (Gate)
        {
            var parts = Partitions();
            if (parts == null) return new(null, false);
            bool mounted = false, anyDenied = false;
            foreach (var (device, mountPoint) in parts)
            {
                if (mountPoint != null) continue;
                mounted |= MountReadOnly(device, out var denied);
                anyDenied |= denied;
            }
            if (mounted) parts = Partitions() ?? parts;
            var names = parts.Count > 0 ? Run(5, "lsblk", "-J", "-l", "-o", "PATH,LABEL,SIZE") : null;
            return new(parts.Where(p => p.MountPoint != null)
                .Select(p => new UsbDrive(p.Device, PickList.DriveName(names, p.Device), p.MountPoint!))
                .ToList(), anyDenied);
        }
    }

    /// <summary>Czynności dla <see cref="UsbCopy"/> na jednym nośniku; całe kopiowanie pod <see cref="Gate"/>.</summary>
    public static UsbIo CopyIo(string device)
    {
        string? MountPoint() => Partitions()?.FirstOrDefault(p => p.Device == device).MountPoint;
        return new UsbIo(
            State: () =>
            {
                var parts = Partitions();
                if (parts == null || !parts.Any(p => p.Device == device)) return new(false, null, false);
                var mountPoint = parts.First(p => p.Device == device).MountPoint;
                // Sami montujemy tylko do odczytu, więc "rw" to czyjeś otwarcie - nie ruszamy. Brak odpowiedzi = też nie.
                var options = mountPoint == null ? null : Run(5, "findmnt", "-n", "-o", "OPTIONS", "-M", mountPoint);
                return new(true, mountPoint, options?.Trim().Split(',').Contains("ro") == true);
            },
            Unmount: () => Run(60, "udisksctl", "unmount", "-b", device, "--no-user-interaction") != null,   // opróżnianie bufora bywa długie
            Mount: readOnly => Run(20, "udisksctl", "mount", "-b", device, "-o", readOnly ? "ro" : "rw", "--no-user-interaction") != null
                ? MountPoint() : null);
    }

    public static ProcessStartInfo Command(string file, params string[] args)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        return info;
    }

    /// <summary>Wyjście polecenia albo null (brak narzędzia, błąd, przekroczony czas) — każdy powód logowany raz.</summary>
    private static string? Run(int seconds, string file, params string[] args) => Run(seconds, out _, file, args);

    private static string? Run(int seconds, out string errorText, string file, params string[] args)
    {
        errorText = "";
        var name = $"{file} {string.Join(' ', args)}";
        try
        {
            using var process = Process.Start(Command(file, args))!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(seconds)))
            {
                process.Kill(entireProcessTree: true);
                LogOnce($"{name}: brak odpowiedzi przez {seconds} s.");
                return null;
            }
            if (process.ExitCode == 0) return output.GetAwaiter().GetResult();
            errorText = error.GetAwaiter().GetResult().Trim();
            LogOnce($"{name}: kod {process.ExitCode} {errorText}");
        }
        catch (Exception ex) { LogOnce($"{name}: {ex.Message}"); }
        return null;
    }

    public static void LogOnce(string message)
    {
        lock (Logged) if (!Logged.Add(message)) return;
        AppLog.Write("Aktualizacja", message);
    }
}
