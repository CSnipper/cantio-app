using Avalonia;
using Cantio.Services;

namespace Cantio.Linux;

internal static class Program
{
    /// <summary>--okno: zwykłe okno 1280x720 z ramką (próby); domyślnie pełny ekran bez ramki i kursora.</summary>
    public static bool Windowed { get; private set; }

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
        // Baza pisana przez WPF zawiera liczby w kulturze Windowsa (np. line_height "1,3"); parser Core używa kultury
        // bieżącej, a na Linuxie bywa ona niezmienna ("1,3" = 13). Ustawiamy polski zapis liczb niezależnie od systemu.
        var culture = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NumberDecimalSeparator = ",";
        culture.NumberFormat.NumberGroupSeparator = " ";
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture;
        System.Globalization.CultureInfo.CurrentCulture = culture;

        // Zawsze jawna ścieżka: CantioDbContext bez niej robi CreateDirectory i podałby SQLite do utworzenia pliku.
        CantioDbContext.DbPathOverride = Path.GetFullPath(db ?? Helpers.AppPaths.DbPath);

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
