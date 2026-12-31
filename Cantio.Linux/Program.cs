using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Cantio.Services;

namespace Cantio.Linux;

internal static class Program
{
    /// <summary>--okno: zwykłe okno 1280x720 z ramką (próby); domyślnie pełny ekran bez ramki i kursora.</summary>
    public static bool Windowed { get; private set; }

    /// <summary>--db wskazuje plik w katalogu o nazwie "pomiar": jedyne miejsce, w którym CANTIO_PERF=auto rusza zestaw i zdarzenia sesji.</summary>
    public static bool MeasurementCopy { get; private set; }

    private static FileStream? _lock; // trzymany do końca procesu (blokada cantio.lock)

    /// <summary>Motyw okna operatora (klucz ui_theme: obsidian|sage|monochrome); ustawiany w Main tylko w trybie desktop.</summary>
    public static string UiTheme { get; private set; } = "Obsidian";

    private static readonly string[] Themes = ["Obsidian", "Sage", "Monochrome"];

    /// <summary>Nazwa pliku motywu dla wartości z bazy; brak/nieznana = Obsidian (dokładne dopasowanie małych liter jak ThemeManager w WPF).</summary>
    internal static string ResolveTheme(string? value)
        => Themes.FirstOrDefault(t => t.ToLowerInvariant() == value) ?? "Obsidian";

    /// <summary>Surowy odczyt klucza app_mode (tylko do odczytu, bez puli): nie tworzy bazy ani nie dotyka migracji; błąd/brak = null.</summary>
    private static string? ReadAppModeSetting(string dbPath) => ReadSetting(dbPath, AppMode.SettingKey);

    private static string? ReadSetting(string dbPath, string key)
    {
        try
        {
            if (!File.Exists(dbPath) || new FileInfo(dbPath).Length == 0) return null;
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = dbPath, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT \"Value\" FROM \"Settings\" WHERE \"Key\" = $k LIMIT 1";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as string;
        }
        catch (Exception ex)
        {
            AppLog.Write("Linux", $"Odczyt {key} z bazy nie powiódł się ({ex.Message}).");
            return null;
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        Perf.Mark("Main");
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
        // Próby na kopii (--db): logi, obrazki i folder wymiany obok niej, nie w prawdziwym profilu.
        if (db != null) Helpers.AppPaths.RootOverride = Path.GetDirectoryName(CantioDbContext.DbPathOverride);
        MeasurementCopy = db != null && Path.GetFileName(Path.GetDirectoryName(CantioDbContext.DbPathOverride)) == "pomiar";

        // D11: blokada PRZED serwerem, kopią i bazą; druga kopia kończy się kodem 11. Uchwyt żyje do końca procesu.
        var (held, handle) = InstanceLock.TryAcquire(Path.GetDirectoryName(CantioDbContext.DbPathOverride) ?? ".");
        if (!held)
        {
            AppLog.Write("Linux", $"Program już działa (blokada {InstanceLock.FileName}) - wyjście kodem {InstanceLock.AlreadyRunningExitCode}.");
            Console.Error.WriteLine("Cantio już działa na tej bazie.");
            return InstanceLock.AlreadyRunningExitCode;
        }
        _lock = handle;

        var dbPath = CantioDbContext.DbPathOverride;
        // Baza startowa z paczki (jak Windows App.xaml.cs): tylko gdy bazy nie ma; także przy --db. Przed odczytem trybu, bo tryb jest w bazie.
        try
        {
            if (SeedDatabase.EnsureCopied(dbPath, Path.Combine(AppContext.BaseDirectory, "cantio.db")) == SeedResult.Copied)
                AppLog.Write("Linux", "Brak bazy - skopiowano bazę startową z paczki programu.");
        }
        catch (Exception ex) { AppLog.Write("Linux", $"Kopiowanie bazy startowej nie powiodło się: {ex.Message}"); }

        // Tryb tylko z initial_mode.cfg (install.sh): "dual" = desktop, brak/inne = serwer. app_mode z bazy pomijamy (log pomaga w diagnozie). Przed Avalonią, bo od trybu zależą okna i motyw.
        var mode = AppMode.ParseLinux(AppMode.ReadConfigFile(Path.GetDirectoryName(dbPath) ?? "."));
        AppMode.Initialize(mode);
        var dbMode = ReadAppModeSetting(dbPath);
        AppLog.Write("Linux", dbMode is null
            ? $"Tryb pracy: {AppMode.ToSettingValue(mode)} (z {AppMode.ConfigFileName})"
            : $"app_mode w bazie = {dbMode} - na Linuxie pomijany, tryb z {AppMode.ConfigFileName}: {AppMode.ToSettingValue(mode)}");
        // Motyw tylko dla desktopu; serwer nie czyta ui_theme ani nie ładuje stylów. Błąd odczytu = Obsidian (ReadSetting loguje).
        if (mode == AppModeKind.Dual)
        {
            var themeValue = ReadSetting(dbPath, "ui_theme");
            UiTheme = ResolveTheme(themeValue);
            AppLog.Write("Linux", $"Motyw okna operatora: {UiTheme} (ui_theme w bazie: {themeValue ?? "brak"})");
        }

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Write("Linux", $"WYJĄTEK KRYTYCZNY (terminating={e.IsTerminating}): {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLog.Write("Linux", $"NIEOBSŁUŻONY WYJĄTEK (Task): {e.Exception}");
            e.SetObserved();
        };

        var builder = AppBuilder.Configure<App>().UsePlatformDetect();
        // Diagnostyka (etap 5b): CANTIO_RENDER=glx|egl|software wymusza tryb rysowania X11 (z Software jako awaryjnym); brak zmiennej = domyślny dobór Avalonii.
        var render = Environment.GetEnvironmentVariable("CANTIO_RENDER");
        if (!string.IsNullOrEmpty(render))
        {
            X11RenderingMode? first = render.ToLowerInvariant() switch
            { "glx" => X11RenderingMode.Glx, "egl" => X11RenderingMode.Egl, "software" => X11RenderingMode.Software, _ => null };
            if (first is null) AppLog.Write("Linux", $"CANTIO_RENDER={render}: nieznana wartość (glx|egl|software) - tryb domyślny.");
            else
            {
                AppLog.Write("Linux", $"CANTIO_RENDER={render}: tryb rysowania X11 {first}" + (first == X11RenderingMode.Software ? "" : " z awaryjnym Software"));
                builder = builder.With(new X11PlatformOptions
                { RenderingMode = first == X11RenderingMode.Software ? [X11RenderingMode.Software] : [first.Value, X11RenderingMode.Software] });
            }
        }
        // SIGTERM (aktualizacja przez sieć, pkill) = zwykłe zamknięcie kodem 0, które pętla cantio-run.sh podnosi po 2 s.
        // Bez tego od 5a program kończył się kodem 10 ("stop") i pętla wygasała po aktualizacji. Przy wyłączaniu systemu TERM dostaje też pętla i sama kończy pracę.
        // Przed gotową Avalonią sygnał idzie domyślną drogą .NET.
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
        {
            if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
            ctx.Cancel = true;
            Dispatcher.UIThread.Post(() => desktop.Shutdown(0));
        });
        var code = builder.StartWithClassicDesktopLifetime(args);
        Startup.WaitForMaintenance();
        return code;
    }
}
