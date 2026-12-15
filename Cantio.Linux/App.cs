using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Media;

namespace Cantio.Linux;

/// <summary>Aplikacja bez XAML: jedno okno projekcji, start w <see cref="Startup"/>.</summary>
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

            // Zamykanie: Ctrl+Q zawsze; Esc tylko w oknie próbnym albo gdy nie ma projekcji (komunikat błędu).
            // Pojedynczy Esc w pełnym ekranie nic nie robi, żeby przypadkowe naciśnięcie nie zgasiło projekcji.
            window.KeyDown += (_, e) =>
            {
                bool quit = e.Key == Key.Q && e.KeyModifiers.HasFlag(KeyModifiers.Control);
                bool esc = e.Key == Key.Escape && (Program.Windowed || !Startup.Running);
                if (quit) desktop.Shutdown(Startup.StopExitCode); // kod 10 = "stop": pętla cantio-run.sh kończy pracę
                else if (esc) window.Close();
            };

            desktop.MainWindow = window;
            window.Opened += async (_, _) => await Startup.RunAsync(window, canvas);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
