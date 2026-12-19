using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cantio.Helpers;
using Cantio.Models;
using Cantio.Services;

namespace Cantio.Linux;

/// <summary>
/// Okno operatora trybu desktop (etap 5a, układ z 5b): tylko wyświetla i woła <see cref="ProjectionSession"/> (jedyny stan prowadzenia)
/// oraz <see cref="DatabaseService"/>. Wszystko na wątku UI, bez Task.Run i ConfigureAwait(false) (sesja jest jednowątkowa).
/// Zaznaczenie na liście nie jest pieśnią na ekranie: o ekranie mówi tylko sesja; programowa zmiana zaznaczenia
/// (zdarzenia sesji) idzie pod flagą <c>_syncing</c>, żeby nie wołać sesji z powrotem. Układ: OperatorWindow.axaml.
/// </summary>
internal sealed partial class OperatorWindow : Window
{
    private sealed record CatItem(int Id, string Text) { public override string ToString() => Text; }
    private sealed record SetItem(Setlist Setlist, string Text) { public override string ToString() => Text; }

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
    private string _diocese = "";
    private DateOnly _clockDate;
    private OperatorHost? _host;          // przypinanie z okna (D11); null = brak (np. błąd startu)
    private string _songSort = "number";  // "number" | "alpha"; ustawienie song_sort jak WPF
    private int _metaId = -1;             // zestaw, dla którego znamy grupę i przypięcie
    private bool _loadedPinned;
    private static readonly StringComparer PlComparer = StringComparer.Create(new System.Globalization.CultureInfo("pl-PL"), ignoreCase: true);

    public OperatorWindow()
    {
        InitializeComponent();
        // D10: na Linuksie okno bez ramki na całym ekranie głównym. Pod --okno zwykła ramka i rozmiar 1920x1080 (zrzuty P1; min. 1280 = kolumny WPF 1264 px + zapas).
        if (Program.Windowed)
        {
            Width = 1920; Height = 1080; MinWidth = 1280; MinHeight = 700;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        else
        {
            WindowDecorations = WindowDecorations.None;
            WindowState = WindowState.Maximized;
        }
        AddHandler(KeyDownEvent, (_, e) =>
        {
            double t0 = Perf.On ? Perf.Ms : 0;
            e.Handled = HandleKey(e, fromProjection: false);
            if (e.Handled && Perf.On) Perf.KeyToFrame(this, $"klawisz {e.Key}", t0);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        // Jak WPF (DisplaySongCommand): dwuklik pokazuje pieśń; dodawanie = ＋ i Enter. Zdarzenia z przycisków wiersza pomijamy (szybkie 2 kliki w ＋).
        Songs.DoubleTapped += (_, e) =>
        {
            var src = e.Source as Visual;
            if (src?.FindAncestorOfType<Button>(includeSelf: true) != null) return;
            if (src?.FindAncestorOfType<ListBoxItem>(includeSelf: true) == null) return; // dwuklik w pustym miejscu listy
            if (SelectedSong is { } song) Run(() => ShowSongAsync(song));
        };
        SetlistItems.SelectionChanged += (_, _) => { if (!_syncing && _s != null && SetlistItems.SelectedIndex >= 0) ShowItem(SetlistItems.SelectedIndex); };
        Slides.SelectionChanged += (_, _) => { if (!_syncing && _s != null && Slides.SelectedIndex >= 0) _s.GoToSlide(Slides.SelectedIndex); };
        SearchTitle.TextChanged += (_, _) => Run(SearchAsync);
        SearchNumber.TextChanged += (_, _) => Run(SearchAsync);
        Categories.SelectionChanged += (_, _) =>
        {
            SongsCategory.Text = (Categories.SelectedItem as CatItem)?.Text ?? "";
            Run(SearchAsync);
        };
        OpenSetlistCombo.SelectionChanged += (_, _) => { if (!_syncing && OpenSetlistCombo.SelectedItem is SetItem si) Run(() => OpenAsync(si)); };
        Psalm.Click += (_, _) => Run(AddPsalmAsync);
        Toggle.Click += (_, _) => _s?.SetBlanked(!_s.ScreenBlanked);
        PrevSlide.Click += (_, _) => Timed("klik ◀", () => _s?.PrevSlide());
        NextSlide.Click += (_, _) => Timed("klik ▶", () => _s?.NextSlide());
        SortNumber.Click += (_, _) => SetSort("number");
        SortAlpha.Click += (_, _) => SetSort("alpha");
        PinWeek.Click += (_, _) => Run(PinWeekAsync);
        PinSetlist.Click += (_, _) => Run(TogglePinAsync);
        MoveTop.Click += (_, _) => MoveActiveTo(top: true);
        MoveUp.Click += (_, _) => MoveActive(-1);
        MoveDown.Click += (_, _) => MoveActive(1);
        MoveBottom.Click += (_, _) => MoveActiveTo(top: false);
        ClearSetlist.Click += (_, _) => _s?.Clear();
        SaveSetlist.Click += (_, _) => Run(() => SaveAsync(false));
        SaveAsNew.Click += (_, _) => Run(() => SaveAsync(true));
        BtnClose.Click += (_, _) => Close(); // 3a: jak X okna; nakładka potwierdzenia (Q14) w 3c
        PreviewHost.SizeChanged += (_, _) => FitPreview();
        Opened += (_, _) => RootGrid.Focus(); // fokus poza polami tekstowymi: strzałki i Spacja od razu prowadzą
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => { FlushPendingDigit(force: false); UpdateClock(); };
        timer.Start();
        UpdateClock();
    }

    private IBrush Res(string key, IBrush fallback) => this.TryFindResource(key, ActualThemeVariant, out var v) && v is IBrush b ? b : fallback;

    /// <summary>Podgląd ma proporcje płótna sesji (16:9 domyślnie); wysokość z szerokości, jak WidthToHeight w WPF.</summary>
    private void FitPreview()
    {
        var w = PreviewHost.Bounds.Width;
        if (w > 0 && Preview.Width > 0) PreviewHost.Height = w * Preview.Height / Preview.Width;
    }

    /// <summary>CANTIO_PERF: akcja + czas do następnej klatki; bez zmiennej tylko akcja.</summary>
    private void Timed(string label, Action action)
    {
        double t0 = Perf.On ? Perf.Ms : 0;
        action();
        if (Perf.On) Perf.KeyToFrame(this, label, t0);
    }

    // Dla PerfScenario (CANTIO_PERF=auto): lista pieśni i wybór największej kategorii, żeby było co przewijać.
    internal ListBox SongsBox => Songs;
    internal IReadOnlyList<Song> SongList => _songList;

    internal async Task PickLargestCategoryAsync()
    {
        if (_db == null) return;
        CatItem? best = null; int max = -1;
        foreach (var c in Categories.Items.OfType<CatItem>())
        {
            int n = (c.Id == 0 ? await _db.GetUncategorizedSongsAsync() : await _db.GetSongsByCategoryAsync(c.Id)).Count;
            if (n > max) { max = n; best = c; }
        }
        if (best != null) Categories.SelectedItem = best;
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
        StatusMessage.Text = message?.Replace("\n\n", "  ").Replace("\n", "  ") ?? "";
        StatusMessage.Foreground = error ? Res("Brush.StatusLive", Brushes.IndianRed) : Res("Brush.TextMuted", Brushes.Gray);
        PilotInfo.Text = pilot ?? "";
    }

    public async Task AttachAsync(ProjectionSession session, DatabaseService db, OperatorHost? host)
    {
        _s = session; _db = db; _host = host;
        PinWeek.IsEnabled = host != null;
        _songSort = await db.GetSettingAsync("song_sort") == "alpha" ? "alpha" : "number";
        SortNumber.Classes.Set("active", _songSort == "number");
        SortAlpha.Classes.Set("active", _songSort == "alpha");
        Preview.Attach(session, db);
        session.SetlistStateChanged += Sync;
        session.SlideStateChanged += Sync;
        session.ProjectionChanged += Sync;
        var cats = new List<CatItem>();
        foreach (var c in await db.GetCategoriesAsync()) cats.Add(new CatItem(c.Id, c.DisplayName));
        if (await db.CountUncategorizedSongsAsync() > 0) cats.Add(new CatItem(0, "Bez kategorii"));
        _syncing = true;
        try { Categories.ItemsSource = cats; Categories.SelectedIndex = cats.Count > 0 ? 0 : -1; }
        finally { _syncing = false; }
        await ReloadPinnedAsync();
        RefreshLitDay();
        Body.IsEnabled = true;
        Sync();
        await SearchAsync();
    }

    /// <summary>Kafelki TYDZIEŃ / STAŁE (z obchodem) i lista „Otwórz zestaw" (przypięte na górze, potem reszta); woła Startup po każdej zmianie przypięć.</summary>
    public async Task ReloadPinnedAsync()
    {
        if (_db == null) return;
        var diocese = await PilotPinWeek.DioceseAsync(_db);
        if (diocese != _diocese) { _diocese = diocese; RefreshLitDay(); } // zmiana diecezji (np. z Pilota) = inne obchody i psalm
        var pinned = await _db.GetPinnedSetlistsAsync();
        var captions = PinnedCelebrations.Build(pinned.Select(p => new PinnedCelebrations.PinnedRef(p.Id, p.Name)),
            DateOnly.FromDateTime(DateTime.Today), PilotPinWeek.Days, diocese);
        var tiles = pinned.Select(p => new PinRow(p, p.Name, captions.TryGetValue(p.Id, out var cap) ? cap : "")).ToList();
        PinnedWeekly.ItemsSource = tiles.Where(t => t.Setlist.IsWeekly).ToList();
        PinnedPermanent.ItemsSource = tiles.Where(t => !t.Setlist.IsWeekly).OrderBy(t => t.Name, PlComparer).ToList();
        await RefreshMetaAsync(); // PRZYPNIJ/ODEPNIJ dla wczytanego zestawu (też po przypięciu z Pilota)
        var list = pinned.Select(p => new SetItem(p,
            $"★ {(p.IsWeekly ? "tydzień" : "stały")}: {p.Name}{(captions.TryGetValue(p.Id, out var c) ? " - " + c : "")}")).ToList();
        foreach (var s in await _db.GetAllSetlistsAsync())
            if (pinned.All(p => p.Id != s.Id)) list.Add(new SetItem(s, s.Name));
        _syncing = true;
        try { OpenSetlistCombo.ItemsSource = list; OpenSetlistCombo.SelectedIndex = -1; }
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
            if (s.LoadedSetlistName != _lastLoadedName) { _lastLoadedName = s.LoadedSetlistName; SaveName.Text = _lastLoadedName; }
            Fill(SetlistItems, s.SetlistItems.Select((i, n) => ItemRowOf(i, n)).ToList());
            SetlistItems.SelectedIndex = s.ActiveSetlistIndex;
            SetlistCount.Text = s.SetlistItems.Count.ToString();
            if (s.LoadedSetlistId != _metaId) { _metaId = s.LoadedSetlistId; Run(RefreshMetaAsync); }
            SlidesTitle.Text = s.Title;
            Fill(Slides, s.Slides.Select(sl => SlideRowOf(sl, s.IsPsalm)).ToList());
            // Złoty pasek = slajd NA PROJEKTORZE (sesja, P9), nie zaznaczenie; zmiana w miejscu, bez resetu przewijania
            if (Slides.ItemsSource is List<SlideRow> slideRows)
                for (int i = 0; i < slideRows.Count; i++) slideRows[i].Projected = i == s.ProjectedSlideIndex;
            Slides.SelectedIndex = s.CurrentSlideIndex;
            bool off = s.ScreenBlanked;
            LiveState.Text = off ? "WYGASZONE" : "NA ŻYWO";
            LiveState.Foreground = off ? Res("Brush.TextMuted", Brushes.Gray) : Res("Brush.TextMain", Brushes.White);
            LiveBadge.Background = off ? Res("Brush.BgPanelHover", Brushes.Black) : Res("Brush.StatusLive", Brushes.Red);
            LiveBadge.IsVisible = true;
            LiveFrame.IsVisible = !off;
            Toggle.Content = off ? "POKAŻ" : "WYGAŚ";
            Toggle.Classes.Set("blanked", off);
            if (s.SlideWidth >= 1 && (Preview.Width != s.SlideWidth || Preview.Height != s.SlideHeight))
            { Preview.Width = s.SlideWidth; Preview.Height = s.SlideHeight; FitPreview(); }
        }
        finally { _syncing = false; }
    }

    /// <summary>Lista zastępowana tylko, gdy zawartość się zmieniła: zaznaczenie i pozycja przewijania przeżywają zwykłe zdarzenia sesji.</summary>
    private static void Fill<T>(ListBox box, List<T> rows)
    {
        if (box.ItemsSource is List<T> old && old.SequenceEqual(rows)) return;
        box.ItemsSource = rows;
    }

    /// <summary>Pokazanie pozycji zestawu Z OKNA (klik, Enter, strzałki); pieśń zapisuje użycie jak WPF w LoadVersesAsync (P9: nie sesja, nie Pilot).</summary>
    private void ShowItem(int index)
    {
        if (_s is not { } s) return;
        var song = index >= 0 && index < s.SetlistItems.Count ? s.SetlistItems[index].Song : null;
        s.ShowSetlistItem(index);
        if (song != null) _ = TouchUsageAsync(song.Id);
    }

    private static readonly Dictionary<string, Avalonia.Media.Imaging.Bitmap?> ThumbCache = new();

    /// <summary>Miniatura 48x32 (dekodowana do 96 px szerokości - mało RAM); brak lub zły plik = null (ikona). Cache po ścieżce.</summary>
    private static Avalonia.Media.Imaging.Bitmap? ThumbOf(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (ThumbCache.TryGetValue(path, out var cached)) return cached;
        Avalonia.Media.Imaging.Bitmap? bmp = null;
        try { using var fs = File.OpenRead(Cantio.Helpers.ImageStorage.Resolve(path)); bmp = Avalonia.Media.Imaging.Bitmap.DecodeToWidth(fs, 96); }
        catch (Exception ex) { AppLog.Write("Linux", $"Miniatura {Path.GetFileName(path)}: {ex.Message}"); }
        return ThumbCache[path] = bmp;
    }

    private static ItemRow ItemRowOf(SetlistItem i, int index) => new(index,
        i.IsImageItem ? Path.GetFileName(i.ImagePath) ?? "" : i.IsTextItem ? (string.IsNullOrWhiteSpace(i.CustomTitle) ? "Tekst" : i.CustomTitle!) : i.Song?.Title ?? "",
        i.Notes ?? "", i.IsSongItem, i.IsTextItem, i.IsImageItem, i.IsImageItem ? ThumbOf(i.ImagePath) : null);

    /// <summary>Wiersz slajdu jak WPF: pełny tekst bez znaczników; przygaszone zwrotki psalmu (bez refrenu) i slajdy tylko dla operatora.</summary>
    private static SlideRow SlideRowOf(Slide sl, bool psalm)
    {
        var text = SlideText.StripFormatTags(sl.Text);
        if (text.Length == 0 && sl.HasPreviewOnlyContent) text = SlideText.StripFormatTags(sl.OperatorText); // slajd w całości "tylko podgląd"
        return new SlideRow
        {
            Label = sl.Label, Text = text, ImageName = sl.IsImageSlide ? Path.GetFileName(sl.ImagePath) ?? "" : "",
            Dim = (psalm && !sl.IsChorusSlide) || sl.IsPreviewOnlySlide, Private = sl.IsPrivateSlide,
        };
    }

    // ─── pieśni ───────────────────────────────────────────────────────────────────────────────────────────

    private async Task SearchAsync()
    {
        var db = _db;
        if (db == null || _syncing) return;
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        string t = SearchTitle.Text?.Trim() ?? "", n = SearchNumber.Text?.Trim() ?? "";
        List<Song> found;
        bool bySearch = t.Length > 0 || n.Length > 0;
        if (bySearch) found = await db.SearchSongsAsync(t, n, cts.Token);
        else if (Categories.SelectedItem is CatItem c) found = c.Id == 0 ? await db.GetUncategorizedSongsAsync() : await db.GetSongsByCategoryAsync(c.Id);
        else found = [];
        if (cts.IsCancellationRequested) return;
        // Wyszukiwanie po numerze ma własny porządek (dokładne trafienie pierwsze) - nie przesortowujemy (jak WPF)
        _songList = n.Length > 0 ? found : SongSort.Apply(found, _songSort).ToList();
        Songs.ItemsSource = _songList.Select(x => new SongRow(x, x.Title, x.Category?.Name ?? "Bez kategorii", bySearch)).ToList();
    }

    private void SetSort(string mode)
    {
        if (_songSort == mode) return;
        _songSort = mode;
        SortNumber.Classes.Set("active", mode == "number");
        SortAlpha.Classes.Set("active", mode == "alpha");
        _ = SaveSortAsync(mode);
        Run(SearchAsync);
    }

    private async Task SaveSortAsync(string mode)
    {
        try { await _db!.SaveSettingAsync("song_sort", mode); }
        catch (Exception ex) { AppLog.Write("Linux", $"Zapis song_sort: {ex.Message}"); }
    }

    /// <summary>Q12/P9: pokazanie pieśni Z OKNA zapisuje użycie (lista „Ostatnie"); bez czekania, błąd tylko do logu. Sesja i Pilot tego nie robią.</summary>
    private async Task TouchUsageAsync(int songId)
    {
        try { await _db!.TouchSongUsageAsync(songId); }
        catch (Exception ex) { AppLog.Write("Linux", $"Zapis użycia pieśni {songId}: {ex.Message}"); }
    }

    private Song? SelectedSong => Songs.SelectedIndex >= 0 && Songs.SelectedIndex < _songList.Count ? _songList[Songs.SelectedIndex] : null;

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

    private async Task ShowSongAsync(Song? row)
    {
        if (await FullAsync(row) is not { } song) return;
        _s?.ShowSong(song);
        _ = TouchUsageAsync(song.Id);
    }

    // ─── przyciski w wierszach list (DataContext = wiersz) ───────────────────────────────────────────────

    private static T? RowOf<T>(object? sender) where T : class => (sender as Control)?.DataContext as T;

    private void OnSongShowClick(object? sender, RoutedEventArgs e) { if (RowOf<SongRow>(sender) is { } r) Run(() => ShowSongAsync(r.Song)); }
    private void OnSongAddClick(object? sender, RoutedEventArgs e) { if (RowOf<SongRow>(sender) is { } r) Run(async () => { if (await FullAsync(r.Song) is { } song) _s?.AddSong(song); }); }
    private void OnItemShowClick(object? sender, RoutedEventArgs e) { if (RowOf<ItemRow>(sender) is { } r) ShowItem(r.Index); }
    private void OnItemRemoveClick(object? sender, RoutedEventArgs e) { if (RowOf<ItemRow>(sender) is { } r) _s?.RemoveAt(r.Index); }
    private void OnPinLoadClick(object? sender, RoutedEventArgs e) { if (RowOf<PinRow>(sender) is { } r && _s != null) Run(() => _s.OpenSetlistAsync(r.Setlist)); }
    private void OnPinUnpinClick(object? sender, RoutedEventArgs e) { if (RowOf<PinRow>(sender) is { } r && _host != null) Run(() => _host.SetPinnedAsync(r.Setlist.Id, false)); }

    // ─── przypinanie (D11/P6): zapis, broadcast i odświeżenie robi host (Startup), okno tylko czeka na wątku UI ───

    private async Task PinWeekAsync()
    {
        if (_host == null) return;
        var r = await _host.PinNextWeekAsync();
        Say(r.Pinned == 0 ? "Zestawy tygodnia były już przypięte." : $"Przypięto tydzień: nowych lub dopiętych zestawów {r.Pinned}.");
    }

    private async Task TogglePinAsync()
    {
        if (_host == null || _db == null || _s == null || _s.LoadedSetlistId <= 0) return;
        var setlist = await _db.GetSetlistAsync(_s.LoadedSetlistId);
        if (setlist == null || !await _host.SetPinnedAsync(setlist.Id, !setlist.IsPinned)) Say("Tego zestawu już nie ma w bazie.", error: true);
    }

    /// <summary>Komunikat w pasku stanu bez kasowania adresu Pilota.</summary>
    private void Say(string message, bool error = false) => SetStatus(message, PilotInfo.Text, error);

    /// <summary>Grupa i przypięcie wczytanego zestawu (sesja ich nie niesie): napis grupy i PRZYPNIJ/ODEPNIJ.</summary>
    private async Task RefreshMetaAsync()
    {
        var s = _s;
        if (s == null || _db == null) return;
        int id = s.LoadedSetlistId;
        var setlist = id > 0 ? await _db.GetSetlistAsync(id) : null;
        if (s.LoadedSetlistId != id) return; // zestaw zmienił się w trakcie odczytu - odświeży go Sync
        _loadedPinned = setlist?.IsPinned ?? false;
        bool hasGroup = !string.IsNullOrWhiteSpace(setlist?.Group);
        GroupText.Text = hasGroup ? setlist!.Group : "Grupa (opcjonalnie)";
        GroupText.Foreground = Res(hasGroup ? "Brush.TextMain" : "Brush.TextDim", Brushes.Gray);
        PinSetlist.IsEnabled = _host != null && id > 0;
        PinSetlistText.Text = _loadedPinned ? "ODEPNIJ" : "PRZYPNIJ";
    }

    private async Task AddPsalmAsync()
    {
        if (_db == null || _s == null) return;
        var title = PsalmOfDay.TitleFor(DateOnly.FromDateTime(DateTime.Today), await PilotPinWeek.DioceseAsync(_db));
        var song = title == null ? null : await _db.FindPsalmOfDayAsync(title);
        if (song == null) { Psalm.IsVisible = false; return; }
        _s.AddSong(song);
    }

    // ─── zestaw ───────────────────────────────────────────────────────────────────────────────────────────

    private void MoveActive(int delta)
    {
        if (_s is { } s && s.ActiveSetlistIndex >= 0) s.Move(s.ActiveSetlistIndex, s.ActiveSetlistIndex + delta);
    }

    private void MoveActiveTo(bool top)
    {
        if (_s is { } s && s.ActiveSetlistIndex >= 0) s.Move(s.ActiveSetlistIndex, top ? 0 : s.SetlistItems.Count - 1);
    }

    private async Task OpenAsync(SetItem item)
    {
        if (_s != null) await _s.OpenSetlistAsync(item.Setlist);
        _syncing = true;
        try { OpenSetlistCombo.SelectedIndex = -1; } finally { _syncing = false; }
    }

    private async Task SaveAsync(bool asNew)
    {
        if (_s == null) return;
        var name = SaveName.Text;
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
                if (IsIn(f, SearchTitle) || IsIn(f, SearchNumber) || IsIn(f, Songs)) { Run(AddSelectedSongAsync); return true; }
                if (IsIn(f, SetlistItems)) { ShowItem(SetlistItems.SelectedIndex); return true; }
                return f is null or Button or CheckBox; // Enter nie „klika" przycisku; ComboBox i inne kontrolki zachowują Enter
        }
        if (inText || inList) return false;

        switch (e.Key)
        {
            case Key.Right or Key.Space: s.NextSlide(); return true;
            case Key.Left: s.PrevSlide(); return true;
            case Key.Down: ShowItem(s.ActiveSetlistIndex + 1); return true;
            case Key.Up: ShowItem(s.ActiveSetlistIndex - 1); return true;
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

    // ─── zegar i dzień liturgiczny (pasek górny; wzór: Cantio/MainWindow.xaml.cs UpdateClock/RefreshLitDay) ─────

    private static readonly Dictionary<string, string> SeasonNames = new()
    {
        ["adwent"] = "Adwent", ["boznarodzenie"] = "Boże Narodzenie", ["wielki_post"] = "Wielki Post", ["wielkanoc"] = "Wielkanoc", ["zwykly"] = "Okres Zwykły",
    };

    /// <summary>Co sekundę: HH:mm (tekst ruszany tylko przy zmianie minuty) i przeliczenie dnia po północy.</summary>
    private void UpdateClock()
    {
        var now = DateTime.Now;
        var hm = now.ToString("HH:mm");
        if (TxtClock.Text != hm) TxtClock.Text = hm;
        if (DateOnly.FromDateTime(now) != _clockDate) RefreshLitDay();
    }

    /// <summary>Dzień liturgiczny, kropka okresu, strzałka formularzy i przycisk Psalm (data/diecezja). Wyjątek nie może wysadzić zegara.</summary>
    private void RefreshLitDay()
    {
        try
        {
            var date = _clockDate = DateOnly.FromDateTime(DateTime.Now);
            var day = LiturgicalCalendarService.GetDay(date);
            TxtLitDay.Text = DiocesanCalendarService.EffectiveSetlistName(date, day, _diocese);
            var season = SeasonNames.TryGetValue(day.Group, out var sn) ? sn : day.Group;
            TxtLitSeason.Text = day.Cycle.Length > 0 ? $"{season} · rok {day.Cycle}" : season;
            LitSeasonDot.Fill = new SolidColorBrush(day.Group switch
            {
                "adwent" or "wielki_post" => Color.FromRgb(0x8e, 0x44, 0xad),
                "boznarodzenie" or "wielkanoc" => Color.FromRgb(0xe8, 0xc9, 0x7a),
                _ => Color.FromRgb(0x3d, 0x8b, 0x40),
            });
            BtnLitFormularies.IsVisible = DiocesanCalendarService.ForDate(date, _diocese).Count > 0;
            Psalm.IsVisible = _db != null && PsalmOfDay.TitleFor(date, _diocese) != null && _db.GetSettings().PsalmCategoryId > 0;
        }
        catch (Exception ex)
        {
            AppLog.Write("Linux", $"Okno operatora: dzień liturgiczny: {ex.Message}");
            Psalm.IsVisible = false;
        }
    }
}
