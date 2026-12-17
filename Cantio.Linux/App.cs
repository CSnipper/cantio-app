using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Cantio.Services;

namespace Cantio.Linux;

/// <summary>Aplikacja bez XAML: tryb serwerowy = jedno okno projekcji; desktop = okno operatora + okno projekcji. Start w <see cref="Startup"/>.</summary>
internal sealed class App : Application
{
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var canvas = new ProjectionCanvas();
            var window = new Window
            {
                Title = "Cantio",
                Background = Brushes.Black,
                Content = canvas,
            };
            if (Program.Windowed)
            {
                window.Width = 1280;
                window.Height = 720;
                window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
            else
            {
                window.WindowState = WindowState.FullScreen;
                window.WindowDecorations = WindowDecorations.None;
                window.Cursor = new Cursor(StandardCursorType.None);
            }

            Perf.Mark("Avalonia gotowa");
            Perf.Hook(window, "projekcja");
            if (AppMode.Current == AppModeKind.Dual)
            {
                StartDesktop(desktop, window, canvas);
                base.OnFrameworkInitializationCompleted();
                return;
            }

            // Zamykanie: Ctrl+Q zawsze; Esc tylko w oknie próbnym albo gdy nie ma projekcji (komunikat błędu).
            // Pojedynczy Esc w pełnym ekranie nic nie robi, żeby przypadkowe naciśnięcie nie zgasiło projekcji.
            // Ekran błędu (Startup.Failed, nie samo !Running - to też zwykły rozruch/migracja): Esc = "stop" (kod 10), bo kod 0 kazałby pętli cantio-run.sh uruchamiać program w kółko z tym samym błędem.
            window.KeyDown += (_, e) =>
            {
                bool quit = e.Key == Key.Q && e.KeyModifiers.HasFlag(KeyModifiers.Control);
                bool esc = e.Key == Key.Escape && (Program.Windowed || !Startup.Running);
                if (quit || (esc && Startup.Failed)) desktop.Shutdown(Startup.StopExitCode); // kod 10 = "stop": pętla cantio-run.sh kończy pracę
                else if (esc) window.Close();
            };

            desktop.MainWindow = window;
            window.Opened += async (_, _) => await Startup.RunAsync(window, canvas);
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Tryb desktop (D2): motyw Fluent tylko tu; operator = okno główne (zamknięcie = koniec programu), projekcja osobnym oknem.</summary>
    private void StartDesktop(IClassicDesktopStyleApplicationLifetime desktop, Window projection, ProjectionCanvas canvas)
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
        Resources["SystemAccentColor"] = Color.Parse("#c9a84c");

        var op = new OperatorWindow { Exit = code => desktop.Shutdown(code) };
        Perf.Hook(op, "operator");
        desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
        desktop.MainWindow = op;
        projection.ShowActivated = false;
        // Projekcji nie zamyka użytkownik (Alt+F4 na niej); zamyka ją tylko koniec programu.
        projection.Closing += (_, e) => { if (e.CloseReason == WindowCloseReason.WindowClosing && !e.IsProgrammatic) e.Cancel = true; };
        projection.KeyDown += (_, e) => op.HandleProjectionKey(e);
        // X na operatorze: kod 0 (pętla cantio-run.sh podniesie program po 2 s); przy błędzie startu kod 10, żeby nie było pętli restartów z tym samym błędem.
        op.Closing += (_, e) =>
        {
            if (Startup.Failed && e.CloseReason == WindowCloseReason.WindowClosing) { e.Cancel = true; desktop.Shutdown(Startup.StopExitCode); }
        };
        op.Opened += async (_, _) =>
        {
            var all = op.Screens.All;
            // Jeden ekran: okno projekcji w ogóle nie jest pokazywane (sesja i Pilot działają, podgląd w operatorze pokazuje obraz).
            // 5a: przybycie ekranu = restart programu.
            bool showProjection = !AppModeRules.ShouldMinimizeProjection(AppMode.Current, all.Count);
            if (showProjection && all.Count > 1)
            {
                projection.WindowStartupLocation = WindowStartupLocation.Manual;
                projection.Position = (all.FirstOrDefault(s => !s.IsPrimary) ?? all[0]).WorkingArea.Position; // dokładny ekran wybierze Startup z projection_screen
            }
            if (showProjection) projection.Show();
            op.Activate();
            await Startup.RunAsync(projection, canvas, op);
        };
    }
}
