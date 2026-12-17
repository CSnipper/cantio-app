using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Cantio.Helpers;
using Cantio.Services;

namespace Cantio.Linux;

/// <summary>
/// CANTIO_PERF=auto: scenariusz pomiarowy na wątku UI przez <see cref="ProjectionSession"/> (jak klawisze okna, bez zdarzeń systemowych).
/// Czas klatki = odstęp między kolejnymi wywołaniami <c>RequestAnimationFrame</c> (łańcuch żądań trzyma pętlę renderowania w ruchu,
/// więc CPU w spoczynku jest wyższe niż bez pomiaru). Na końcu program kończy się kodem „stop” (10).
/// </summary>
internal static class PerfScenario
{
    private sealed class Sampler(TopLevel top, Action<int>? onFrame = null)
    {
        public readonly List<double> Deltas = [];
        private TimeSpan? _last;
        private bool _run = true;
        private int _n;

        public Sampler Start() { Next(); return this; }
        public void Stop() => _run = false;

        private void Next() => top.RequestAnimationFrame(ts =>
        {
            if (_last is TimeSpan l) Deltas.Add((ts - l).TotalMilliseconds);
            _last = ts;
            onFrame?.Invoke(_n++);
            if (_run) Next();
        });
    }

    public static double Median(List<double> v)
    {
        if (v.Count == 0) return 0;
        var s = v.OrderBy(x => x).ToList();
        return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
    }

    public static async Task RunAsync(OperatorWindow op, ProjectionSession s, DatabaseService db)
    {
        try
        {
            AppLog.Write("Perf", "Scenariusz auto: start");
            await PrepareAsync(op, s, db);

            await Phase(op, "spoczynek 60 s", async _ => await Task.Delay(TimeSpan.FromSeconds(60)));

            var sv = op.SongsBox.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            double max = sv == null ? 0 : sv.Extent.Height - sv.Viewport.Height;
            AppLog.Write("Perf", $"Lista pieśni: {op.SongList.Count} pozycji, przewijalne {max:F0} px" + (max < 1 ? " (LISTA SIĘ NIE PRZEWIJA - faza bez ruchu)" : ""));
            var sw = Stopwatch.StartNew();
            await Phase(op, "przewijanie listy 30 s", async onFrame =>
            {
                onFrame.Set(_ =>
                {
                    if (sv == null || max < 1) return;
                    double x = sw.Elapsed.TotalSeconds * 600 % (2 * max); // 600 px/s tam i z powrotem
                    sv.Offset = new Vector(0, x <= max ? x : 2 * max - x);
                });
                await Task.Delay(TimeSpan.FromSeconds(30));
            });
            sv?.Offset = default;

            s.ShowSetlistItem(0);
            await Phase(op, "20 x następny slajd", async _ => await Repeat(op, 20, () => s.NextSlide()));
            await Phase(op, "20 x następna pozycja zestawu", async _ =>
                await Repeat(op, 20, () => s.ShowSetlistItem((s.ActiveSetlistIndex + 1) % Math.Max(1, s.SetlistItems.Count))));
            AppLog.Write("Perf", "Scenariusz auto: koniec");
        }
        catch (Exception ex) { AppLog.Write("Perf", $"Scenariusz auto: BŁĄD {ex}"); }
        op.Exit(Startup.StopExitCode);
    }

    /// <summary>Zestaw testowy: min. 3 pozycje (dokłada pierwsze pieśni z największej kategorii) i jeden obrazek, jeśli jest plik w magazynie.</summary>
    private static async Task PrepareAsync(OperatorWindow op, ProjectionSession s, DatabaseService db)
    {
        await op.PickLargestCategoryAsync();
        foreach (var song in op.SongList.ToList())
        {
            if (s.SetlistItems.Count >= 3) break;
            var full = await db.GetSongWithVersesAsync(song.Id);
            if (full != null && full.Verses.Count > 0) s.AddSong(full);
        }
        string? img = Directory.Exists(AppPaths.ImagesFolder) ? Directory.EnumerateFiles(AppPaths.ImagesFolder).FirstOrDefault() : null;
        if (img != null) s.AddImage(img, insertAfterSelected: false); else AppLog.Write("Perf", "Zestaw testowy: bez obrazka (brak plików w magazynie obrazków)");
        s.ShowSetlistItem(0);
        AppLog.Write("Perf", $"Zestaw testowy: {s.SetlistItems.Count} pozycji, {s.Slides.Count} slajdów pierwszej");
    }

    /// <summary>Wywołuje akcję n razy co 1 s i dla każdej mierzy czas do następnej klatki.</summary>
    private static async Task Repeat(OperatorWindow op, int n, Action action)
    {
        for (int i = 0; i < n; i++)
        {
            double t0 = Perf.Ms;
            action();
            Perf.KeyToFrame(op, "", t0);
            await Task.Delay(1000);
        }
    }

    private sealed class FrameHook { public Action<int>? Fn; public void Set(Action<int> f) => Fn = f; }

    private static async Task Phase(OperatorWindow op, string name, Func<FrameHook, Task> body)
    {
        var hook = new FrameHook();
        var keys = Perf.KeySink = [];
        var sampler = new Sampler(op, n => hook.Fn?.Invoke(n)).Start();
        var sw = Stopwatch.StartNew();
        await body(hook);
        sampler.Stop();
        await Task.Delay(100); // ostatnie wywołania klatek
        Perf.KeySink = null;
        var p = Process.GetCurrentProcess();
        p.Refresh();
        string keyInfo = keys.Count > 0 ? $"; klawisz->klatka: n={keys.Count}, mediana {Median(keys):F1} ms, max {keys.Max():F1} ms" : "";
        AppLog.Write("Perf", $"Faza \"{name}\" ({sw.Elapsed.TotalSeconds:F0} s): klatek {sampler.Deltas.Count}, czas klatki mediana {Median(sampler.Deltas):F1} ms, max {(sampler.Deltas.Count > 0 ? sampler.Deltas.Max() : 0):F1} ms{keyInfo}; RSS {p.WorkingSet64 / 1048576.0:F0} MB");
    }
}
