using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Rendering;
using Cantio.Services;

namespace Cantio.Linux;

/// <summary>
/// Diagnostyka płynności (etap 5b, krok 0), domyślnie WYŁĄCZONA. CANTIO_PERF=1 (log [Perf]: kamienie milowe i klawisz→klatka),
/// CANTIO_PERF=auto (jak 1 + <see cref="PerfScenario"/>), CANTIO_FPS=1 (nakładki Avalonii na oknach). Bez zmiennych nic nie robi.
/// </summary>
internal static class Perf
{
    private static readonly string? Raw = Environment.GetEnvironmentVariable("CANTIO_PERF");
    public static bool On { get; } = Raw is "1" or "auto";
    public static bool Auto { get; } = Raw == "auto";
    public static bool Fps { get; } = Environment.GetEnvironmentVariable("CANTIO_FPS") == "1";

    private static readonly Stopwatch Sw = Stopwatch.StartNew();
    private static readonly double Offset = On ? StartOffset() : 0; // bez zmiennych żadnego Process.GetCurrentProcess()

    /// <summary>Odbiornik czasów klawisz→klatka (ustawia scenariusz auto, żeby policzyć medianę/max fazy).</summary>
    public static List<double>? KeySink;

    /// <summary>Ostatni zmierzony czas klawisz→klatka (ms), dla rozbicia kroku w scenariuszu auto.</summary>
    public static double LastKeyToFrame;

    /// <summary>Czasy części metod okna w scenariuszu auto (zbiera <see cref="PerfScenario"/> przy kroku); poza scenariuszem nic nie robi.</summary>
    public static readonly Dictionary<string, double> Parts = [];
    public static double Part(string name, double t0)
    {
        if (!Auto) return 0;
        double now = Ms;
        Parts[name] = Parts.GetValueOrDefault(name) + (now - t0);
        return now;
    }

    private static double StartOffset()
    {
        try { return Math.Max(0, (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds); }
        catch { return 0; }
    }

    /// <summary>Ms od startu procesu.</summary>
    public static double Ms => Offset + Sw.Elapsed.TotalMilliseconds;

    public static void Mark(string what)
    {
        if (On) AppLog.Write("Perf", $"{what}: {Ms:F0} ms od startu procesu");
    }

    /// <summary>Okno: znacznik Opened, pierwsza klatka (RequestAnimationFrame) i nakładka FPS.</summary>
    public static void Hook(Window w, string name)
    {
        if (!On && !Fps) return;
        w.Opened += (_, _) =>
        {
            Mark($"Opened ({name})");
            if (On) w.RequestAnimationFrame(_ => Mark($"pierwsza klatka ({name})"));
            if (Fps) w.RendererDiagnostics.DebugOverlays = RendererDebugOverlays.Fps | RendererDebugOverlays.RenderTimeGraph | RendererDebugOverlays.LayoutTimeGraph;
        };
    }

    /// <summary>Czas od <paramref name="t0"/> (<see cref="Ms"/>) do następnej klatki okna; wołać PO wykonaniu akcji.</summary>
    public static void KeyToFrame(TopLevel top, string label, double t0)
    {
        top.RequestAnimationFrame(_ =>
        {
            var d = Ms - t0;
            LastKeyToFrame = d;
            KeySink?.Add(d);
            if (Auto) return; // scenariusz loguje zbiorczo
            AppLog.Write("Perf", $"{label}->klatka {d:F1} ms");
        });
    }
}
