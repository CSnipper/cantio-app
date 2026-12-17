using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cantio.Helpers;
using Cantio.Models;
using Cantio.Services;

namespace Cantio.Linux;

/// <summary>
/// Okno operatora trybu desktop (etap 5a): tylko wyświetla i woła <see cref="ProjectionSession"/> (jedyny stan prowadzenia)
/// oraz <see cref="DatabaseService"/>. Wszystko na wątku UI, bez Task.Run i ConfigureAwait(false) (sesja jest jednowątkowa).
/// Zaznaczenie na liście nie jest pieśnią na ekranie: o ekranie mówi tylko sesja; programowa zmiana zaznaczenia
/// (zdarzenia sesji) idzie pod flagą <c>_syncing</c>, żeby nie wołać sesji z powrotem.
/// </summary>
internal sealed class OperatorWindow : Window
{
    private sealed record CatItem(int Id, string Text) { public override string ToString() => Text; }
    private sealed record SetItem(Setlist Setlist, string Text) { public override string ToString() => Text; }

    private static IBrush B(string hex) => new SolidColorBrush(Color.Parse(hex));
    private static readonly IBrush Bg = B("#0f1117"), PanelBg = B("#1e2535"), Line = B("#2a3347"),
        Fg = B("#e8eaf0"), Muted = B("#959fb9"), Err = B("#d44a4a"), Gold = B("#c9a84c");

    /// <summary>Zamknięcie programu kodem (Ctrl+Q / Esc przy błędzie startu = 10); ustawia App.</summary>
    public Action<int> Exit { get; set; } = _ => { };

    private ProjectionSession? _s;
    private DatabaseService? _db;
    private bool _syncing;
    private List<Song> _songList = [];
    private CancellationTokenSource? _searchCts;
    private int? _pending;
    private DateTime _pendingAt;
    private string _lastLoadedName = "";

    private readonly TextBox _title = new() { PlaceholderText = "Tytuł", Name = "SearchTitle" }, _number = new() { PlaceholderText = "Numer", Name = "SearchNumber" },
        _saveName = new() { PlaceholderText = "Nazwa zestawu", Name = "SaveName" };
    private readonly ComboBox _cat = new() { HorizontalAlignment = HorizontalAlignment.Stretch }, _open = new() { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Otwórz zestaw..." };
    private readonly ListBox _songs = new() { Name = "Songs" }, _items = new() { Name = "SetlistItems" }, _slides = new() { Name = "Slides" };
    private readonly TextBlock _setlistName = new() { Foreground = Muted, Margin = new Thickness(0, 0, 0, 6) },
        _live = new() { Name = "LiveState", FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 6) },
        _msg = new() { Name = "StatusMessage", TextWrapping = TextWrapping.Wrap }, _pilot = new() { Name = "PilotInfo", Foreground = Gold, FontWeight = FontWeight.Bold, Margin = new Thickness(16, 0, 0, 0) };
    private readonly Button _psalm = new() { Content = "Psalm dnia", IsVisible = false }, _toggle = new() { Name = "Toggle", FontWeight = FontWeight.Bold, FontSize = 18, Padding = new Thickness(24, 10) };
    private readonly ProjectionCanvas _preview = new() { Width = 1920, Height = 1080 };
    private readonly Grid _body;

    public OperatorWindow()
    {
        Title = "Cantio";
        Background = Bg;
        Foreground = Fg;
        FontFamily = LinuxFonts.Resolve("Lato");
        FontSize = 14;
        Width = 1500; Height = 900; MinWidth = 1000; MinHeight = 600;
        WindowState = WindowState.Maximized;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            double t0 = Perf.On ? Perf.Ms : 0;
            e.Handled = HandleKey(e, fromProjection: false);
            if (e.Handled && Perf.On) Perf.KeyToFrame(this, $"klawisz {e.Key}", t0);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        foreach (var l in new[] { _songs, _items, _slides })
        {
            l.Background = B("#151a26");
            ScrollViewer.SetHorizontalScrollBarVisibility(l, ScrollBarVisibility.Disabled);
        }
        _songs.DoubleTapped += (_, _) => Run(AddSelectedSongAsync);
        _items.SelectionChanged += (_, _) => { if (!_syncing && _s != null && _items.SelectedIndex >= 0) _s.ShowSetlistItem(_items.SelectedIndex); };
        _slides.SelectionChanged += (_, _) => { if (!_syncing && _s != null && _slides.SelectedIndex >= 0) _s.GoToSlide(_slides.SelectedIndex); };
        _title.TextChanged += (_, _) => Run(SearchAsync);
        _number.TextChanged += (_, _) => Run(SearchAsync);
        _cat.SelectionChanged += (_, _) => Run(SearchAsync);
        _open.SelectionChanged += (_, _) => { if (!_syncing && _open.SelectedItem is SetItem si) Run(() => OpenAsync(si)); };
        _psalm.Click += (_, _) => Run(AddPsalmAsync);
        _toggle.Click += (_, _) => _s?.SetBlanked(!_s.ScreenBlanked);

        _body = new Grid
        {
            IsEnabled = false, // do AttachAsync: bez sesji nie ma czego wołać
            ColumnDefinitions = new ColumnDefinitions("1.1*,1.2*,1*,1.7*"),
            Children =
            {
                Panel("PIEŚNI", 0, Rows("Auto,Auto,Auto,*,Auto", _title, _number, _cat, _songs,
                    Buttons(Btn("+ do zestawu", () => Run(AddSelectedSongAsync), "AddSong"), Btn("Pokaż", () => Run(ShowSelectedSongAsync))))),
                Panel("ZESTAW", 1, Rows("Auto,*,Auto,Auto,Auto,Auto,Auto", _setlistName, _items,
                    Buttons(Btn("↑", () => MoveActive(-1)), Btn("↓", () => MoveActive(1)), Btn("✕", () => _s?.RemoveAt(_s.ActiveSetlistIndex)), Btn("Wyczyść", () => _s?.Clear())),
                    _saveName,
                    Buttons(Btn("Zapisz", () => Run(() => SaveAsync(false)), "SaveSetlist"), Btn("Zapisz jako nowy", () => Run(() => SaveAsync(true)))),
                    _open, _psalm)),
                Panel("SLAJDY", 2, Rows("*", _slides)),
                Panel("PODGLĄD", 3, Rows("Auto,Auto,Auto", _live,
                    // Podgląd o proporcjach slajdu (płótno w rozmiarze sesji), wyśrodkowany u góry kolumny.
                    new Border { Background = Brushes.Black, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Child = new Viewbox { Stretch = Stretch.Uniform, Child = _preview } },
                    Buttons(Btn("◀", () => Timed("klik ◀", () => _s?.PrevSlide())), _toggle, Btn("▶", () => Timed("klik ▶", () => _s?.NextSlide()), "NextSlide")))),
            },
        };
        var bar = new Border
        {
            Background = PanelBg, BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(12, 6),
            Child = new DockPanel { Children = { Docked(_pilot, Dock.Right), _msg } },
        };
        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Focusable = true, Children = { _body, bar } };
        Grid.SetRow(bar, 1);
        Content = root;
        Opened += (_, _) => root.Focus(); // fokus poza polami tekstowymi: strzałki i Spacja od razu prowadzą
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => FlushPendingDigit(force: false);
        timer.Start();
    }

    // ─── budowa układu ────────────────────────────────────────────────────────────────────────────────────

    private static Control Docked(Control c, Dock d) { DockPanel.SetDock(c, d); return c; }

    private static Border Panel(string header, int col, Control body)
    {
        var title = new TextBlock { Text = header, FontFamily = LinuxFonts.Resolve("Grenze"), FontSize = 20, Foreground = Gold, Margin = new Thickness(0, 0, 0, 8) };
        var b = new Border
        {
            Background = PanelBg, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10), Margin = new Thickness(4),
            Child = new DockPanel { Children = { Docked(title, Dock.Top), body } },
        };
        Grid.SetColumn(b, col);
        return b;
    }

    /// <summary>Siatka z kolejnymi dziećmi w kolejnych wierszach; odstępy 6 px.</summary>
    private static Grid Rows(string defs, params Control[] children)
    {
        var g = new Grid { RowDefinitions = new RowDefinitions(defs), RowSpacing = 6 };
        for (int i = 0; i < children.Length; i++) { Grid.SetRow(children[i], i); g.Children.Add(children[i]); }
        return g;
    }

    private static StackPanel Buttons(params Control[] c)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var x in c) p.Children.Add(x);
        return p;
    }

    private static Button Btn(string text, Action click, string? name = null)
    {
        var b = new Button { Content = text, Padding = new Thickness(12, 6), Name = name };
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>CANTIO_PERF: akcja + czas do następnej klatki; bez zmiennej tylko akcja.</summary>
    private void Timed(string label, Action action)
    {
        double t0 = Perf.On ? Perf.Ms : 0;
        action();
        if (Perf.On) Perf.KeyToFrame(this, label, t0);
    }

    // Dla PerfScenario (CANTIO_PERF=auto): lista pieśni i wybór największej kategorii, żeby było co przewijać.
    internal ListBox SongsBox => _songs;
    internal IReadOnlyList<Song> SongList => _songList;

    internal async Task PickLargestCategoryAsync()
    {
        if (_db == null) return;
        CatItem? best = null; int max = -1;
        foreach (var c in _cat.Items.OfType<CatItem>())
        {
            int n = (c.Id == 0 ? await _db.GetUncategorizedSongsAsync() : await _db.GetSongsByCategoryAsync(c.Id)).Count;
            if (n > max) { max = n; best = c; }
        }
        if (best != null) _cat.SelectedItem = best;
        await SearchAsync();
    }

    /// <summary>Handler async void z logiem: wyjątek z bazy nie może zabić programu w trakcie mszy.</summary>
    private async void Run(Func<Task> work)
    {
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Write("Linux", $"Okno operatora: {ex}");
            SetStatus($"Błąd: {ex.Message}", null, error: true);
        }
    }

    // ─── stan z Startup ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>Pasek stanu: komunikat po lewej, adres Pilota i PIN po prawej (nigdy na projekcji).</summary>
    public void SetStatus(string? message, string? pilot, bool error)
    {
        _msg.Text = message?.Replace("\n\n", "  ").Replace("\n", "  ") ?? "";
        _msg.Foreground = error ? Err : Muted;
        _pilot.Text = pilot ?? "";
    }

    public async Task AttachAsync(ProjectionSession session, DatabaseService db)
    {
        _s = session; _db = db;
        _preview.Attach(session, db);
        session.SetlistStateChanged += Sync;
        session.SlideStateChanged += Sync;
        session.ProjectionChanged += Sync;
        var cats = new List<CatItem>();
        foreach (var c in await db.GetCategoriesAsync()) cats.Add(new CatItem(c.Id, c.DisplayName));
        if (await db.CountUncategorizedSongsAsync() > 0) cats.Add(new CatItem(0, "Bez kategorii"));
        _syncing = true;
        try { _cat.ItemsSource = cats; _cat.SelectedIndex = cats.Count > 0 ? 0 : -1; }
        finally { _syncing = false; }
        await ReloadPinnedAsync();
        _psalm.IsVisible = PsalmOfDay.TitleFor(DateOnly.FromDateTime(DateTime.Today), await PilotPinWeek.DioceseAsync(db)) != null
            && db.GetSettings().PsalmCategoryId > 0;
        _body.IsEnabled = true;
        Sync();
        await SearchAsync();
    }

    /// <summary>Lista „Otwórz zestaw": przypięte (tydzień/stałe, z obchodem) na górze, potem reszta.</summary>
    public async Task ReloadPinnedAsync()
    {
        if (_db == null) return;
        var diocese = await PilotPinWeek.DioceseAsync(_db);
        var pinned = await _db.GetPinnedSetlistsAsync();
        var captions = PinnedCelebrations.Build(pinned.Select(p => new PinnedCelebrations.PinnedRef(p.Id, p.Name)),
            DateOnly.FromDateTime(DateTime.Today), PilotPinWeek.Days, diocese);
        var list = pinned.Select(p => new SetItem(p,
            $"★ {(p.IsWeekly ? "tydzień" : "stały")}: {p.Name}{(captions.TryGetValue(p.Id, out var c) ? " - " + c : "")}")).ToList();
        foreach (var s in await _db.GetAllSetlistsAsync())
            if (pinned.All(p => p.Id != s.Id)) list.Add(new SetItem(s, s.Name));
        _syncing = true;
        try { _open.ItemsSource = list; _open.SelectedIndex = -1; }
        finally { _syncing = false; }
    }

    // ─── synchronizacja list ze zdarzeń sesji ─────────────────────────────────────────────────────────────

    private void Sync()
    {
        var s = _s;
        if (s == null) return;
        _syncing = true;
        try
        {
            _setlistName.Text = s.LoadedSetlistId == 0 ? "(niezapisany zestaw)" : s.LoadedSetlistName;
            if (s.LoadedSetlistName != _lastLoadedName) { _lastLoadedName = s.LoadedSetlistName; _saveName.Text = _lastLoadedName; }
            Fill(_items, s.SetlistItems.Select(ItemText).ToList());
            _items.SelectedIndex = s.ActiveSetlistIndex;
            Fill(_slides, s.Slides.Select((sl, i) => $"{i + 1}. {SlideLine(sl)}").ToList());
            _slides.SelectedIndex = s.CurrentSlideIndex;
            _live.Text = s.ScreenBlanked ? "WYGASZONE" : "NA ŻYWO";
            _live.Foreground = s.ScreenBlanked ? Muted : Err;
            _toggle.Content = s.ScreenBlanked ? "POKAŻ" : "WYGAŚ";
            if (s.SlideWidth >= 1 && (_preview.Width != s.SlideWidth || _preview.Height != s.SlideHeight))
            { _preview.Width = s.SlideWidth; _preview.Height = s.SlideHeight; }
        }
        finally { _syncing = false; }
    }

    private static void Fill(ListBox box, List<string> lines)
    {
        if (box.ItemsSource is List<string> old && old.SequenceEqual(lines)) return;
        box.ItemsSource = lines;
    }

    private static string ItemText(SetlistItem i) =>
        i.IsImageItem ? "Obrazek" : i.IsTextItem ? (string.IsNullOrWhiteSpace(i.CustomTitle) ? "Tekst" : i.CustomTitle!) : $"{i.Song?.Number}. {i.Song?.Title}";

    private static string SlideLine(Slide sl)
    {
        if (sl.IsImageSlide) return "[obrazek]";
        var text = SlideText.StripFormatTags(sl.HasPreviewOnlyContent ? sl.OperatorText : sl.Text);
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
    }

    // ─── pieśni ───────────────────────────────────────────────────────────────────────────────────────────

    private async Task SearchAsync()
    {
        var db = _db;
        if (db == null || _syncing) return;
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        string t = _title.Text?.Trim() ?? "", n = _number.Text?.Trim() ?? "";
        List<Song> found;
        bool bySearch = t.Length > 0 || n.Length > 0;
        if (bySearch) found = await db.SearchSongsAsync(t, n, cts.Token);
        else if (_cat.SelectedItem is CatItem c) found = c.Id == 0 ? await db.GetUncategorizedSongsAsync() : await db.GetSongsByCategoryAsync(c.Id);
        else found = [];
        if (cts.IsCancellationRequested) return;
        _songList = found;
        _songs.ItemsSource = found.Select(x => bySearch && x.Category != null ? $"{x.Number}. {x.Title}  ({x.Category.Name})" : $"{x.Number}. {x.Title}").ToList();
    }

    private Song? SelectedSong => _songs.SelectedIndex >= 0 && _songs.SelectedIndex < _songList.Count ? _songList[_songs.SelectedIndex] : null;

    private async Task<Song?> FullAsync(Song? song)
    {
        if (song == null || _db == null) return null;
        var full = await _db.GetSongWithVersesAsync(song.Id);
        if (full == null || full.Verses.Count == 0) { SetStatus($"Pieśń „{song.Title}” nie ma zwrotek.", null, error: true); return null; }
        return full;
    }

    private async Task AddSelectedSongAsync()
    {
        if (await FullAsync(SelectedSong ?? _songList.FirstOrDefault()) is { } song) _s?.AddSong(song);
    }

    private async Task ShowSelectedSongAsync()
    {
        if (await FullAsync(SelectedSong) is { } song) _s?.ShowSong(song);
    }

    private async Task AddPsalmAsync()
    {
        if (_db == null || _s == null) return;
        var title = PsalmOfDay.TitleFor(DateOnly.FromDateTime(DateTime.Today), await PilotPinWeek.DioceseAsync(_db));
        var song = title == null ? null : await _db.FindPsalmOfDayAsync(title);
        if (song == null) { _psalm.IsVisible = false; return; }
        _s.AddSong(song);
    }

    // ─── zestaw ───────────────────────────────────────────────────────────────────────────────────────────

    private void MoveActive(int delta)
    {
        if (_s is { } s && s.ActiveSetlistIndex >= 0) s.Move(s.ActiveSetlistIndex, s.ActiveSetlistIndex + delta);
    }

    private async Task OpenAsync(SetItem item)
    {
        if (_s != null) await _s.OpenSetlistAsync(item.Setlist);
        _syncing = true;
        try { _open.SelectedIndex = -1; } finally { _syncing = false; }
    }

    private async Task SaveAsync(bool asNew)
    {
        if (_s == null) return;
        var name = _saveName.Text;
        if (!asNew && string.IsNullOrWhiteSpace(name)) name = _s.LoadedSetlistName; // puste pole nie zmienia nazwy nadpisywanego zestawu
        await _s.SaveSetlistAsync(name, asNew);
        SetStatus($"Zapisano zestaw „{_s.LoadedSetlistName}”.", null, error: false);
        await ReloadPinnedAsync();
    }

    // ─── klawisze (D6) ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Druga droga klawisza: okno projekcji oddaje swoje KeyDown tu.</summary>
    public void HandleProjectionKey(KeyEventArgs e) => e.Handled = HandleKey(e, fromProjection: true);

    private bool IsIn(IInputElement? f, Control box) => f is Visual v && (ReferenceEquals(v, box) || box.IsVisualAncestorOf(v));

    private bool HandleKey(KeyEventArgs e, bool fromProjection)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (ctrl && e.Key == Key.Q) { Exit(Startup.StopExitCode); return true; }
        if (Startup.Failed) { if (e.Key == Key.Escape) { Exit(Startup.StopExitCode); return true; } return false; }
        var s = _s;
        if (s == null) return false;
        var f = fromProjection ? null : FocusManager?.GetFocusedElement();
        if (ctrl && e.Key == Key.S) { Run(() => SaveAsync(false)); return true; }

        bool inText = f is TextBox;
        bool inList = f is ListBox or ListBoxItem || (f is ComboBox cb && cb.IsDropDownOpen) || f is ComboBoxItem;
        switch (e.Key)
        {
            case Key.PageDown: s.NextSlide(); return true;
            case Key.PageUp: s.PrevSlide(); return true;
            case Key.Escape: s.SetBlanked(!s.ScreenBlanked); return true;
            case Key.Enter:
                if (IsIn(f, _title) || IsIn(f, _number) || IsIn(f, _songs)) { Run(AddSelectedSongAsync); return true; }
                if (IsIn(f, _items)) { s.ShowSetlistItem(_items.SelectedIndex); return true; }
                return f is null or Button or CheckBox; // Enter nie „klika" przycisku; ComboBox i inne kontrolki zachowują Enter
        }
        if (inText || inList) return false;

        switch (e.Key)
        {
            case Key.Right or Key.Space: s.NextSlide(); return true;
            case Key.Left: s.PrevSlide(); return true;
            case Key.Down: s.ShowSetlistItem(s.ActiveSetlistIndex + 1); return true;
            case Key.Up: s.ShowSetlistItem(s.ActiveSetlistIndex - 1); return true;
            case Key.Home: s.GoToSlide(0); return true;
            case >= Key.D0 and <= Key.D9 when e.KeyModifiers == KeyModifiers.None: Digit(e.Key - Key.D0); return true;
            case >= Key.NumPad0 and <= Key.NumPad9 when e.KeyModifiers == KeyModifiers.None: Digit(e.Key - Key.NumPad0); return true;
        }
        return false;
    }

    private void Digit(int digit)
    {
        if (_s == null) return;
        var (jump, pending) = SlideJump.Digit(_pending, digit, _s.Slides.Count);
        _pending = pending;
        _pendingAt = DateTime.UtcNow;
        if (jump is int n) _s.GoToVerse(n);
    }

    /// <summary>Pierwsza cyfra 1/2 przy &gt;10 slajdach czeka 1 s na drugą; potem skacze sama (WPF HandleNumericKey).</summary>
    private void FlushPendingDigit(bool force)
    {
        if (_pending is not int p || (!force && DateTime.UtcNow - _pendingAt < TimeSpan.FromSeconds(1))) return;
        _pending = null;
        _s?.GoToVerse(p);
    }
}
