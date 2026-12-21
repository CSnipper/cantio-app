using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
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
            ApplyOff(op);
            await PrepareAsync(op, s, db);
            WrapEvents(s);
            BenchSlides(s, db);
            await BenchBackgroundAsync(s, db);

            // Spoczynek bez Samplera: łańcuch RequestAnimationFrame zawyżałby CPU (klatek nie liczymy, tylko CPU i RSS).
            await Phase(op, "spoczynek 60 s", async _ => await IdleAsync(), sample: false);

            var sv = op.SongsBox.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            double max = sv == null ? 0 : sv.Extent.Height - sv.Viewport.Height;
            AppLog.Write("Perf", $"Lista pieśni: {op.SongList.Count} pozycji, przewijalne {max:F0} px" + (max < 1 ? " (LISTA SIĘ NIE PRZEWIJA - faza bez ruchu)" : ""));
            // Dwa razy: pierwsze przewijanie po starcie zawiera jednorazową kompilację gorącego kodu w tle (.NET tier-up, ~15 s na BRIX-ie),
            // drugie to stały koszt przewijania. Próg CPU dotyczy drugiego.
            foreach (var label in new[] { "przewijanie listy 30 s (1. po starcie)", "przewijanie listy 30 s (2. rozgrzane)" })
            {
                var sw = Stopwatch.StartNew();
                await Phase(op, label, async onFrame =>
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
                await Task.Delay(TimeSpan.FromSeconds(5)); // przerwa: kompilacja z 1. fazy nie wlicza się w 2.
            }

            s.ShowSetlistItem(0);
            await Phase(op, "20 x następny slajd", async _ => await Repeat(op, s, 20, () => s.NextSlide(), atEnd: true));
            await Phase(op, "20 x następna pozycja zestawu", async _ =>
                await Repeat(op, s, 20, () => s.ShowSetlistItem((s.ActiveSetlistIndex + 1) % Math.Max(1, s.SetlistItems.Count)), atEnd: false));
            int setId = s.LoadedSetlistId;
            if (setId != 0)
                await Phase(op, "3 x wczytanie zestawu", async _ =>
                {
                    for (int i = 0; i < 3; i++)
                    {
                        double t0 = Perf.Ms;
                        await s.LoadSetlistAsync(setId);
                        double act = Perf.Ms - t0;
                        Perf.KeyToFrame(op, "", t0);
                        await Task.Delay(1500);
                        AppLog.Write("Perf", $"  wczytanie {i + 1}: akcja {act:F0} ms, razem do klatki {Perf.LastKeyToFrame:F0} ms");
                    }
                });
            else AppLog.Write("Perf", "Wczytanie zestawu: zestaw testowy nie jest zapisany - pominięte");
            AppLog.Write("Perf", "Scenariusz auto: koniec");
        }
        catch (Exception ex) { AppLog.Write("Perf", $"Scenariusz auto: BŁĄD {ex}"); }
        op.Exit(Startup.StopExitCode);
    }

    /// <summary>Zestaw testowy: min. 3 pozycje (dokłada pierwsze pieśni z największej kategorii) i jeden obrazek, jeśli jest plik w magazynie.</summary>
    // shortcut: tymczasowe przełączniki do szukania kosztu rysowania (etap 5b), usunąć po decyzji o uproszczeniu.
    // CANTIO_PERF_OFF=ikony,tekst,podglad - ikony i tekst w wierszach PIEŚNI (tekst przez Opacity 0, żeby wysokość wierszy została), podgląd 16:9.
    private static void ApplyOff(OperatorWindow op)
    {
        var off = (Environment.GetEnvironmentVariable("CANTIO_PERF_OFF") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (off.Length == 0) return;
        static Selector Rows(Func<Selector, Selector> leaf) => leaf(((Selector?)null).OfType<ListBox>().Class("RowsSong").Descendant());
        foreach (var o in off)
        {
            switch (o)
            {
                case "ikony":
                    op.Styles.Add(new Style(x => Rows(p => p.OfType<Avalonia.Controls.Shapes.Path>()))
                        { Setters = { new Setter(Visual.IsVisibleProperty, false) } });
                    break;
                case "tekst":
                    op.Styles.Add(new Style(x => Rows(p => p.OfType<TextBlock>()))
                        { Setters = { new Setter(Visual.OpacityProperty, 0.0) } });
                    break;
                case "podglad":
                    op.FindControl<Control>("Preview")!.IsVisible = false;
                    break;
                default:
                    AppLog.Write("Perf", $"CANTIO_PERF_OFF: nieznane '{o}' (ikony|tekst|podglad)");
                    continue;
            }
            AppLog.Write("Perf", $"CANTIO_PERF_OFF: wyłączone {o}");
        }
    }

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
        var gs = Stopwatch.StartNew();
        for (int i = 0; i < 5; i++) db.GetSettings();
        AppLog.Write("Perf", $"db.GetSettings(): {gs.Elapsed.TotalMilliseconds / 5:F1} ms na wywołanie (średnio z 5)");
        AppLog.Write("Perf", $"Zestaw testowy: {s.SetlistItems.Count} pozycji, {s.Slides.Count} slajdów pierwszej");
    }

    /// <summary>Wywołuje akcję n razy co 1 s i dla każdej mierzy czas do następnej klatki.</summary>
    private static async Task Repeat(OperatorWindow op, ProjectionSession s, int n, Action action, bool atEnd)
    {
        int empty = 0;
        var steps = new List<string>();
        for (int i = 0; i < n; i++)
        {
            // koniec zestawu: powrót na początek poza pomiarem
            if (atEnd && s.ActiveSetlistIndex == s.SetlistItems.Count - 1 && s.CurrentSlideIndex >= s.Slides.Count - 1) s.ShowSetlistItem(0);
            var (slide, item) = (s.CurrentSlideIndex, s.ActiveSetlistIndex);
            int gc0 = GC.CollectionCount(0), gc2 = GC.CollectionCount(2), jit0 = (int)System.Runtime.JitInfo.GetCompiledMethodCount();
            HandlerMs.Clear();
            Perf.Parts.Clear();
            double t0 = Perf.Ms;
            action();
            double act = Perf.Ms - t0; // część synchroniczna: nasz kod + powiązania, przed układem i rysowaniem
            if ((s.CurrentSlideIndex, s.ActiveSetlistIndex) == (slide, item)) { empty++; steps.Add($"{i + 1}: pusty"); }
            else
            {
                Perf.KeyToFrame(op, "", t0);
                await Task.Delay(1000);
                // GC i JIT liczone do końca sekundy po kroku: obejmują też układ i klatkę
                steps.Add($"{i + 1}: akcja {act:F0} ms, klatka {(Perf.LastKeyToFrame - act):F0} ms, razem {Perf.LastKeyToFrame:F0} ms, "
                    + $"GC0 +{GC.CollectionCount(0) - gc0}, GC2 +{GC.CollectionCount(2) - gc2}, JIT +{System.Runtime.JitInfo.GetCompiledMethodCount() - jit0}"
                    + $" | sesja bez zdarzeń (budowa slajdów) {act - HandlerMs.Values.Sum():F0} ms"
                    + string.Concat(HandlerMs.OrderByDescending(kv => kv.Value).Select(kv => $", {kv.Key} {kv.Value:F0} ms"))
                    + " |" + string.Concat(Perf.Parts.Select(kv => $" {kv.Key} {kv.Value:F0} ms,")));
                continue;
            }
            await Task.Delay(1000);
        }
        AppLog.Write("Perf", $"Kroki puste (bez zmiany slajdu i pozycji, pominięte w statystyce): {empty} z {n}");
        foreach (var line in steps) AppLog.Write("Perf", "  krok " + line);
    }

    /// <summary>Spoczynek po starcie: CPU co 5 s, JIT i GC, oraz wątki, które najwięcej liczyły (z /proc/self/task) — co pracuje po pierwszej klatce.</summary>
    private static async Task IdleAsync()
    {
        var p = Process.GetCurrentProcess();
        var threads0 = ThreadTicks();
        var windows = new List<string>();
        for (int w = 0; w < 12; w++)
        {
            p.Refresh();
            var cpu0 = p.TotalProcessorTime;
            long jit0 = System.Runtime.JitInfo.GetCompiledMethodCount();
            var jitT0 = System.Runtime.JitInfo.GetCompilationTime();
            int gc0 = GC.CollectionCount(0), gc2 = GC.CollectionCount(2);
            var sw = Stopwatch.StartNew();
            await Task.Delay(5000);
            p.Refresh();
            windows.Add($"{w * 5,2}-{w * 5 + 5,2} s: CPU {(p.TotalProcessorTime - cpu0).TotalSeconds / sw.Elapsed.TotalSeconds * 100:F0}%, "
                + $"JIT +{System.Runtime.JitInfo.GetCompiledMethodCount() - jit0} metod ({(System.Runtime.JitInfo.GetCompilationTime() - jitT0).TotalMilliseconds:F0} ms), "
                + $"GC0 +{GC.CollectionCount(0) - gc0}, GC2 +{GC.CollectionCount(2) - gc2}");
            if (w == 2) LogThreads("wątki 0-15 s spoczynku", threads0, threads0 = ThreadTicks());
        }
        LogThreads("wątki 15-60 s spoczynku", threads0, ThreadTicks());
        foreach (var line in windows) AppLog.Write("Perf", "  spoczynek " + line);
    }

    // shortcut: tylko Linux (/proc) i tick = 10 ms (CLK_TCK 100, standard na x86-64); na Windows pusta lista
    private static Dictionary<string, (string Name, long Ticks)> ThreadTicks()
    {
        var r = new Dictionary<string, (string, long)>();
        if (!Directory.Exists("/proc/self/task")) return r;
        foreach (var dir in Directory.EnumerateDirectories("/proc/self/task"))
        {
            try
            {
                string stat = File.ReadAllText(Path.Combine(dir, "stat"));
                int close = stat.LastIndexOf(')');
                string name = stat[(stat.IndexOf('(') + 1)..close];
                var f = stat[(close + 2)..].Split(' '); // f[0] = pole 3 (stan); utime = pole 14, stime = pole 15
                r[Path.GetFileName(dir)] = (name, long.Parse(f[11]) + long.Parse(f[12]));
            }
            catch (IOException) { } // wątek zdążył się zakończyć
        }
        return r;
    }

    private static void LogThreads(string label, Dictionary<string, (string Name, long Ticks)> a, Dictionary<string, (string Name, long Ticks)> b)
    {
        var top = b.Select(kv => (kv.Value.Name, Ms: (kv.Value.Ticks - (a.TryGetValue(kv.Key, out var o) ? o.Ticks : 0)) * 10))
            .GroupBy(t => t.Name).Select(g => (Name: g.Key, Ms: g.Sum(t => t.Ms), N: g.Count()))
            .Where(t => t.Ms > 0).OrderByDescending(t => t.Ms).Take(6);
        AppLog.Write("Perf", $"  {label}: " + string.Join(", ", top.Select(t => $"{t.Name}{(t.N > 1 ? $" x{t.N}" : "")} {t.Ms} ms")));
    }

    private static readonly Dictionary<string, double> HandlerMs = [];

    /// <summary>Pomiar tekstu z licznikiem; <paramref name="cachedTypeface"/> = ta sama czcionka bez ponownego tworzenia FontFamily/Typeface.</summary>
    private sealed class BenchMeasurer(bool cachedTypeface) : ITextMeasurer
    {
        public int Calls; public double Ms;
        private readonly Dictionary<(string, bool), Avalonia.Media.Typeface> _tf = [];
        private Avalonia.Media.TextFormatting.TextLayout L(string text, SlideLayoutSettings st, double maxW, bool wrap)
        {
            if (!cachedTypeface) return AvaloniaTextMeasurer.Layout(text, st.FontFamily, st.FontBold, st.FontSize, st.LineHeightMultiplier, maxW, null, Avalonia.Media.TextAlignment.Left, wrap);
            if (!_tf.TryGetValue((st.FontFamily, st.FontBold), out var tf))
                _tf[(st.FontFamily, st.FontBold)] = tf = new Avalonia.Media.Typeface(LinuxFonts.Resolve(st.FontFamily), Avalonia.Media.FontStyle.Normal, st.FontBold ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.Normal);
            double lh = st.FontSize * st.LineHeightMultiplier;
            return new Avalonia.Media.TextFormatting.TextLayout(text, tf, st.FontSize, null, Avalonia.Media.TextAlignment.Left,
                wrap ? Avalonia.Media.TextWrapping.Wrap : Avalonia.Media.TextWrapping.NoWrap, maxWidth: maxW, lineHeight: lh >= 1 ? lh : double.NaN);
        }
        public double MeasureTextHeight(string text, SlideLayoutSettings st)
        { double t = Perf.Ms; Calls++; var h = L(SlideText.StripFormatTags(text), st, Math.Max(1, st.AvailableWidth), true).Height; Ms += Perf.Ms - t; return h; }
        public double MeasureLineWidth(string line, SlideLayoutSettings st)
        { double t = Perf.Ms; Calls++; var w = L(line, st, double.PositiveInfinity, false).Width; Ms += Perf.Ms - t; return w; }
    }

    /// <summary>Budowa slajdów pieśni z zestawu poza sesją: liczba pomiarów tekstu, ich czas, wariant z zapamiętaną czcionką i zgodność wyników.</summary>
    private static void BenchSlides(ProjectionSession s, DatabaseService db)
    {
        var display = db.GetSettings();
        var songs = s.SetlistItems.Where(i => i.Song != null).Select(i => i.Song!).Take(8).ToList();
        foreach (var round in new[] { 1, 2 })
            foreach (var cached in new[] { false, true })
            {
                var m = new BenchMeasurer(cached);
                int slides = 0; bool same = true;
                var sw = Stopwatch.StartNew();
                foreach (var song in songs)
                {
                    var r = SongSlideBuilder.Build(song, display, null, s.SlideWidth, s.SlideHeight, m).Slides;
                    slides += r.Count;
                    if (cached)
                    {
                        var a = SongSlideBuilder.Build(song, display, null, s.SlideWidth, s.SlideHeight, new AvaloniaTextMeasurer()).Slides;
                        same &= a.Count == r.Count && a.Zip(r).All(x => x.First.Text == x.Second.Text && x.First.FontSize == x.Second.FontSize);
                    }
                }
                double total = sw.Elapsed.TotalMilliseconds;
                AppLog.Write("Perf", $"Budowa slajdów, runda {round}, czcionka {(cached ? "zapamiętana" : "jak w programie")}: {songs.Count} pieśni, {slides} slajdów, "
                    + $"pomiarów tekstu {m.Calls} ({m.Calls / Math.Max(1, slides)} na slajd), czas pomiarów {m.Ms:F0} ms ({m.Ms / Math.Max(1, m.Calls):F2} ms/pomiar)"
                    + (cached ? $", wyniki identyczne z programem: {(same ? "tak" : "NIE")}" : $", razem {total:F0} ms"));
            }
    }

    /// <summary>
    /// Czy pomiar tekstu Avalonii działa poza wątkiem UI: 3 wątki w tle i wątek UI budują te same pieśnie naraz (5 rund),
    /// każdy wynik porównany z budową wzorcową na wątku UI (tekst i rozmiar czcionki co do bitu).
    /// </summary>
    private static async Task BenchBackgroundAsync(ProjectionSession s, DatabaseService db)
    {
        var display = db.GetSettings();
        var songs = s.SetlistItems.Where(i => i.Song != null).Select(i => i.Song!).Take(8).ToList();
        List<List<Slide>> BuildAll() => songs.Select(song =>
            SongSlideBuilder.Build(song, display, null, s.SlideWidth, s.SlideHeight, new AvaloniaTextMeasurer()).Slides).ToList();
        bool Same(List<List<Slide>> a, List<List<Slide>> b) => a.Count == b.Count && a.Zip(b).All(p =>
            p.First.Count == p.Second.Count && p.First.Zip(p.Second).All(x => x.First.Text == x.Second.Text && x.First.FontSize == x.Second.FontSize));

        var reference = BuildAll();
        int diff = 0, errors = 0, runs = 0;
        var bgMs = new List<double>();
        for (int round = 0; round < 5; round++)
        {
            var tasks = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                var r = BuildAll();
                return (r, sw.Elapsed.TotalMilliseconds);
            })).ToList();
            var ui = BuildAll(); // wątek UI liczy w tym samym czasie
            runs++; if (!Same(reference, ui)) diff++;
            foreach (var t in tasks)
            {
                try { var (r, ms) = await t; runs++; bgMs.Add(ms); if (!Same(reference, r)) diff++; }
                catch (Exception ex) { errors++; AppLog.Write("Perf", $"Budowa w tle: wyjątek {ex.GetType().Name}: {ex.Message}"); }
            }
        }
        AppLog.Write("Perf", $"Budowa w tle (3 wątki + UI naraz, 5 rund, {songs.Count} pieśni): budów {runs}, różnych od wzorca {diff}, wyjątków {errors}, "
            + $"czas budowy w tle mediana {Median(bgMs):F0} ms, max {(bgMs.Count > 0 ? bgMs.Max() : 0):F0} ms");
    }

    /// <summary>
    /// Podmienia delegaty zdarzeń sesji na wersję mierzącą każdego odbiorcę osobno (część synchroniczna; async void do pierwszego await).
    /// Tylko scenariusz auto: później dodany odbiorca dołącza się normalnie, a `-=` istniejącego już go nie odepnie — po scenariuszu program i tak kończy pracę.
    /// </summary>
    private static void WrapEvents(ProjectionSession s)
    {
        foreach (var name in new[] { nameof(ProjectionSession.SetlistStateChanged), nameof(ProjectionSession.SlideStateChanged), nameof(ProjectionSession.ProjectionChanged) })
        {
            var f = typeof(ProjectionSession).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            if (f?.GetValue(s) is not Action orig) { AppLog.Write("Perf", $"Zdarzenie {name}: brak odbiorców albo pola - bez rozbicia"); continue; }
            var list = orig.GetInvocationList().Cast<Action>().Select(h => (h, Who: $"{name.Replace("Changed", "")}→{Who(h)}")).ToArray();
            f.SetValue(s, (Action)(() =>
            {
                foreach (var (h, who) in list)
                {
                    double t = Perf.Ms;
                    h();
                    HandlerMs[who] = HandlerMs.GetValueOrDefault(who) + (Perf.Ms - t);
                }
            }));
        }
    }

    private static string Who(Action h)
    {
        var t = h.Method.DeclaringType;
        while (t?.DeclaringType != null && t.Name.StartsWith('<')) t = t.DeclaringType; // lambda → klasa, w której ją napisano
        return $"{t?.Name}.{h.Method.Name}";
    }

    private sealed class FrameHook { public Action<int>? Fn; public void Set(Action<int> f) => Fn = f; }

    private static async Task Phase(OperatorWindow op, string name, Func<FrameHook, Task> body, bool sample = true)
    {
        var hook = new FrameHook();
        var keys = Perf.KeySink = [];
        var p = Process.GetCurrentProcess();
        var cpu0 = p.TotalProcessorTime;
        var sampler = new Sampler(op, n => hook.Fn?.Invoke(n));
        if (sample) sampler.Start();
        var sw = Stopwatch.StartNew();
        await body(hook);
        sampler.Stop();
        p.Refresh();
        double cpu = (p.TotalProcessorTime - cpu0).TotalSeconds / sw.Elapsed.TotalSeconds * 100; // % jednego rdzenia
        double secs = sw.Elapsed.TotalSeconds;
        await Task.Delay(100); // ostatnie wywołania klatek
        Perf.KeySink = null;
        p.Refresh();
        string keyInfo = keys.Count > 0 ? $"; klawisz->klatka: n={keys.Count}, mediana {Median(keys):F1} ms, max {keys.Max():F1} ms" : "";
        AppLog.Write("Perf", $"Faza \"{name}\" ({secs:F0} s): CPU {cpu:F1}% jednego rdzenia, "
            + (sample ? $"klatek {sampler.Deltas.Count}, czas klatki mediana {Median(sampler.Deltas):F1} ms, max {(sampler.Deltas.Count > 0 ? sampler.Deltas.Max() : 0):F1} ms" : "bez pomiaru klatek")
            + $"{keyInfo}; RSS {p.WorkingSet64 / 1048576.0:F0} MB");
    }
}
