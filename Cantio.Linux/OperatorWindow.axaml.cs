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
using Cantio.Services.Devices;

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
    private SlideLoopGuard? _loop;          // pętla 🔁: stan i stop przy zdarzeniach sesji (Core); tu tylko timer i wygląd przycisku
    private DispatcherTimer? _loopTimer;
    private enum Ov { None, Lit, Note, Recent, Pin, Open, Dialog, File }
    private Ov _ov;                          // otwarta nakładka (jedna naraz)
    private string _noteAtOpen = "";
    private List<SetlistRow> _pinAll = [], _openAll = [];
    private Func<Task>? _onDialogYes, _onDialogNew, _onDialogNo;
    private DispatcherTimer? _screenTimer;   // odliczanie przy pytaniu o ekran projekcji
    private SettingsContext? _settings;
    private DeviceActions? _devices;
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
        WireTabs();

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
        Psalm.Click += (_, _) => Run(AddPsalmAsync);
        Toggle.Click += (_, _) => { StopLoop(); _s?.SetBlanked(!_s.ScreenBlanked); };
        PrevSlide.Click += (_, _) => { StopLoop(); Timed("klik ◀", () => _s?.PrevSlide()); };   // stop także przy no-op na skraju (jak WPF)
        NextSlide.Click += (_, _) => { StopLoop(); Timed("klik ▶", () => _s?.NextSlide()); };
        BtnLoop.Click += (_, _) => Run(ToggleLoopAsync);
        // Klik dowolnej pozycji zestawu / slajdu (także bieżącej: SelectionChanged wtedy nie przychodzi) = akcja operatora = stop pętli
        SetlistItems.AddHandler(PointerPressedEvent, (_, _) => StopLoop(), RoutingStrategies.Tunnel);
        Slides.AddHandler(PointerPressedEvent, (_, _) => StopLoop(), RoutingStrategies.Tunnel);
        SortNumber.Click += (_, _) => SetSort("number");
        SortAlpha.Click += (_, _) => SetSort("alpha");
        PinWeek.Click += (_, _) => Run(PinWeekAsync);
        PinSetlist.Click += (_, _) => Run(TogglePinAsync);
        MoveTop.Click += (_, _) => MoveActiveTo(top: true);
        MoveUp.Click += (_, _) => MoveActive(-1);
        MoveDown.Click += (_, _) => MoveActive(1);
        MoveBottom.Click += (_, _) => MoveActiveTo(top: false);
        ClearSetlist.Click += (_, _) => _s?.Clear();
        SaveSetlist.Click += (_, _) => Run(SaveAsync);
        PowerAll.Click += (_, _) => Run(() => _devices?.ToggleAllAsync() ?? Task.CompletedTask);
        BtnClose.Click += (_, _) => ShowDialog("Zamknąć okno operatora?", yes: () => { Close(); return Task.CompletedTask; }, yesPrimary: false); // Q14; Close() = jak dotychczasowe X (ten sam kod wyjścia)
        BtnLitFormularies.Click += (_, _) => Run(OpenLitAsync);
        BtnOperatorNote.Click += (_, _) => Run(OpenNoteAsync);
        BtnRecentSongs.Click += (_, _) => Run(OpenRecentAsync);
        BtnPinPermanent.Click += (_, _) => Run(OpenPinPickerAsync);
        BtnOpenSetlist.Click += (_, _) => Run(OpenSetlistPanelAsync);
        Scrim.PointerPressed += (_, e) => { CloseOverlay(); e.Handled = true; };
        PinSearch.TextChanged += (_, _) => PinList.ItemsSource = FilterPin();
        OpenSearch.TextChanged += (_, _) => OpenList.ItemsSource = FilterOpen();
        PreviewHost.SizeChanged += (_, _) => FitPreview();
        // X, Alt+F4: otwarta notatka, pole tekstowe zakładki i trwający zapis dokończone PRZED zamknięciem (Closing anulowane, potem Close() ponownie)
        Closing += (_, e) =>
        {
            if (_settings?.Admin.MaintenanceBusy == true && e.CloseReason == WindowCloseReason.WindowClosing)
            {
                e.Cancel = true;
                Say(BusyOnClose, true);
                return;
            }
            var tabText = SaveTabText();
            if (_ov != Ov.Note && _noteSave.IsCompleted && tabText.IsCompleted) return;
            // zamknięcie systemowe (Shutdown z kodem restartu/stopu, SIGTERM) nie może być wstrzymane ani zmienić kodu wyjścia: zapis tylko „na ile zdąży”
            if (e.CloseReason != WindowCloseReason.WindowClosing) { if (_ov == Ov.Note) CloseOverlay(); return; }
            e.Cancel = true;
            CloseOverlay();
            Run(async () => { await TextSavedAsync(); Close(); });
        };
        Closed += (_, _) => { Picker.Cancel(); _loopTimer?.Stop(); _loop?.Dispose(); };        Opened += (_, _) => RootGrid.Focus(); // fokus poza polami tekstowymi: strzałki i Spacja od razu prowadzą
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
            Say($"Błąd: {ex.Message}", true);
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

    public async Task AttachAsync(ProjectionSession session, DatabaseService db, OperatorHost? host, SettingsContext settings)
    {
        _s = session; _db = db; _host = host; _settings = settings;
        AttachDevices(settings);
        PinWeek.IsEnabled = host != null;
        BtnPinPermanent.IsEnabled = host != null;
        _songSort = await db.GetSettingAsync("song_sort") == "alpha" ? "alpha" : "number";
        SortNumber.Classes.Set("active", _songSort == "number");
        SortAlpha.Classes.Set("active", _songSort == "alpha");
        Preview.Attach(session, db);
        _loop = new SlideLoopGuard(session);
        _loop.Stopped += OnLoopStopped;
        session.SetlistStateChanged += Sync;
        session.SlideStateChanged += Sync;
        session.ProjectionChanged += Sync;
        await ReloadCategoriesAsync();
        await ReloadPinnedAsync();
        RefreshLitDay();
        SetNoteUnread((await OperatorNote.LoadAsync(db)).Unread);
        Body.IsEnabled = true;
        EnableTabs();
        Sync();
        await SearchAsync();
    }

    private async Task ReloadCategoriesAsync()
    {
        var selected = (Categories.SelectedItem as CatItem)?.Id;
        var cats = new List<CatItem>();
        foreach (var c in await _db!.GetCategoriesAsync()) cats.Add(new CatItem(c.Id, c.DisplayName));
        if (await _db.CountUncategorizedSongsAsync() > 0) cats.Add(new CatItem(0, "Bez kategorii"));
        _syncing = true;
        try
        {
            Categories.ItemsSource = cats;
            Categories.SelectedIndex = cats.Count > 0 ? Math.Max(0, cats.FindIndex(c => c.Id == selected)) : -1;
            SongsCategory.Text = (Categories.SelectedItem as CatItem)?.Text ?? "";
        }
        finally { _syncing = false; }
    }

    /// <summary>Po imporcie i zestawach na rok: listy od nowa. Sesji projekcji nie dotyka.</summary>
    private async Task ReloadLibraryAsync()
    {
        await ReloadCategoriesAsync();
        await ReloadPinnedAsync();
        await SearchAsync();
    }

    /// <summary>Aktualizacje z pendrive'a (ustawia Startup); null = nie ma czego pilnować.</summary>
    public UsbUpdater? Updater { get; set; }

    /// <returns>Zwolnienie nośnika po zapisie albo null, gdy trwa lub czeka aktualizacja.</returns>
    private Action? BeginUsbWrite() =>
        Updater == null ? () => { } : Updater.TryBeginWrite() ? Updater.EndWrite : null;

    private const string BusyOnClose = "Trwa operacja na bazie. Zamknij program po jej zakończeniu.";

    /// <summary>Kafelki TYDZIEŃ / STAŁE (z obchodem) i PRZYPNIJ/ODEPNIJ; woła Startup po każdej zmianie przypięć.</summary>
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
    }

    // ─── pasek urządzeń S-P / S-L / ⏻ (jak DevicesBarHost w WPF: bez urządzeń go nie ma) ─────────────────────

    private void AttachDevices(SettingsContext settings)
    {
        _devices = new DeviceActions(settings.Admin, settings.DeviceHost, () => StatusMessage.Text ?? "",
            message => Say(message, error: true));
        _devices.BusyChanged += ShowDeviceBar;
        settings.DeviceHost.DevicesChanged += () => Dispatcher.UIThread.Post(ShowDeviceBar);   // dowolny wątek
        ShowDeviceBar();
    }

    private void ShowDeviceBar()
    {
        var list = _devices!.Host.SnapshotForRemote();
        DevicesBar.IsVisible = list.Count > 0;
        // Przyciski przebudowywane tylko przy zmianie listy: odpytanie w trakcie dotyku nie może zgubić kliknięcia.
        if (!list.Select(e => e.Device.Id).SequenceEqual(DeviceButtons.Children.Select(c => (string)c.Tag!)))
        {
            DeviceButtons.Children.Clear();
            foreach (var entry in list)
            {
                var id = entry.Device.Id;
                var added = new Button { Tag = id };
                added.Classes.Add("DeviceBarBtn");
                Avalonia.Automation.AutomationProperties.SetAutomationId(added, $"DevBar{DeviceButtons.Children.Count + 1}");
                added.Click += (_, _) => Run(() => _devices.ToggleAsync(id));
                DeviceButtons.Children.Add(added);
            }
        }
        int number = 0, on = 0;
        foreach (var (device, state) in list)
        {
            var button = (Button)DeviceButtons.Children[number];
            button.Content = DeviceActions.BarLabel(device, ++number);
            button.IsEnabled = !_devices.Busy.Contains(device.Id);
            var description = $"{device.Name}: {DeviceActions.StateText(state)}";
            ToolTip.SetTip(button, description);
            Avalonia.Automation.AutomationProperties.SetName(button, description);
            SetPowerClass(button, state);
            if (state == DevicePowerState.On) on++;
        }
        var all = on == 0 ? DevicePowerState.Off : on == list.Count ? DevicePowerState.On : DevicePowerState.Unknown;
        SetPowerClass(PowerAll, all);
        PowerAll.IsEnabled = _devices.Busy.Count == 0;
        Avalonia.Automation.AutomationProperties.SetName(PowerAll, on == 0 ? "Włącz wszystkie urządzenia" : "Wyłącz wszystkie urządzenia");
    }

    private static void SetPowerClass(Button button, DevicePowerState state)
    {
        button.Classes.Set("on", state == DevicePowerState.On);
        button.Classes.Set("unknown", state == DevicePowerState.Unknown);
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
            BtnLoop.IsEnabled = SlideLoop.CanLoop(s.IsPsalm, s.Slides.Count);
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
        if (full == null || full.Verses.Count == 0) { Say($"Pieśń „{song.Title}” nie ma zwrotek.", true); return null; }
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

    /// <summary>ZAPISZ ZESTAW i Ctrl+S: jak WPF - wczytany zestaw (id != 0) pyta "Nadpisać zestaw?" (Nie / Dodaj nowy / Tak), inaczej zapis jako nowy.</summary>
    private async Task SaveAsync()
    {
        if (_s == null) return;
        var name = SaveName.Text;   // nazwa z chwili kliknięcia, nie z chwili odpowiedzi
        if (_s.LoadedSetlistId == 0) { await SaveCoreAsync(name, asNew: true); return; }
        // Odpowiedź może przyjść po zmianie zestawu (Pilot wczytał inny): wtedy zapis byłby nie tym zestawem, który wskazało pytanie
        int askedId = _s.LoadedSetlistId;
        Task Guarded(bool asNew)
        {
            if (_s.LoadedSetlistId == askedId) return SaveCoreAsync(name, asNew);
            Say("Zapis przerwany: wczytany zestaw zmienił się, zanim odpowiedziano na pytanie. Zapisz jeszcze raz.", error: true);
            return Task.CompletedTask;
        }
        ShowDialog($"Nadpisać zestaw \"{_s.LoadedSetlistName}\"?", yes: () => Guarded(false), yesPrimary: true,
            addNew: () => Guarded(true));
    }

    private async Task SaveCoreAsync(string? name, bool asNew)
    {
        if (_s == null) return;
        if (!asNew && string.IsNullOrWhiteSpace(name)) name = _s.LoadedSetlistName; // puste pole nie zmienia nazwy nadpisywanego zestawu
        await _s.SaveSetlistAsync(name, asNew);
        Say($"Zapisano zestaw „{_s.LoadedSetlistName}”.");
        await ReloadPinnedAsync();
    }

    // ─── klawisze (D6) ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Druga droga klawisza: okno projekcji oddaje swoje KeyDown tu.</summary>
    public void HandleProjectionKey(KeyEventArgs e) => e.Handled = HandleKey(e, fromProjection: true);

    /// <summary>Ctrl+Q i aktualizacja: kod "stop"; otwarta notatka zapisana przed końcem programu.</summary>
    public void Stop() => Run(async () =>
    {
        // Wyjście także po błędzie zapisu: inaczej aktualizacja zostałaby z `oczekuje` i działającym programem.
        // Czekamy, nie odmawiamy: tędy wychodzi też instalacja aktualizacji.
        if (_settings?.Admin.MaintenanceBusy == true) Say("Zamknę program po zakończeniu operacji na bazie.", true);
        while (_settings?.Admin.MaintenanceBusy == true) await Task.Delay(200);
        try { CloseOverlay(); await TextSavedAsync(); }
        finally { Exit(Startup.StopExitCode); }
    });

    // ─── aktualizacja z pendrive'a (6a): pytanie, komunikaty w nakładce i osobne pole paska stanu ──────────

    /// <summary>true = pytanie o aktualizację jest jeszcze na ekranie (każde jego zamknięcie poza „Tak" znaczy „Nie").</summary>
    public bool UpdateQuestionOpen { get; private set; }

    /// <summary>Pytanie o aktualizację nie przerywa otwartej nakładki - czeka na <see cref="OverlayClosed"/>.</summary>
    public bool IsOverlayOpen => _ov != Ov.None;

    /// <summary>Także przy zamianie nakładki na inną - słuchacz sprawdza <see cref="IsOverlayOpen"/> później.</summary>
    public event Action? OverlayClosed;

    public void AskUpdate(string text, Action yes)
    {
        ShowDialog(text, () => { yes(); return Task.CompletedTask; }, yesPrimary: false);
        UpdateQuestionOpen = true;
    }

    public void CloseUpdateQuestion()
    {
        if (UpdateQuestionOpen) CloseOverlay();
    }

    private string? _infoAfterFile;

    /// <summary>Nakładka informacyjna z jednym przyciskiem „OK". Nie przerywa wyboru pliku - czeka na jego zamknięcie.</summary>
    public void ShowInfo(string text)
    {
        if (_ov == Ov.File) { _infoAfterFile = text; return; }
        ShowDialog(text, () => Task.CompletedTask, yesPrimary: false);
        DialogYes.IsVisible = false;
        DialogNo.Content = "OK";
    }

    public void SetUpdateStatus(string? text)
    {
        UpdateStatus.Text = text ?? "";
        UpdateStatus.IsVisible = text != null;
    }

    private bool IsIn(IInputElement? f, Control box) => f is Visual v && (ReferenceEquals(v, box) || box.IsVisualAncestorOf(v));

    private bool HandleKey(KeyEventArgs e, bool fromProjection)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (ctrl && e.Key == Key.Q) { Stop(); return true; }
        if (_ov != Ov.None && e.Key == Key.Escape) { CloseOverlay(); return true; }   // Esc zamyka nakładkę (w oknie Tak/Nie = Nie), nie wygasza ekranu
        if (_ov == Ov.Dialog && e.Key is Key.Enter or Key.Space) return true;   // pytanie Tak/Nie nigdy nie dostaje odpowiedzi z Enter/Spacji
        if (Startup.Failed) { if (e.Key == Key.Escape) { Exit(Startup.StopExitCode); return true; } return false; }
        var s = _s;
        if (s == null) return false;
        var f = fromProjection ? null : FocusManager?.GetFocusedElement();
        bool inText = f is TextBox;
        if (_ov == Ov.None)   // zakładka inna niż WYŚWIETLANIE: Enter, cyfry i Ctrl+S nie mają tam czego dotyczyć
            switch (OperatorKeys.Route(_tab == OperatorTab.Show, inText, e.Key.ToString(), ctrl))
            {
                case TabKeyRoute.LeaveText: RootGrid.Focus(); return true;
                case TabKeyRoute.Swallow: return true;
            }
        if (ctrl && e.Key == Key.S) { CloseOverlay(); Run(SaveAsync); return true; }

        bool inList = f is ListBox or ListBoxItem || (f is ComboBox cb && cb.IsDropDownOpen) || f is ComboBoxItem;
        switch (e.Key)
        {
            case Key.PageDown: StopLoop(); s.NextSlide(); return true;
            case Key.PageUp: StopLoop(); s.PrevSlide(); return true;
            case Key.Escape: StopLoop(); s.SetBlanked(!s.ScreenBlanked); return true;
            case Key.Enter:
                if (_ov == Ov.Pin && IsIn(f, PinSearch)) { Run(PinPickerEnterAsync); return true; }
                if (IsIn(f, SearchTitle) || IsIn(f, SearchNumber) || IsIn(f, Songs)) { Run(AddSelectedSongAsync); return true; }
                if (IsIn(f, SetlistItems)) { ShowItem(SetlistItems.SelectedIndex); return true; }
                return f is null or Button or CheckBox; // Enter nie „klika" przycisku; ComboBox i inne kontrolki zachowują Enter
        }
        if (inText || inList) return false;
        if (_ov != Ov.None) return false;   // pod otwartą nakładką strzałki/Spacja/cyfry nie ruszają slajdów pod spodem (PageUp/PageDown tak)

        switch (e.Key)
        {
            case Key.Right or Key.Space: StopLoop(); s.NextSlide(); return true;
            case Key.Left: StopLoop(); s.PrevSlide(); return true;
            case Key.Down: StopLoop(); ShowItem(s.ActiveSetlistIndex + 1); return true;
            case Key.Up: StopLoop(); ShowItem(s.ActiveSetlistIndex - 1); return true;
            case Key.Home: StopLoop(); s.GoToSlide(0); return true;
            case >= Key.D0 and <= Key.D9 when e.KeyModifiers == KeyModifiers.None: Digit(e.Key - Key.D0); return true;
            case >= Key.NumPad0 and <= Key.NumPad9 when e.KeyModifiers == KeyModifiers.None: Digit(e.Key - Key.NumPad0); return true;
        }
        return false;
    }

    private void Digit(int digit)
    {
        if (_s == null) return;
        StopLoop();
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

    // ─── pętla slajdów 🔁 (D12/P4): stan w Core (SlideLoopGuard), tu tylko timer z odstępem loop_interval i wygląd przycisku ───

    private void StopLoop() => _loop?.Stop();

    private async Task ToggleLoopAsync()
    {
        if (_loop == null || _db == null) return;
        if (_loop.IsRunning) { _loop.Stop(); return; }
        int seconds = SlideLoop.ParseInterval(await _db.GetSettingAsync("loop_interval"));   // odczyt przed sprawdzeniem stanu sesji
        if (!_loop.TryStart()) return;   // jeden slajd / psalm / wygaszony ekran = nie ma co zapętlać
        _loopTimer ??= CreateLoopTimer();
        _loopTimer.Interval = TimeSpan.FromSeconds(seconds);
        _loopTimer.Start();
        BtnLoop.Classes.Set("looping", true);
    }

    private DispatcherTimer CreateLoopTimer()
    {
        var timer = new DispatcherTimer();
        timer.Tick += (_, _) => { try { _loop?.Step(); } catch (Exception ex) { AppLog.Write("Linux", $"Pętla slajdów: {ex.Message}"); StopLoop(); } };
        return timer;
    }

    private void OnLoopStopped()
    {
        _loopTimer?.Stop();
        BtnLoop.Classes.Set("looping", false);
    }

    // ─── nakładki (3c, P3): panele w obrębie okna, jedna naraz; zamknięcie zwraca fokus na korzeń (W10) ──────────

    private Border PanelOf(Ov kind) => kind switch
    {
        Ov.Lit => PanelLit, Ov.Note => PanelNote, Ov.Recent => PanelRecent, Ov.Pin => PanelPin, Ov.Open => PanelOpen, Ov.File => PanelFile, _ => PanelDialog,
    };

    /// <summary>Pokazuje panel: pod kotwicą (above = nad nią, alignRight = prawą krawędzią do prawej kotwicy) albo na środku okna (modal, przyciemnienie).</summary>
    private void OpenOverlay(Ov kind, Control? anchor = null, bool above = false, bool alignRight = false, bool modal = false)
    {
        StopLoop();         // otwarcie nakładki = akcja operatora
        CloseOverlay();
        _ov = kind;
        foreach (var p in new[] { PanelLit, PanelNote, PanelRecent, PanelPin, PanelOpen, PanelDialog, PanelFile }) p.IsVisible = false;
        var panel = PanelOf(kind);
        Scrim.Background = modal ? new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)) : Brushes.Transparent;
        if (anchor != null && anchor.TranslatePoint(default, RootGrid) is { } pt)
        {
            double w = anchor.Bounds.Width, h = anchor.Bounds.Height, rw = RootGrid.Bounds.Width, rh = RootGrid.Bounds.Height;
            panel.Margin = new Thickness(alignRight ? 0 : pt.X, above ? 0 : pt.Y + h, alignRight ? Math.Max(0, rw - pt.X - w) : 0, above ? Math.Max(0, rh - pt.Y) : 0);
        }
        panel.IsVisible = true;
        Overlay.IsVisible = true;
        RootGrid.Focus();   // pola Szukaj pod spodem nie biorą klawiszy; pola nakładki dostają fokus od wołającego
    }

    /// <summary>Zamyka nakładkę (no-op, gdy żadnej nie ma); notatka zapisuje się przy zamknięciu jak w WPF. Fokus wraca na korzeń okna.</summary>
    private void CloseOverlay()
    {
        var was = _ov;
        if (was == Ov.None) return;
        _ov = Ov.None;
        UpdateQuestionOpen = false;
        _screenTimer?.Stop();
        Overlay.IsVisible = false;
        foreach (var p in new[] { PanelLit, PanelNote, PanelRecent, PanelPin, PanelOpen, PanelDialog, PanelFile }) p.IsVisible = false;
        if (was == Ov.File) Picker.Cancel();
        if (was == Ov.Note && (NoteText.Text ?? "") is var text && text != _noteAtOpen) _noteSave = SaveNoteAsync(text);   // bez zmiany nic nie zapisujemy
        RootGrid.Focus();
        OverlayClosed?.Invoke();
        // Background: najpierw okno, które po wyborze pliku otworzy wołający; komunikat poczeka i na nie.
        if (_infoAfterFile != null) Dispatcher.UIThread.Post(() =>
        {
            if (_ov != Ov.None || _infoAfterFile is not { } text) return;
            _infoAfterFile = null;
            ShowInfo(text);
        }, DispatcherPriority.Background);
    }

    // 📂 wybór pliku lub folderu (5c, D5)

    /// <summary>Lista w nakładce; null = anulowano (także Esc, inna nakładka, zmiana zakładki, zamknięcie okna).
    /// <paramref name="extensions"/> z kropką, puste = każdy plik; <paramref name="folder"/> = wybiera się katalog.</summary>
    public Task<string?> PickFileAsync(string title, IReadOnlyCollection<string> extensions, bool folder = false)
    {
        OpenOverlay(Ov.File, modal: true);
        return Picker.OpenAsync(title, extensions, folder, CloseOverlay);
    }

    // ▾ formularze dnia (WPF BtnLitFormularies_Click / LitFormItem_Click)

    private Task OpenLitAsync()
    {
        if (_ov == Ov.Lit) { CloseOverlay(); return Task.CompletedTask; }   // ponowne dotknięcie przycisku zamyka (jak przełącznik w WPF)
        var day = LiturgicalCalendarService.GetDay(_clockDate);
        var rows = new List<LitFormRow> { new(day.SetlistName, day.SetlistName) };
        rows.AddRange(DiocesanCalendarService.ForDate(_clockDate, _diocese).Select(c => new LitFormRow($"{c.Tytul} · {c.RangaLabel}", c.Tytul)));
        LitFormItems.ItemsSource = rows;
        OpenOverlay(Ov.Lit, BtnLitFormularies);
        return Task.CompletedTask;
    }

    private void OnLitFormClick(object? sender, RoutedEventArgs e)
    {
        if (RowOf<LitFormRow>(sender) is { } r)
        {
            DiocesanCalendarService.SetOverride(_clockDate, r.Name);
            RefreshLitDay();   // dzień liturgiczny w pasku
        }
        CloseOverlay();
    }

    // 📝 notatka dla zmienników (Core: OperatorNote)

    private async Task OpenNoteAsync()
    {
        if (_db == null) return;
        if (_ov == Ov.Note) { CloseOverlay(); return; }
        await _noteSave;   // poprzedni zapis musi się skończyć, zanim odczytamy treść
        var (text, _) = await OperatorNote.LoadAsync(_db);
        _noteAtOpen = text;
        NoteText.Text = text;
        OpenOverlay(Ov.Note, BtnOperatorNote);
        SetNoteUnread(false);
        NoteText.Focus();
        NoteText.CaretIndex = text.Length;
        await OperatorNote.MarkOpenedAsync(_db);   // otwarcie = przeczytanie
    }

    private Task _noteSave = Task.CompletedTask;   // ostatni zapis notatki: otwarcie i zamknięcie okna czekają na niego (nic nie ginie)

    /// <summary>Zamknięcie czeka na zapis notatki i pola zakładki najwyżej 3 s — zablokowana baza nie może zablokować wyjścia w trakcie mszy.</summary>
    private async Task TextSavedAsync()
    {
        try { await Task.WhenAll(_noteSave, SaveTabText()).WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException) { AppLog.Write("Linux", "Zapis notatki lub ustawienia trwa ponad 3 s — zamykam bez czekania"); }
    }

    private async Task SaveNoteAsync(string text)
    {
        if (_db == null) return;
        try { SetNoteUnread(await OperatorNote.SaveAsync(_db, text, _noteAtOpen)); }
        catch (Exception ex)
        {
            AppLog.Write("Linux", $"Zapis notatki: {ex}");
            Say($"Błąd zapisu notatki: {ex.Message}", true);
        }
    }

    private void SetNoteUnread(bool unread) => BtnOperatorNote.Classes.Set("unread", unread);

    // 🕘 ostatnio wyświetlane

    private async Task OpenRecentAsync()
    {
        if (_db == null) return;
        if (_ov == Ov.Recent) { CloseOverlay(); return; }
        var rows = (await _db.GetRecentSongsAsync(10)).Select(s => new RecentRow(s, s.Title, s.Category?.Name ?? "Bez kategorii")).ToList();
        RecentItems.ItemsSource = rows;
        RecentEmpty.IsVisible = rows.Count == 0;
        OpenOverlay(Ov.Recent, BtnRecentSongs);
    }

    private void OnRecentClick(object? sender, RoutedEventArgs e)
    {
        if (RowOf<RecentRow>(sender) is not { } r) return;
        CloseOverlay();
        Run(() => ShowSongAsync(r.Song));   // jak WPF DisplayRecentSong: pieśń na ekran (nie do zestawu)
    }

    // „Przypnij stały" (WPF OpenPinPickerAsync: tylko zestawy bez SeasonKey i nieprzypięte); przypięcie TYLKO przez OperatorHost (P6)

    private async Task OpenPinPickerAsync()
    {
        if (_db == null || _host == null) return;
        if (_ov == Ov.Pin) { CloseOverlay(); return; }
        _pinAll = (await _db.GetAllSetlistsAsync()).Where(s => s.SeasonKey == null && !s.IsPinned)
            .OrderBy(s => s.Name, PlComparer).Select(s => new SetlistRow(s, s.Name, s.Group ?? "")).ToList();
        PinSearch.Text = "";
        PinList.ItemsSource = _pinAll;
        OpenOverlay(Ov.Pin, BtnPinPermanent, above: true);
        PinSearch.Focus();
    }

    private static readonly System.Globalization.CompareInfo PlCompareInfo = new System.Globalization.CultureInfo("pl-PL").CompareInfo;

    private List<SetlistRow> FilterPin()
    {
        var q = (PinSearch.Text ?? "").Trim();
        return q.Length == 0 ? _pinAll : _pinAll.Where(s => PlCompareInfo.IndexOf(s.Name, q, System.Globalization.CompareOptions.IgnoreCase) >= 0).ToList();
    }

    /// <summary>Enter w polu szukania: przypina wynik, gdy po filtrze został dokładnie jeden (WPF PinPickerEnter).</summary>
    private async Task PinPickerEnterAsync()
    {
        if (FilterPin() is [{ } only]) await PinFromPickerAsync(only);
    }

    private void OnPinPickClick(object? sender, RoutedEventArgs e) { if (RowOf<SetlistRow>(sender) is { } r) Run(() => PinFromPickerAsync(r)); }

    private async Task PinFromPickerAsync(SetlistRow row)
    {
        CloseOverlay();
        if (_host == null) return;
        if (!await _host.SetPinnedAsync(row.Setlist.Id, true)) Say("Tego zestawu już nie ma w bazie.", error: true);
    }

    // ⊞ Otwórz zestaw: szukaj, Otwórz (wczytaj), Dołącz (na koniec), 📌 przypnij; usuń = Wkrótce

    private async Task OpenSetlistPanelAsync()
    {
        if (_db == null) return;
        if (_ov == Ov.Open) { CloseOverlay(); return; }
        _openAll = (await _db.GetAllSetlistsAsync()).Select(s => new SetlistRow(s, s.Name, s.Group ?? "")).ToList();
        OpenSearch.Text = "";
        OpenList.ItemsSource = _openAll;
        OpenOverlay(Ov.Open, BtnOpenSetlist, alignRight: true);
        OpenSearch.Focus();
    }

    private List<SetlistRow> FilterOpen()
    {
        var q = (OpenSearch.Text ?? "").Trim();
        return q.Length == 0 ? _openAll : _openAll.Where(s => PlCompareInfo.IndexOf(s.Name, q, System.Globalization.CompareOptions.IgnoreCase) >= 0).ToList();
    }

    private void OnOpenLoadClick(object? sender, RoutedEventArgs e)
    {
        if (RowOf<SetlistRow>(sender) is not { } r || _s == null) return;
        CloseOverlay();
        Run(() => _s.OpenSetlistAsync(r.Setlist));
    }

    private void OnOpenAppendClick(object? sender, RoutedEventArgs e)
    {
        if (RowOf<SetlistRow>(sender) is not { } r || _s == null) return;
        CloseOverlay();
        Run(async () => { if (!await _s.AppendSetlistAsync(r.Setlist.Id)) Say("Tego zestawu już nie ma w bazie.", error: true); });
    }

    /// <summary>WPF: pinezka nie zamyka listy; po przypięciu wiersz zostaje.</summary>
    private void OnOpenPinClick(object? sender, RoutedEventArgs e)
    {
        if (RowOf<SetlistRow>(sender) is not { } r || _host == null) return;
        Run(async () => { if (!await _host.SetPinnedAsync(r.Setlist.Id, true)) Say("Tego zestawu już nie ma w bazie.", error: true); });
    }

    // okno Tak/Nie: Enter go nie zatwierdza (przyciski bez fokusu, HandleKey), Esc = Nie

    private void ShowDialog(string text, Func<Task> yes, bool yesPrimary, Func<Task>? addNew = null, Func<Task>? no = null)
    {
        DialogText.Text = text;
        _onDialogYes = yes; _onDialogNew = addNew; _onDialogNo = no;
        DialogYes.IsVisible = true;
        DialogNo.Content = "Nie";
        DialogNew.IsVisible = addNew != null;
        DialogYes.Classes.Set("primary", yesPrimary);
        DialogNo.Classes.Set("primary", !yesPrimary);   // domyślna odpowiedź wyróżniona akcentem (zamknięcie: Nie; nadpisanie: Tak jak w WPF)
        OpenOverlay(Ov.Dialog, modal: true);
    }

    /// <summary>Próba ekranu projekcji: „Tak" zostawia, „Nie" cofa od razu; pytanie znika, gdy próbę zakończy telefon albo czas.
    /// Zamknięcie inaczej (Esc, klik obok) nie odpowiada - wtedy ekran wraca sam po czasie.</summary>
    private void AskScreen(Func<Task> yes, Func<Task> no, Func<bool> pending)
    {
        var end = DateTime.UtcNow.AddSeconds(SystemSettingsTrial.DefaultSeconds);
        string Question() => "Widzisz obraz na właściwym ekranie?\n\n" +
            $"Bez odpowiedzi za {Math.Max(0, (int)Math.Ceiling((end - DateTime.UtcNow).TotalSeconds))} s wróci poprzedni ekran.";
        ShowDialog(Question(), yes, yesPrimary: true, no: no);
        _screenTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _screenTimer.Tick += (_, _) => { if (!pending()) CloseOverlay(); else DialogText.Text = Question(); };
        _screenTimer.Start();
    }

    private void OnDialogNoClick(object? sender, RoutedEventArgs e) { var a = _onDialogNo; CloseOverlay(); if (a != null) Run(a); }
    private void OnDialogYesClick(object? sender, RoutedEventArgs e) { var a = _onDialogYes; CloseOverlay(); if (a != null) Run(a); }
    private void OnDialogNewClick(object? sender, RoutedEventArgs e) { var a = _onDialogNew; CloseOverlay(); if (a != null) Run(a); }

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
