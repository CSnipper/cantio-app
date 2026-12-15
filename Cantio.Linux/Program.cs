using Avalonia;
using Cantio.Services;

namespace Cantio.Linux;

internal static class Program
{
    /// <summary>--okno: zwykłe okno 1280x720 z ramką (próby); domyślnie pełny ekran bez ramki i kursora.</summary>
    public static bool Windowed { get; private set; }

    private static FileStream? _lock; // trzymany do końca procesu (blokada cantio.lock)

    [STAThread]
    public static int Main(string[] args)
    {
        string? db = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--okno") Windowed = true;
            else if (args[i] == "--db" && i + 1 < args.Length) db = args[++i];
            else
            {
                Console.Error.WriteLine("Użycie: Cantio.Linux [--db <plik bazy>] [--okno]");
                return 2;
            }
        }
        // Zawsze jawna ścieżka: CantioDbContext bez niej robi CreateDirectory i podałby SQLite do utworzenia pliku.
        CantioDbContext.DbPathOverride = Path.GetFullPath(db ?? Helpers.AppPaths.DbPath);

        // D11: blokada PRZED serwerem, kopią i bazą; druga kopia kończy się kodem 11. Uchwyt żyje do końca procesu.
        var (held, handle) = InstanceLock.TryAcquire(Path.GetDirectoryName(CantioDbContext.DbPathOverride) ?? ".");
        if (!held)
        {
            AppLog.Write("Linux", $"Program już działa (blokada {InstanceLock.FileName}) - wyjście kodem {InstanceLock.AlreadyRunningExitCode}.");
            Console.Error.WriteLine("Cantio już działa na tej bazie.");
            return InstanceLock.AlreadyRunningExitCode;
        }
        _lock = handle;

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Write("Linux", $"WYJĄTEK KRYTYCZNY (terminating={e.IsTerminating}): {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLog.Write("Linux", $"NIEOBSŁUŻONY WYJĄTEK (Task): {e.Exception}");
            e.SetObserved();
        };

        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args);
    }
}
