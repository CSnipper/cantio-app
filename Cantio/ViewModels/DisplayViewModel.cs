using Cantio.Helpers;
using Cantio.Models;
using Cantio.Services;
using Cantio.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace Cantio.ViewModels;

public partial class DisplayViewModel : ObservableObject, IPilotSession
{
    private readonly DatabaseService _db;
    private readonly ProjectionViewModel _projection;
    private readonly ShortcutService _shortcuts;
    private ProjectionWindow? _projectionWindow;
    private CancellationTokenSource _searchCts = new();

    public ProjectionViewModel Projection => _projection;

    // Dialog confirmation — set from code-behind to avoid MessageBox in VM
    public Func<string, bool>? ConfirmRequested { get; set; }
    private bool Confirm(string message) => ConfirmRequested?.Invoke(message) ?? false;

    /// <summary>
    /// Czy wolno zatrzymać aplikację modalnym oknem. W trybie serwerowym mini PC nie ma ani
    /// klawiatury, ani operatora, a projekcja jest <c>Topmost</c> — dialog schowałby się pod nią
    /// i zawiesił program na dobre. Wtedy operację po prostu odmawiamy (nic destrukcyjnego
    /// bez potwierdzenia) i zostawiamy ślad w logu.
    /// </summary>
    private static bool CanPrompt(string what)
    {
        if (AppModeRules.CanShowBlockingDialog(AppMode.Current)) return true;
        AppLog.Write("UI", $"Tryb serwerowy — pominięto pytanie „{what}”, operacja odrzucona.");
        return false;
    }

    /// <summary>Właściciel okien dialogowych — bez niego modal potrafi wylądować za projekcją.</summary>
    private static Window? DialogOwner
    {
        get
        {
            var main = Application.Current?.MainWindow;
            var w = Application.Current?.Windows.OfType<Window>().FirstOrDefault(x => x.IsActive && main != null && x.Owner == main) ?? main;
            return w is { IsVisible: true } ? w : null;
        }
    }

    private static MessageBoxResult Ask(string msg, string caption, MessageBoxButton buttons, MessageBoxImage icon) =>
        DialogOwner is { } owner
            ? MessageBox.Show(owner, msg, caption, buttons, icon)
            : MessageBox.Show(msg, caption, buttons, icon);

    public DisplayViewModel(DatabaseService db, ProjectionViewModel projection, ShortcutService shortcuts)
    {
        _db = db;
        _projection = projection;
        _shortcuts = shortcuts;
        // SetlistItems nie ma publicznego settera (jedna instancja), więc jedno podpięcie wystarcza.
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CurrentSlideIndex) or nameof(ScreenBlanked) or nameof(SlideList))
                SlideStateChanged?.Invoke();
            // Tożsamość zestawu potrafi się zmienić BEZ zmiany pozycji („zapisz jako", nadpisanie pod nową nazwą, odczepienie skasowanego rekordu) — wtedy CollectionChanged nie leci i Pilot zostałby ze starym setlistId.
            if (e.PropertyName is nameof(LoadedSetlistId) or nameof(LoadedSetlistName) or nameof(SelectedSetlistItem))
                SetlistStateChanged?.Invoke();
        };
        SetlistItems.CollectionChanged += (_, _) => SetlistStateChanged?.Invoke();
        _ = LoadCategoriesAsync().ContinueWith(
            t => System.Diagnostics.Debug.WriteLine($"[DisplayViewModel] LoadCategoriesAsync: {t.Exception}"),
            TaskContinuationOptions.OnlyOnFaulted);
        _ = LoadPinnedSetlistsAsync().ContinueWith(
            t => System.Diagnostics.Debug.WriteLine($"[DisplayViewModel] LoadPinnedSetlistsAsync: {t.Exception}"),
            TaskContinuationOptions.OnlyOnFaulted);
        _ = LoadSetlistGroupsAsync().ContinueWith(
            t => System.Diagnostics.Debug.WriteLine($"[DisplayViewModel] LoadSetlistGroupsAsync: {t.Exception}"),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    // ─── IPilotSession: to samo, co wcześniej woływał MainWindow z komend Pilota ───
    public event Action? SlideStateChanged;
    public event Action? SetlistStateChanged;

    void IPilotSession.NextSlide() => NextSlideCommand.Execute(null);
    void IPilotSession.PrevSlide() => PrevSlideCommand.Execute(null);
    void IPilotSession.ToggleBlank() => ToggleBlankCommand.Execute(null);
    void IPilotSession.GoToSlide(int index) => CurrentSlideIndex = index;
    void IPilotSession.ShowSetlistItem(int index) => DisplaySetlistItemCommand.Execute(SetlistItems[index]);

    IReadOnlyList<Slide> IPilotSession.Slides => SlideList;
    // Źródło tytułu bez zmian względem dawnego MainWindow (SelectedSong, nie wczytane slajdy).
    string IPilotSession.Title => SelectedSong?.Title ?? "";
    IReadOnlyList<SetlistItem> IPilotSession.SetlistItems => SetlistItems;
    int IPilotSession.ActiveSetlistIndex
        => SelectedSetlistItem != null ? SetlistItems.IndexOf(SelectedSetlistItem) : -1;

    public async Task InitializeAsync()
    {
        SongSortMode = await _db.GetSettingAsync("song_sort") ?? "number";
        LoopIntervalSeconds = SlideLoop.ParseInterval(await _db.GetSettingAsync("loop_interval"));
        await LoadCategoriesAsync();
        await OpenProjectionWindowAsync();

        var loadLast = await _db.GetSettingAsync("load_last_setlist");
        if (loadLast == "1")
        {
            var lastId = await _db.GetSettingAsync("last_setlist_id");
            if (int.TryParse(lastId, out var id))
            {
                var setlist = await _db.GetSetlistWithItemsAsync(id);
                if (setlist != null) await LoadPinnedSetlistAsync(setlist);
            }
        }
    }

    public void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        => HandleKey(e.Key, e.KeyboardDevice.Modifiers);

    [RelayCommand]
    private void ToggleBlank()
    {
        StopLoop(); // wygaszenie/pokazanie ekranu = akcja operatora
        ScreenBlanked = !ScreenBlanked;
        _projection.SetBlanked(ScreenBlanked);
    }

    // ─── Pętla slajdów („tryb przed mszą") ────────────────────────────────────
    // Automatyczne przewijanie slajdów aktualnego elementu w kółko, dla ludzi wchodzących
    // do kościoła (czytania, ogłoszenia). KAŻDA akcja operatora natychmiast przerywa pętlę.
    //
    // Przerywanie jest realizowane jednym punktem: OnCurrentSlideIndexChanged wywołuje StopLoop(),
    // chyba że zmiana pochodzi z tyknięcia timera (_loopAdvancing). Pokrywa to ◄ ►, skok cyfrowy,
    // Home, zmianę pieśni/pozycji zestawu, kliknięcie zwrotki, przebudowę slajdów po edycji
    // oraz komendy pilota (Goto ustawia CurrentSlideIndex wprost).
    // Dodatkowo StopLoop() wołamy tam, gdzie akcja operatora NIE zmienia indeksu slajdu:
    // ToggleBlank, wejście w edytory, element-obrazek, oraz no-op ◄ ► / ↑ ↓ na skraju zestawu.

    private DispatcherTimer? _loopTimer;
    private bool _loopAdvancing;

    [ObservableProperty] private bool _isLooping;

    [ObservableProperty] private int _loopIntervalSeconds = SlideLoop.DefaultIntervalSeconds;

    /// <summary>
    /// Pętla ma sens tylko gdy jest co przewijać i gdy projektor faktycznie pokazuje bieżący slajd.
    /// W trybie psalm projektor trzyma refren, a zwrotki widzi wyłącznie operator — automatyczne
    /// przewijanie nic by tam nie zmieniło na ekranie, za to zabrałoby operatorowi podgląd.
    /// </summary>
    public bool CanLoop => SlideLoop.CanLoop(IsPsalmMode, _slides.Count);

    partial void OnIsPsalmModeChanged(bool value)
    {
        StopLoop();
        OnPropertyChanged(nameof(CanLoop));
    }

    partial void OnLoopIntervalSecondsChanged(int value)
    {
        if (_loopTimer != null) _loopTimer.Interval = TimeSpan.FromSeconds(SlideLoop.ClampInterval(value));
    }

    [RelayCommand]
    private void ToggleLoop()
    {
        if (IsLooping) { StopLoop(); return; }
        // brak elementu / jeden slajd / tryb psalm / wygaszony ekran → nie ma co zapętlać
        if (!SlideLoop.CanStart(IsPsalmMode, _slides.Count, ScreenBlanked)) return;
        _loopTimer ??= CreateLoopTimer();
        _loopTimer.Interval = TimeSpan.FromSeconds(SlideLoop.ClampInterval(LoopIntervalSeconds));
        IsLooping = true;
        _loopTimer.Start();
    }

    private DispatcherTimer CreateLoopTimer()
    {
        var timer = new DispatcherTimer();
        timer.Tick += (_, _) => LoopTick();
        return timer;
    }

    private void LoopTick()
    {
        if (!IsLooping) return;
        int next = SlideLoop.NextIndex(CurrentSlideIndex, _slides.Count);
        if (next < 0) { StopLoop(); return; }
        _loopAdvancing = true;
        try { GoToSlide(next); }
        finally { _loopAdvancing = false; }
    }

    /// <summary>Zatrzymuje pętlę; bezpieczne do wielokrotnego wywołania. Publiczne — woła je też okno przy zamykaniu.</summary>
    public void StopLoop()
    {
        _loopTimer?.Stop();
        IsLooping = false;
    }

    // Kategorie

    [ObservableProperty] private ObservableCollection<Category> _categories = [];
    [ObservableProperty] private Category? _selectedCategory;
    [ObservableProperty] private CategoryEditorItem? _selectedCategoryItem;

    /// <summary>true = lista PIEŚNI pokazuje pieśni bez kategorii (wirtualna pozycja na liście).</summary>
    private bool _showingUncategorized;

    partial void OnSelectedCategoryChanged(Category? value)
    {
        if (value != null) { _showingUncategorized = false; _ = LoadSongsAsync(value.Id); }
    }

    partial void OnSelectedCategoryItemChanged(CategoryEditorItem? value)
    {
        if (value == null || value.IsEditing || value.Id == 0) return;
        if (value.IsVirtual)
        {
            // „Bez kategorii" zachowuje się jak zwykła kategoria, tylko nie ma rekordu w bazie
            SelectedCategory = null;
            _showingUncategorized = true;
            _ = LoadSongsAsync(CategoryEditorItem.UncategorizedId);
            return;
        }
        var cat = Categories.FirstOrDefault(c => c.Id == value.Id);
        if (cat != null) SelectedCategory = cat;
    }

    // Pieśni

    [ObservableProperty] private ObservableCollection<Song> _songs = [];

    /// <summary>
    /// Lista PIEŚNI pokazuje nazwę kategorii pod tytułem — tylko dla wyników wyszukiwania
    /// (mieszają kategorie). W widoku jednej kategorii byłaby to ta sama nazwa w każdym wierszu.
    /// Ustawiana RAZEM z <see cref="Songs"/> w obu miejscach, które je ładują.
    /// </summary>
    [ObservableProperty] private bool _showSongCategory;
    [ObservableProperty] private Song? _selectedSong;
    [ObservableProperty] private string _searchText = string.Empty;


    [ObservableProperty] private Verse? _selectedVerse;

    [ObservableProperty] private bool _isPsalmMode = false;
    [ObservableProperty] private Slide? _projectedSlide;

    partial void OnCurrentSlideIndexChanged(int value)
    {
        // Wspólny punkt przerwania pętli: każda zmiana slajdu spoza timera = akcja operatora
        if (!_loopAdvancing) StopLoop();
        if (value < 0 || value >= _slides.Count) return;
        var slide = _slides[value];
        if (slide.IsImageSlide)
        {
            _projection.ClearOperatorSlide();
            ProjectedSlide = slide;
            _projection.SetImageSlide(slide.ImagePath!);
            return;
        }
        if ((IsPsalmMode && slide.VerseType != "c") || slide.VerseType == "p" || slide.IsPreviewOnlySlide)
        {
            // Psalm verse / prywatna zwrotka / pełna preview-only: operator widzi treść, projektor trzyma poprzedni slajd
            _projection.SetOperatorSlide(slide);
        }
        else if (slide.HasPreviewOnlyContent)
        {
            // Częściowa preview-only: projektor widzi stripped tekst, operator widzi hint
            ProjectedSlide = slide;
            _projection.SetSlide(slide);
            _projection.SetOperatorOverride(slide.OperatorText, slide.OperatorFontSize);
        }
        else
        {
            _projection.ClearOperatorSlide();
            ProjectedSlide = slide;
            _projection.SetSlide(slide);
        }
    }

    partial void OnSelectedSongChanged(Song? value)
    {
        // Ładowanie tylko na jawne polecenie (dwuklik / ikona oka), nie na samo zaznaczenie
    }

    partial void OnSearchTextChanged(string value)
    {
        _ = RunDebouncedSearchAsync(value);
    }

    [RelayCommand]
    private void MoveToTop()
    {
        if (SelectedSetlistItem == null) return;
        var idx = SetlistItems.IndexOf(SelectedSetlistItem);
        if (idx <= 0) return;
        SetlistItems.Move(idx, 0);
    }

    [RelayCommand]
    private void MoveUp()
    {
        if (SelectedSetlistItem == null) return;
        var idx = SetlistItems.IndexOf(SelectedSetlistItem);
        if (idx <= 0) return;
        SetlistItems.Move(idx, idx - 1);
    }

    [RelayCommand]
    private void MoveDown()
    {
        if (SelectedSetlistItem == null) return;
        var idx = SetlistItems.IndexOf(SelectedSetlistItem);
        if (idx < 0 || idx >= SetlistItems.Count - 1) return;
        SetlistItems.Move(idx, idx + 1);
    }

    [RelayCommand]
    private void MoveToBottom()
    {
        if (SelectedSetlistItem == null) return;
        var idx = SetlistItems.IndexOf(SelectedSetlistItem);
        if (idx < 0 || idx >= SetlistItems.Count - 1) return;
        SetlistItems.Move(idx, SetlistItems.Count - 1);
    }

    // Zwrotki / Slajdy

    [ObservableProperty] private ObservableCollection<Verse> _verses = [];

    private List<Slide> _slides = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentSlideText))]
    [NotifyPropertyChangedFor(nameof(SlideInfo))]
    [NotifyPropertyChangedFor(nameof(CanGoPrev))]
    [NotifyPropertyChangedFor(nameof(CanGoNext))]
    private int _currentSlideIndex = -1;

    public string CurrentSlideText => CurrentSlideIndex >= 0 && CurrentSlideIndex < _slides.Count
        ? _slides[CurrentSlideIndex].Text : string.Empty;

    public string SlideInfo => _slides.Count > 0 && CurrentSlideIndex >= 0
        ? $"{CurrentSlideIndex + 1} / {_slides.Count}" : string.Empty;

    public bool CanGoPrev => CurrentSlideIndex > 0;
    public bool CanGoNext => CurrentSlideIndex < _slides.Count - 1;

    // Zestaw

    private int _loadedSetlistId;
    private string _loadedSetlistName = string.Empty;

    /// <summary>
    /// JEDYNE miejsce zmieniające tożsamość bieżącej listy (id + nazwa rekordu w bazie).
    ///
    /// Powód, dla którego to nie jest zwykłe przypisanie: tożsamość potrafi się zmienić BEZ zmiany
    /// pozycji zestawu („zapisz jako", nadpisanie pod nową nazwą, odczepienie skasowanego rekordu),
    /// a `SetlistItems.CollectionChanged` — jedyny sygnał, po którym `MainWindow` rozgłaszał `setlist`
    /// — wtedy nie leci. Pilot zostawał wtedy ze starym (albo żadnym) `setlistId` i przy „Zapisz"
    /// proponował nadpisanie cudzego zestawu. Zgłoszenie `LoadedSetlistId` przez `PropertyChanged`
    /// daje oknu punkt zaczepienia na jawny broadcast.
    /// </summary>
    private void SetLoadedSetlist(int id, string? name)
    {
        var newName = name ?? string.Empty;
        if (_loadedSetlistId == id && _loadedSetlistName == newName) return;
        _loadedSetlistId = id;
        _loadedSetlistName = newName;
        OnPropertyChanged(nameof(LoadedSetlistId));
        OnPropertyChanged(nameof(LoadedSetlistName));
    }

    /// <summary>
    /// Pozycje zestawu. INSTANCJA KOLEKCJI NIGDY SIĘ NIE ZMIENIA (brak settera) — MainWindow podpina
    /// się do `CollectionChanged` raz przy starcie, żeby rozgłaszać zmiany do Pilotów; podmiana kolekcji
    /// osierociłaby tego obserwatora i zmiany po wczytaniu zestawu przestałyby lecieć do telefonów.
    /// Wczytując zestaw używaj <see cref="ReplaceSetlistItems"/>.
    /// </summary>
    public ObservableCollection<SetlistItem> SetlistItems { get; } = [];

    /// <summary>Podmienia ZAWARTOŚĆ kolekcji, zachowując jej instancję (i wszystkich obserwatorów).</summary>
    private void ReplaceSetlistItems(IEnumerable<SetlistItem> items)
    {
        SetlistItems.Clear();
        foreach (var item in items) SetlistItems.Add(item);
    }

    [ObservableProperty] private string _setlistName = string.Empty;
    [ObservableProperty] private string _setlistGroup = string.Empty;
    [ObservableProperty] private ObservableCollection<string> _setlistGroups = [];
    [ObservableProperty] private ObservableCollection<Setlist> _pinnedSetlists = [];
    [ObservableProperty] private bool _isCurrentSetlistPinned;
    // Dwie listy kolumny PRZYPIĘTE: tygodniowe (Setlist.IsWeekly) i stałe; odświeżane razem z PinnedSetlists.
    [ObservableProperty] private ObservableCollection<Setlist> _pinnedWeekly = [];
    [ObservableProperty] private ObservableCollection<Setlist> _pinnedPermanent = [];

    // Wybór zestawu do „Przypnij stały": tylko niepodpięte i bez SeasonKey
    [ObservableProperty] private bool _isPinPickerOpen;
    [ObservableProperty] private string _pinPickerText = string.Empty;
    [ObservableProperty] private ObservableCollection<Setlist> _pinPickerItems = [];
    private List<Setlist> _pinPickerAll = [];

    private static readonly System.Globalization.CompareInfo PlCompareInfo = new System.Globalization.CultureInfo("pl-PL").CompareInfo;
    private long _pinPickerClosedAt;

    partial void OnIsPinPickerOpenChanged(bool value) { if (!value) _pinPickerClosedAt = Environment.TickCount64; }

    partial void OnPinPickerTextChanged(string value)
    {
        var q = value.Trim();
        PinPickerItems = new ObservableCollection<Setlist>(
            string.IsNullOrEmpty(q)
                ? _pinPickerAll
                : _pinPickerAll.Where(s => PlCompareInfo.IndexOf(s.Name, q, System.Globalization.CompareOptions.IgnoreCase) >= 0));
    }

    [RelayCommand]
    private async Task OpenPinPickerAsync()
    {
        if (IsPinPickerOpen) { IsPinPickerOpen = false; return; }
        // Klik w przycisk przy otwartym popupie: StaysOpen=False zamknął go chwilę wcześniej — nie otwieraj z powrotem
        if (Environment.TickCount64 - _pinPickerClosedAt < 400) return;
        try
        {
            _pinPickerAll = (await _db.GetAllSetlistsAsync())
                .Where(s => s.SeasonKey == null && !s.IsPinned)
                .OrderBy(s => s.Name, PlComparer).ToList();
            PinPickerText = string.Empty;
            PinPickerItems = new ObservableCollection<Setlist>(_pinPickerAll);
            IsPinPickerOpen = true;
        }
        catch (Exception ex) { AppLog.Write("UI", $"Lista do Przypnij stały: {ex.Message}"); }
    }

    /// <summary>Enter w polu szukania: przypina wynik, gdy po filtrze został dokładnie jeden.</summary>
    public void PinPickerEnter()
    {
        if (PinPickerItems.Count == 1) PinFromPickerCommand.Execute(PinPickerItems[0]);
    }

    [RelayCommand]
    private async Task PinFromPicker(Setlist setlist)
    {
        IsPinPickerOpen = false;
        try { await PinSetlistFromSearch(setlist); }
        catch (Exception ex) { AppLog.Write("UI", $"Przypięcie stałego: {ex.Message}"); }
    }

    // Wyszukiwarka zestawów

    [ObservableProperty] private bool _isSetlistSearchOpen;
    [ObservableProperty] private string _setlistSearchText = string.Empty;
    [ObservableProperty] private ObservableCollection<Setlist> _filteredSetlists = [];

    private List<Setlist> _allSetlists = [];

    partial void OnSetlistSearchTextChanged(string value)
    {
        var q = value.Trim().ToLowerInvariant();
        FilteredSetlists = new ObservableCollection<Setlist>(
            string.IsNullOrEmpty(q)
                ? _allSetlists
                : _allSetlists.Where(s => s.Name.ToLowerInvariant().Contains(q)));
    }

    [RelayCommand]
    private async Task OpenSetlistSearchAsync()
    {
        if (IsSetlistSearchOpen) { IsSetlistSearchOpen = false; return; }
        _allSetlists = await _db.GetAllSetlistsAsync();
        SetlistSearchText = string.Empty;
        FilteredSetlists = new ObservableCollection<Setlist>(_allSetlists);
        IsSetlistSearchOpen = true;
    }

    [RelayCommand]
    private async Task LoadSetlistFromSearchAsync(Setlist setlist)
    {
        IsSetlistSearchOpen = false;
        await LoadPinnedSetlistAsync(setlist);
    }

    [RelayCommand]
    private async Task AppendSetlistFromSearchAsync(Setlist setlist)
    {
        IsSetlistSearchOpen = false;
        var full = await _db.GetSetlistWithItemsAsync(setlist.Id);
        if (full == null) return;
        foreach (var item in full.Items)
            SetlistItems.Add(item);
        for (int i = 0; i < SetlistItems.Count; i++) SetlistItems[i].Position = i + 1;
    }

    [RelayCommand]
    private async Task DeleteSetlistFromSearchAsync(Setlist setlist)
    {
        if (!CanPrompt("Usuń zestaw")) return;
        if (Ask($"Usunąć zestaw \"{setlist.Name}\"?",
                "Cantio", MessageBoxButton.YesNo, MessageBoxImage.Warning)
            != MessageBoxResult.Yes) return;
        await _db.DeleteSetlistAsync(setlist.Id);
        FilteredSetlists.Remove(setlist);
    }

    // Edytor zwrotek inline

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenInlineEditor))]
    private bool _isInlineEditorOpen;

    public bool CanOpenInlineEditor => !IsInlineEditorOpen;

    [ObservableProperty] private string _inlineEditorTitle = string.Empty;
    [ObservableProperty] private string _inlineEditorNotes = string.Empty;
    [ObservableProperty] private string _inlineEditorFontSize = string.Empty;
    [ObservableProperty] private bool _inlineEditorFontSizeHard;
    [ObservableProperty] private ObservableCollection<EditableVerse> _editableVerses = [];

    [RelayCommand]
    private async Task OpenFullEditorFromSetlist(SetlistItem item)
    {
        if (item.SongId == null) return;
        var song = await _db.GetSongWithVersesAsync(item.SongId.Value);
        if (song != null) await EditSongAsync(song);
    }

    private SetlistItem? _inlineEditItem;
    private int _inlineEditIndex = -1;

    [RelayCommand]
    private async Task OpenInlineEditorAsync(SetlistItem item)
    {
        StopLoop(); // wejście w edycję = akcja operatora
        if (!item.SongId.HasValue) return;
        var song = await _db.GetSongWithVersesAsync(item.SongId.Value);
        if (song == null) return;
        InlineEditorTitle = song.Title;
        InlineEditorNotes = item.Notes ?? string.Empty;
        InlineEditorFontSize = song.FontSizeOverride.HasValue
            ? song.FontSizeOverride.Value.ToString("0")
            : string.Empty;
        InlineEditorFontSizeHard = song.FontSizeOverride.HasValue;
        var verses = song.Verses.OrderBy(v => v.Position).ToList();
        var counts = new Dictionary<string, int>();
        EditableVerses = new ObservableCollection<EditableVerse>(
            verses.Select(v =>
            {
                counts[v.Type] = counts.GetValueOrDefault(v.Type) + 1;
                var label = v.Type switch
                {
                    "c" => counts[v.Type] == 1 ? "Refren" : $"Refren {counts[v.Type]}",
                    "b" => counts[v.Type] == 1 ? "Bridge" : $"Bridge {counts[v.Type]}",
                    "img" => "Obrazek",
                    _ => $"Zwrotka {counts[v.Type]}"
                };
                return new EditableVerse { Id = v.Id, Type = v.Type, Label = label, Text = v.Text, ImagePath = v.ImagePath, BackgroundImagePath = v.BackgroundImagePath };
            }));
        _inlineEditItem = item;
        _inlineEditIndex = SetlistItems.IndexOf(item);
        IsInlineEditorOpen = true;
    }

    [RelayCommand]
    private void MoveEditableVerseUp(EditableVerse verse)
    {
        var idx = EditableVerses.IndexOf(verse);
        if (idx <= 0) return;
        EditableVerses.Move(idx, idx - 1);
    }

    [RelayCommand]
    private void MoveEditableVerseDown(EditableVerse verse)
    {
        var idx = EditableVerses.IndexOf(verse);
        if (idx < 0 || idx >= EditableVerses.Count - 1) return;
        EditableVerses.Move(idx, idx + 1);
    }

    [RelayCommand]
    private async Task SaveInlineEditAsync()
    {
        await _db.SaveVerseTextsAsync(EditableVerses.Select(ev => (ev.Id, ev.Text, ev.ImagePath, ev.BackgroundImagePath)));

        var order = EditableVerses.Select((ev, i) => (ev.Id, i));
        await _db.SaveVerseOrderAsync(order);

        // Pozycja, dla której otwarto edytor — SelectedSetlistItem mógł się w międzyczasie zmienić
        var target = _inlineEditItem;
        var targetIndex = _inlineEditIndex;
        _inlineEditItem = null;
        _inlineEditIndex = -1;
        var editedSongId = target?.SongId; // pieśń (nie pozycja) zapisuje się zawsze
        // Pozycji nie ma już w zestawie (przeładowanie) — szukamy tej samej (indeks + pieśń); brak = nie zapisujemy uwag
        if (target != null && !SetlistItems.Contains(target))
            target = targetIndex >= 0 && targetIndex < SetlistItems.Count
                && SetlistItems[targetIndex].SongId == target.SongId
                ? SetlistItems[targetIndex] : null;

        // Refresh the song in the setlist item so changes are visible immediately
        if (target?.Song != null)
        {
            var refreshed = await _db.GetSongWithVersesAsync(target.Song.Id);
            if (refreshed != null) target.Song = refreshed;
        }

        if (target != null)
        {
            var trimmed = InlineEditorNotes.Trim();
            var notes = string.IsNullOrEmpty(trimmed) ? null : trimmed;
            await _db.SaveSetlistItemNotesAsync(target.Id, notes);
            target.Notes = notes;
        }

        if (editedSongId.HasValue)
        {
            double? fontOverride = InlineEditorFontSizeHard
                && double.TryParse(InlineEditorFontSize.Trim(), out var fs) && fs >= 8
                ? fs : null;
            await _db.SaveSongFontSizeOverrideAsync(editedSongId.Value, fontOverride);
            if (SelectedSong?.Id == editedSongId.Value)
                SelectedSong.FontSizeOverride = fontOverride;
            if (_loadedSongId == editedSongId.Value)
                _loadedFontSizeOverride = fontOverride;
        }

        IsInlineEditorOpen = false;

        // Edytowana pieśń jest na ekranie — przeładuj z DB i pokaż poprawkę OD RAZU (operator poprawia
        // po wykonaniu zwrotki i musi zobaczyć efekt), zostając na tej samej zwrotce (kotwica).
        if (editedSongId.HasValue && _loadedSongId == editedSongId.Value)
            await LoadVersesAsync(editedSongId.Value, keepPosition: true);
        else
            RebuildSlides();
    }

    [RelayCommand]
    private void CancelInlineEdit()
    {
        IsInlineEditorOpen = false;
        EditableVerses = [];
        _inlineEditItem = null;
        _inlineEditIndex = -1;
    }

    [RelayCommand]
    private void PickVerseBackground(EditableVerse verse)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Obrazy|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.webp",
            Title = "Wybierz tło zwrotki"
        };
        if (dlg.ShowDialog() == true)
            verse.BackgroundImagePath = dlg.FileName;
    }

    [RelayCommand]
    private static void ClearVerseBackground(EditableVerse verse) =>
        verse.BackgroundImagePath = null;

    // Tryb edycji pieśni

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNormalMode))]
    private bool _isEditMode = false;

    public bool IsNormalMode => !IsEditMode;

    [ObservableProperty] private bool _isEditDirty = false;

    // Edytowana pieśń
    private Song? _editingSong;
    [ObservableProperty] private string _editTitle = string.Empty;
    [ObservableProperty] private string _editNumber = string.Empty;
    [ObservableProperty] private Category? _editCategory;
    [ObservableProperty] private ObservableCollection<VerseEditorItem> _editingVerses = [];
    [ObservableProperty] private ObservableCollection<PlayOrderEntry> _editPlayOrder = [];
    [ObservableProperty] private VerseEditorItem? _selectedPlayOrderAddVerse;

    /// <summary>
    /// Popup „Kolejność odtwarzania" w pełnym edytorze. Zamyka się sam przy każdym wejściu
    /// i wyjściu z edytora (inaczej wisiałby nad listą pieśni albo nad następną pieśnią);
    /// resztę przypadków (Esc, ukrycie zakładki, dezaktywacja okna) domyka MainWindow.
    /// </summary>
    [ObservableProperty] private bool _isPlayOrderPopupOpen;

    partial void OnIsEditModeChanged(bool value) => IsPlayOrderPopupOpen = false;

    [RelayCommand]
    private void TogglePlayOrderPopup() => IsPlayOrderPopupOpen = !IsPlayOrderPopupOpen;

    [RelayCommand]
    private void ClosePlayOrderPopup() => IsPlayOrderPopupOpen = false;

    /// <summary>
    /// Kategoria wybrana przez operatora w edytorze — JEDYNE źródło prawdy przy zapisie.
    /// <see cref="EditCategory"/> jest tylko stanem kontrolki: ComboBox ma
    /// <c>ItemsSource="{Binding Categories}"</c>, więc każda podmiana INSTANCJI kolekcji
    /// (a robi ją <see cref="LoadCategoriesAsync"/>, wołane m.in. po KAŻDEJ komendzie kategorii
    /// i KAŻDYM <c>song_create/update/delete</c> z tabletu) każe WPF wpisać tam null.
    /// Do v1.62 kończyło się to naruszeniem FK — głośno; po przejściu <c>Song.CategoryId</c>
    /// na nullable pieśń CICHO traciłaby kategorię przy zapisie.
    /// </summary>
    private int? _editCategoryId;

    /// <summary>true = trwa przeładowanie listy kategorii; zmiany EditCategory nie są wtedy edycją.</summary>
    private bool _reloadingCategories;

    partial void OnEditTitleChanged(string v) => IsEditDirty = true;
    partial void OnEditNumberChanged(string v) => IsEditDirty = true;

    partial void OnEditCategoryChanged(Category? v)
    {
        // ComboBox kategorii NIE ma pozycji „bez kategorii", więc null NIGDY nie jest wyborem
        // operatora — to zawsze WPF czyszczący SelectedItem. Zapamiętujemy wyłącznie wybory
        // rzeczywiste; odczepienie od kategorii następuje jedną drogą: kategoria zniknęła z bazy
        // (obsłużone w LoadCategoriesAsync).
        if (v != null) _editCategoryId = v.Id;
        if (!_reloadingCategories) IsEditDirty = true;
    }

    // Kategorie z inline edit (shared z song edit mode i display)
    [ObservableProperty] private ObservableCollection<CategoryEditorItem> _categoryItems = [];
    [ObservableProperty] private string _newCategoryName = string.Empty;

    [RelayCommand]
    private async Task AddCategoryAsync()
    {
        var name = NewCategoryName.Trim();
        if (string.IsNullOrEmpty(name)) return;
        if (await _db.FindCategoryByNameAsync(name) is not null)
        {
            if (CanPrompt("Dodaj kategorię"))
                Ask(Loc("Msg.CategoryNameExists", "Kategoria o tej nazwie już istnieje."),
                    "Cantio", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;   // tekst zostaje w polu NewCategoryName
        }
        var cat = new Category
        {
            Name = name,
            Number = Categories.Count > 0 ? Categories.Max(c => c.Number) + 1 : 1
        };
        await _db.SaveCategoryAsync(cat);
        NewCategoryName = string.Empty;
        await ReloadCategoriesAfterLocalEditAsync();
    }

    [RelayCommand]
    private void StartEditCategory(CategoryEditorItem item)
    {
        if (item.IsVirtual) return;   // „Bez kategorii" nie ma rekordu — nie ma czego edytować
        foreach (var c in CategoryItems) if (c != item) c.IsEditing = false;
        item.IsEditing = true;
    }

    [RelayCommand]
    private async Task SaveCategoryAsync(CategoryEditorItem item)
    {
        if (item.IsVirtual) return;   // zapis wirtualnej pozycji założyłby kategorię-widmo
        var name = item.EditName.Trim();
        if (string.IsNullOrEmpty(name)) return;
        var clash = await _db.FindCategoryByNameAsync(name);
        if (clash != null && clash.Id != item.Id)
        {
            if (CanPrompt("Zmień nazwę kategorii"))
                Ask(Loc("Msg.CategoryNameExists", "Kategoria o tej nazwie już istnieje."),
                    "Cantio", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;   // wiersz zostaje w trybie edycji (IsEditing bez zmian)
        }
        await _db.SaveCategoryAsync(new Category
        {
            Id = item.Id,
            Name = name,
            Number = item.EditNumber > 0 ? item.EditNumber : item.Number
        });
        item.Name = name;
        item.Number = item.EditNumber > 0 ? item.EditNumber : item.Number;
        item.IsEditing = false;
        await ReloadCategoriesAfterLocalEditAsync();
    }

    [RelayCommand]
    private async Task DeleteCategoryAsync(CategoryEditorItem item)
    {
        if (item.IsVirtual) return;   // „Bez kategorii" nie jest rekordem — nie ma czego kasować
        if (!CanPrompt("Usuń kategorię")) return;
        int songCount = await _db.CountSongsInCategoryAsync(item.Id);
        string msg = songCount > 0
            ? $"Usunąć kategorię \"{item.Name}\"?\n\n" +
              $"Zawiera {songCount} pieśni.\n\n" +
              "Tak — usuń kategorię RAZEM z pieśniami\n" +
              "Nie — usuń tylko kategorię; pieśni zostaną i znajdziesz je\n" +
              "        na liście kategorii pod pozycją „Bez kategorii\"\n" +
              "Anuluj — rezygnuj"
            : $"Usunąć kategorię \"{item.Name}\"?";

        var result = Ask(msg, "Usuń kategorię",
            songCount > 0 ? MessageBoxButton.YesNoCancel : MessageBoxButton.OKCancel,
            MessageBoxImage.Warning);

        if (songCount > 0)
        {
            if (result == MessageBoxResult.Yes)
                await _db.DeleteCategoryWithSongsAsync(item.Id);
            else if (result == MessageBoxResult.No)
                // Pieśni zostają — dostają CategoryId = NULL i trafiają pod „Bez kategorii".
                // (Do v1.63 szło tu DeleteCategoryAsync, czyli kaskada kasująca pieśni.)
                await _db.DeleteCategoryKeepSongsAsync(item.Id);
            else
                return;
        }
        else
        {
            if (result != MessageBoxResult.OK) return;
            await _db.DeleteCategoryAsync(item.Id);
        }

        // Usunięta kategoria mogła być właśnie wybrana — lista PIEŚNI musi przestać ją pokazywać
        if (SelectedCategory?.Id == item.Id)
        {
            SelectedCategory = null;
            _showingUncategorized = false;
            Songs = [];
        }
        await ReloadCategoriesAfterLocalEditAsync();
        await ReloadCurrentSongListAsync();
    }

    [RelayCommand]
    private void CancelEditCategory(CategoryEditorItem item)
    {
        item.IsEditing = false;
    }

    public async Task SaveCategoryOrderAsync()
    {
        // Wirtualne „Bez kategorii" NIE jest rekordem — zapisane jako Category założyłoby
        // w bazie kategorię-widmo.
        var real = CategoryItems.Where(c => c.IsRealCategory).ToList();
        for (int i = 0; i < real.Count; i++)
        {
            var item = real[i];
            item.Number = i + 1;
            await _db.SaveCategoryAsync(new Category { Id = item.Id, Name = item.Name, Number = i + 1 });
        }
        ReplaceCategories(await _db.GetCategoriesAsync());
        RefreshCategoryMoveFlags();
        CategoriesChangedLocally?.Invoke();   // strzałki ▲▼ = zmiana kolejności, tablet ma ją zobaczyć
    }

    private void RefreshCategoryMoveFlags()
    {
        var real = CategoryItems.Where(c => c.IsRealCategory).ToList();
        int last = real.Count - 1;
        for (int i = 0; i < real.Count; i++)
        {
            real[i].CanMoveUp = i > 0;
            real[i].CanMoveDown = i < last;
        }
        foreach (var v in CategoryItems.Where(c => c.IsVirtual))
        {
            v.CanMoveUp = false;
            v.CanMoveDown = false;
        }
    }

    [RelayCommand]
    private async Task MoveCategoryUpAsync(CategoryEditorItem item)
    {
        if (item.IsVirtual) return;
        int idx = CategoryItems.IndexOf(item);
        if (idx <= 0 || CategoryItems[idx - 1].IsVirtual) return;
        CategoryItems.Move(idx, idx - 1);
        SelectedCategoryItem = item;
        await SaveCategoryOrderAsync();
    }

    [RelayCommand]
    private async Task MoveCategoryDownAsync(CategoryEditorItem item)
    {
        if (item.IsVirtual) return;
        int idx = CategoryItems.IndexOf(item);
        if (idx < 0 || idx >= CategoryItems.Count - 1 || CategoryItems[idx + 1].IsVirtual) return;
        CategoryItems.Move(idx, idx + 1);
        SelectedCategoryItem = item;
        await SaveCategoryOrderAsync();
    }

    /// <summary>
    /// Odświeżenie listy kategorii po zmianie zrobionej POZA oknem Cantio (komenda z Pilota).
    /// Celowo ta sama ścieżka co po edycji lokalnej — inaczej powstałyby dwa różne stany UI.
    /// Wołać z wątku UI.
    /// </summary>
    public Task RefreshCategoriesExternallyAsync() => ReloadCategoriesForEditorAsync();

    /// <summary>Jak wyżej, dla grup zestawów (combo + lista w popupie).</summary>
    public Task RefreshSetlistGroupsExternallyAsync() => LoadSetlistGroupsAsync();

    /// <summary>
    /// Kategorie zmieniono W OKNIE Cantio — <c>MainWindow</c> rozgłasza <c>categories_data</c>
    /// do wszystkich tabletów. Bez tego tablet trzymał nieaktualną listę do własnego
    /// <c>get_categories</c>, mimo że reguła protokołu (Services/CLAUDE.md) obiecuje broadcast
    /// po KAŻDEJ mutacji, niezależnie od tego, kto ją zrobił.
    /// Wyłącznie ścieżka LOKALNA — komenda z tabletu rozgłasza sama i drugi broadcast byłby echem.
    /// </summary>
    public event Action? CategoriesChangedLocally;

    /// <summary>Jak wyżej, dla grup zestawów (<c>setlist_groups_data</c>).</summary>
    public event Action? SetlistGroupsChangedLocally;

    /// <summary>Przeładowanie po edycji W OKNIE — razem z rozgłoszeniem do tabletów.</summary>
    private async Task ReloadCategoriesAfterLocalEditAsync()
    {
        await ReloadCategoriesForEditorAsync();
        CategoriesChangedLocally?.Invoke();
    }

    private async Task ReloadGroupsAfterLocalEditAsync()
    {
        await LoadSetlistGroupsAsync();
        SetlistGroupsChangedLocally?.Invoke();
    }

    private async Task ReloadCategoriesForEditorAsync()
    {
        var prevId = SelectedCategoryItem?.Id ?? 0;
        await LoadCategoriesAsync();
        if (prevId != 0)   // != 0, nie > 0 — „Bez kategorii" ma Id -1 i też ma zostać zaznaczone
        {
            var restored = CategoryItems.FirstOrDefault(c => c.Id == prevId);
            if (restored != null) SelectedCategoryItem = restored;
        }
    }

    [RelayCommand]
    private void NewSong()
    {
        StopLoop();
        IsPlayOrderPopupOpen = false;
        _editingSong = new Song { Id = 0 };
        EditTitle = string.Empty;
        EditNumber = string.Empty;
        _editCategoryId = null;
        EditCategory = Categories.FirstOrDefault();   // ustawia też _editCategoryId (gdy niepusta)
        EditingVerses.Clear();
        EditPlayOrder.Clear();
        AddVerseToEditor("v");
        IsEditDirty = false;
        IsEditMode = true;
    }

    [RelayCommand]
    private async Task EditSongAsync(Song song)
    {
        StopLoop();
        IsPlayOrderPopupOpen = false;
        _editingSong = song;
        EditTitle = song.Title;
        EditNumber = song.Number > 0 ? song.Number.ToString() : string.Empty;
        // Kategoria pieśni jest prawdą z BAZY, nie z listy w pamięci: lista bywa świeżo
        // przeładowana (komenda z tabletu), a przypisanie i tak ma przetrwać zapis.
        _editCategoryId = song.CategoryId;
        EditCategory = Categories.FirstOrDefault(c => c.Id == song.CategoryId);
        EditingVerses.Clear();
        EditPlayOrder.Clear();
        var full = await _db.GetSongWithVersesAsync(song.Id);
        if (full != null)
        {
            var items = full.Verses.OrderBy(v => v.Position).ToList();
            var counters = new Dictionary<string, int>();
            foreach (var v in items)
            {
                counters[v.Type] = counters.GetValueOrDefault(v.Type) + 1;
                // Pola treści przepisuje WYŁĄCZNIE VerseSnapshot — to samo miejsce, z którego
                // korzysta zapis (inaczej pole widziane tylko przez jedną stronę ginie po cichu).
                var item = new VerseEditorItem { Number = counters[v.Type] };
                VerseSnapshot.ToDraft(v, item);
                EditingVerses.Add(item);
            }

            if (!string.IsNullOrEmpty(full.PlayOrderJson))
            {
                try
                {
                    var indices = JsonSerializer.Deserialize<List<int>>(full.PlayOrderJson) ?? [];
                    foreach (var idx in indices.Where(i => i >= 0 && i < EditingVerses.Count))
                        EditPlayOrder.Add(new PlayOrderEntry { Verse = EditingVerses[idx] });
                }
                catch { /* ignore malformed JSON */ }
            }
            else
            {
                // Brak PlayOrderJson — inicjalizuj naturalną kolejnością
                foreach (var v in EditingVerses)
                    EditPlayOrder.Add(new PlayOrderEntry { Verse = v });
            }
        }
        SelectedPlayOrderAddVerse = EditingVerses.FirstOrDefault();
        IsEditDirty = false;
        IsEditMode = true;
    }

    [RelayCommand]
    private void BackFromEdit()
    {
        if (IsEditDirty && !Confirm("Masz niezapisane zmiany. Wyjść bez zapisywania?"))
            return;
        IsEditMode = false;
        IsEditDirty = false;
        _editingSong = null;
    }

    [RelayCommand]
    private async Task SaveEditedSongAsync()
    {
        if (_editingSong == null) return;
        _editingSong.Title = EditTitle.Trim();
        _editingSong.Number = int.TryParse(EditNumber, out var n) ? n : 0;
        // Zapamiętany WYBÓR operatora, nie stan kontrolki: EditCategory bywa wyzerowane przez
        // WPF przy podmianie ItemsSource (zob. _editCategoryId). null = pieśń zostaje „bez
        // kategorii" — tak wraca z edytora pieśń odczepiona od skasowanej kategorii.
        _editingSong.CategoryId = _editCategoryId;
        int pos = 0;
        _editingSong.Verses = EditingVerses
            .Select(v => VerseSnapshot.ForSave(v, pos++, _editingSong.Id))
            .ToList();

        // Zapisz kolejność odtwarzania
        var verseList = EditingVerses.ToList();
        var playIndices = EditPlayOrder.Select(e => verseList.IndexOf(e.Verse)).Where(i => i >= 0).ToList();
        _editingSong.PlayOrderJson = playIndices.Count > 0
            ? JsonSerializer.Serialize(playIndices)
            : null;

        await _db.SaveSongAsync(_editingSong);
        int savedSongId = _editingSong.Id;
        await LoadCategoriesAsync();
        await ReloadCurrentSongListAsync();
        IsEditMode = false;
        IsEditDirty = false;
        _editingSong = null;

        // Edytowana pieśń jest aktualnie wyświetlana — przebuduj slajdy i odśwież projektor od razu,
        // zostając na tej samej zwrotce (kotwica)
        if (savedSongId != 0 && _loadedSongId == savedSongId)
            await LoadVersesAsync(savedSongId, keepPosition: true);
    }

    /// <summary>
    /// Pieśń dodano/poprawiono/usunięto POZA oknem Cantio (edytor na tablecie). Odświeża listy
    /// DOKŁADNIE tą samą ścieżką co zapis w edytorze okna (<c>SaveEditedSongAsync</c>) i — jeśli
    /// poprawiona pieśń jest właśnie NA EKRANIE — przeładowuje ją z bazy, zostając na tej samej
    /// zwrotce (kotwica w <see cref="RebuildSlides"/>).
    ///
    /// Poprawka MUSI wejść na ekran od razu: operator poprawia literówkę po wykonanej zwrotce
    /// i chce ją zobaczyć, zanim ruszy dalej (odroczenie wejścia poprawki było już testowane
    /// u organisty i zostało cofnięte — zob. v1.6 w CLAUDE.md).
    /// Wołać z wątku UI.
    /// </summary>
    /// <param name="deleted">true = pieśni już nie ma w bazie (nie ma czego przeładowywać)</param>
    public async Task OnSongEditedExternallyAsync(int songId, bool deleted = false)
    {
        // Edytor otwarty na pieśni, którą właśnie skasowano z tabletu, trzymałby wskaźnik na
        // nieistniejący rekord — a przycisk ZAPISZ trafiałby w throw z SaveSongAsync, który
        // AsyncRelayCommand przerzuca na wątek UI (czyli ubija aplikację).
        if (deleted && IsEditMode && _editingSong?.Id == songId && songId != 0)
        {
            IsEditMode   = false;
            IsEditDirty  = false;
            _editingSong = null;
            NotifyEditorClosedExternally?.Invoke(songId);
        }

        if (deleted) RemoveSongFromSetlist(songId);
        await LoadCategoriesAsync();
        await ReloadCurrentSongListAsync();
        if (deleted || _loadedSongId != songId) return;
        await LoadVersesAsync(songId, keepPosition: true);
    }

    /// <summary>
    /// Edytor został zamknięty, bo edytowana pieśń zniknęła zdalnie. Okno pokazuje komunikat
    /// (w trybie serwerowym nie ma komu — zob. <c>AppModeRules.CanShowBlockingDialog</c>).
    /// </summary>
    public Action<int>? NotifyEditorClosedExternally { get; set; }

    [RelayCommand]
    private async Task DeleteEditedSongAsync()
    {
        if (_editingSong == null) return;
        if (!Confirm($"Usunąć pieśń \"{_editingSong.Title}\"?")) return;
        await _db.DeleteSongAsync(_editingSong.Id);
        RemoveSongFromSetlist(_editingSong.Id);
        await ReloadCurrentSongListAsync();
        IsEditMode = false;
        _editingSong = null;
    }

    [RelayCommand]
    private void AddVerseToEditor(string type)
    {
        int number = EditingVerses.Count(v => v.Type == type) + 1;
        var item = new VerseEditorItem { Type = type, Number = number };
        EditingVerses.Add(item);
        EditPlayOrder.Add(new PlayOrderEntry { Verse = item });
        IsEditDirty = true;
    }

    [RelayCommand]
    private void RemoveVerseFromEditor(VerseEditorItem verse)
    {
        if (verse.Type != "img" && !string.IsNullOrWhiteSpace(verse.Text) && !Confirm("Usunąć tę zwrotkę?"))
            return;
        EditingVerses.Remove(verse);
        RenumberEditorVerses();
        IsEditDirty = true;
    }

    [RelayCommand]
    private void MoveEditorVerseUp(VerseEditorItem verse)
    {
        var idx = EditingVerses.IndexOf(verse);
        if (idx <= 0) return;
        EditingVerses.Move(idx, idx - 1);
        IsEditDirty = true;
    }

    [RelayCommand]
    private void MoveEditorVerseDown(VerseEditorItem verse)
    {
        var idx = EditingVerses.IndexOf(verse);
        if (idx < 0 || idx >= EditingVerses.Count - 1) return;
        EditingVerses.Move(idx, idx + 1);
        IsEditDirty = true;
    }

    private void RenumberEditorVerses()
    {
        var counters = new Dictionary<string, int>();
        foreach (var v in EditingVerses)
        {
            counters[v.Type] = counters.GetValueOrDefault(v.Type) + 1;
            v.Number = counters[v.Type];
        }
    }

    // Kolejność odtwarzania (PlayOrder)

    [RelayCommand]
    private void MovePlayOrderUp(PlayOrderEntry entry)
    {
        var idx = EditPlayOrder.IndexOf(entry);
        if (idx <= 0) return;
        EditPlayOrder.Move(idx, idx - 1);
        IsEditDirty = true;
    }

    [RelayCommand]
    private void MovePlayOrderDown(PlayOrderEntry entry)
    {
        var idx = EditPlayOrder.IndexOf(entry);
        if (idx < 0 || idx >= EditPlayOrder.Count - 1) return;
        EditPlayOrder.Move(idx, idx + 1);
        IsEditDirty = true;
    }

    [RelayCommand]
    private void RemoveFromPlayOrder(PlayOrderEntry entry)
    {
        EditPlayOrder.Remove(entry);
        IsEditDirty = true;
    }

    [RelayCommand]
    private void AddVerseToPlayOrder()
    {
        if (SelectedPlayOrderAddVerse == null) return;
        EditPlayOrder.Add(new PlayOrderEntry { Verse = SelectedPlayOrderAddVerse });
        IsEditDirty = true;
    }

    [RelayCommand]
    private void RebuildPlayOrderAuto()
    {
        EditPlayOrder.Clear();
        var verses = EditingVerses.ToList();
        var chorus = verses.FirstOrDefault(v => v.Type == "c");
        if (chorus == null)
        {
            foreach (var v in verses) EditPlayOrder.Add(new PlayOrderEntry { Verse = v });
            IsEditDirty = true;
            return;
        }
        if (verses.IndexOf(chorus) == 0) EditPlayOrder.Add(new PlayOrderEntry { Verse = chorus });
        foreach (var v in verses)
        {
            if (v == chorus) continue;
            EditPlayOrder.Add(new PlayOrderEntry { Verse = v });
            EditPlayOrder.Add(new PlayOrderEntry { Verse = chorus });
        }
        IsEditDirty = true;
    }

    [RelayCommand]
    private void ClearPlayOrder()
    {
        EditPlayOrder.Clear();
        foreach (var v in EditingVerses) EditPlayOrder.Add(new PlayOrderEntry { Verse = v });
        IsEditDirty = true;
    }

    [RelayCommand]
    private void OpenPasteTextEditor()
    {
        var currentText = string.Join("\n\n", EditingVerses.Select(v => v.Text));
        var psalmCatId = _db.GetSettings().PsalmCategoryId;
        bool currentIsPsalm = psalmCatId > 0 && (_editCategoryId ?? 0) == psalmCatId;
        var dlg = new PasteTextWindow(currentText, currentIsPsalm) { Owner = Application.Current.MainWindow };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.ResultText))
            ParseAndApplyText(dlg.ResultText, dlg.IsPsalm);
    }

    private void ParseAndApplyText(string rawText, bool isPsalm = false)
    {
        var blocks = rawText.Split(["\n\n", "\r\n\r\n"], StringSplitOptions.RemoveEmptyEntries)
                            .Select(b => b.Trim())
                            .Where(b => !string.IsNullOrEmpty(b))
                            .ToList();
        EditingVerses.Clear();

        // Detect chorus and determine its index
        int chorusBlockIndex = -1;
        var parsed = blocks.Select((block, i) =>
        {
            bool isChorus = block.StartsWith("Refren:", StringComparison.OrdinalIgnoreCase)
                         || block.StartsWith("Aklamacja:", StringComparison.OrdinalIgnoreCase);
            if (isChorus && chorusBlockIndex < 0) chorusBlockIndex = i;
            int prefixLen = block.StartsWith("Aklamacja:", StringComparison.OrdinalIgnoreCase)
                ? "Aklamacja:".Length : "Refren:".Length;
            var text = isChorus ? block[prefixLen..].TrimStart('\n', '\r', ' ') : block;
            return (type: isChorus ? "c" : "v", text);
        }).ToList();

        // Add all verses to EditingVerses
        var counters = new Dictionary<string, int>();
        var verseItems = new List<VerseEditorItem>();
        foreach (var (type, text) in parsed)
        {
            counters[type] = counters.GetValueOrDefault(type) + 1;
            verseItems.Add(new VerseEditorItem { Type = type, Text = text, Number = counters[type] });
        }
        foreach (var item in verseItems) EditingVerses.Add(item);

        // Build play order with auto-inserted chorus — pomiń dla psalmów (refren już w tekście)
        if (!isPsalm && chorusBlockIndex >= 0)
        {
            var chorusItem = verseItems[chorusBlockIndex];
            var playOrder = new List<VerseEditorItem>();

            // If chorus is first: [R, Z1, R, Z2, R, ...]
            if (chorusBlockIndex == 0)
                playOrder.Add(chorusItem);

            // For each non-chorus verse, add it followed by chorus
            foreach (var item in verseItems)
            {
                if (item == chorusItem) continue;
                playOrder.Add(item);
                playOrder.Add(chorusItem);
            }

            EditPlayOrder.Clear();
            foreach (var item in playOrder)
                EditPlayOrder.Add(new PlayOrderEntry { Verse = item });
        }
        else
        {
            // Psalm lub brak refrenu — kolejność = naturalna
            EditPlayOrder.Clear();
            foreach (var item in verseItems)
                EditPlayOrder.Add(new PlayOrderEntry { Verse = item });
        }

        SelectedPlayOrderAddVerse = EditingVerses.FirstOrDefault();
        IsEditDirty = true;
    }

    // Projekcja

    [ObservableProperty] private bool _screenBlanked = true;
    [ObservableProperty] private double _projectionScreenWidth = 1920;
    [ObservableProperty] private double _projectionScreenHeight = 1080;

    [ObservableProperty] private SetlistItem? _selectedSetlistItem;

    private bool _loadingFromSetlist;
    private bool _loadingVerses;

    // Co FAKTYCZNIE jest w slajdach. SelectedSong i SelectedSetlistItem zmienia też samo UI
    // (strzałka po liście, dodanie do zestawu) bez wczytania, więc nie nadają się do pytania „czy to jest na ekranie".
    private int? _loadedSongId;
    // Czcionka WCZYTANEJ pieśni: SelectedSong może wskazywać inną pieśń z listy
    private double? _loadedFontSizeOverride;
    private SetlistItem? _displayedSetlistItem;

    partial void OnSelectedSetlistItemChanged(SetlistItem? value)
    {
        // Ładowanie tylko na jawne polecenie (dwuklik / ikona oka), nie na samo zaznaczenie
    }

    // Commands

    [RelayCommand]
    private void ShowVerseSlide(Verse verse)
    {
        int verseIdx = Verses.IndexOf(verse);
        var idx = _slides.FindIndex(s => s.VerseIndex == verseIdx && s.PartIndex == 0);
        if (idx >= 0) GoToSlide(idx);
    }

    [RelayCommand]
    private void NextSlide()
    {
        StopLoop(); // także gdy poniższe okaże się no-op (skraj zestawu)
        if (CanGoNext)
            GoToSlide(CurrentSlideIndex + 1);
        else
            NextSong(); // ostatni slajd → następna pieśń
    }

    [RelayCommand]
    private void PrevSlide()
    {
        StopLoop();
        if (CanGoPrev)
            GoToSlide(CurrentSlideIndex - 1);
        else
            PrevSongLastSlide(); // pierwszy slajd → poprzednia pieśń (ostatni slajd)
    }

    [RelayCommand]
    private void NextSong()
    {
        StopLoop();
        if (SelectedSetlistItem == null) return;
        var idx = SetlistItems.IndexOf(SelectedSetlistItem);
        if (idx >= 0 && idx < SetlistItems.Count - 1)
            LoadSongFromSetlist(SetlistItems[idx + 1]);
    }

    [RelayCommand]
    private void PrevSong()
    {
        StopLoop();
        if (SelectedSetlistItem == null) return;
        var idx = SetlistItems.IndexOf(SelectedSetlistItem);
        if (idx > 0)
            LoadSongFromSetlist(SetlistItems[idx - 1]);
    }

    // Fallback z PrevSlide(): cofanie slajdami z pierwszego slajdu → ostatni slajd poprzedniej pieśni
    private void PrevSongLastSlide()
    {
        if (SelectedSetlistItem == null) return;
        var idx = SetlistItems.IndexOf(SelectedSetlistItem);
        if (idx > 0)
            LoadSongFromSetlist(SetlistItems[idx - 1], goToLast: true);
    }

    [RelayCommand]
    private void AddToSetlist(Song? song)
    {
        if (song == null) return;
        bool projectionActive = SelectedSetlistItem != null;
        var newItem = new SetlistItem { Song = song, SongId = song.Id, Type = "song" };
        var idx = SelectedSetlistItem != null ? SetlistItems.IndexOf(SelectedSetlistItem) : -1;
        if (idx >= 0)
            SetlistItems.Insert(idx + 1, newItem);
        else
            SetlistItems.Add(newItem);
        for (int i = 0; i < SetlistItems.Count; i++) SetlistItems[i].Position = i + 1;
        if (projectionActive)
            SelectedSetlistItem = newItem;
        else
            LoadSongFromSetlist(newItem);
    }

    /// <summary>
    /// Dokłada pieśń na KONIEC zestawu i zwraca nową pozycję. Osobno od <see cref="AddToSetlist"/>,
    /// bo tamta wstawia ZA bieżącą pieśnią (dorzucenie utworu w trakcie mszy), a przygotowanie
    /// całej liturgii z wyszukiwarki wymaga dokładania po kolei na koniec. Reguła z v1.49
    /// (dodanie w trakcie projekcji nie zmienia obrazu wiernym) zostaje: pieśń jest ładowana
    /// tylko wtedy, gdy zestaw był pusty i nie ma czego popsuć.
    /// </summary>
    public SetlistItem AppendSongToSetlist(Song song)
    {
        var newItem = new SetlistItem { Song = song, SongId = song.Id, Type = "song" };
        SetlistItems.Add(newItem);
        for (int i = 0; i < SetlistItems.Count; i++) SetlistItems[i].Position = i + 1;
        if (SelectedSetlistItem == null) LoadSongFromSetlist(newItem);
        return newItem;
    }

    /// <summary>
    /// Skrót „na ekran" z listy pieśni: to samo co Enter (dodaj za bieżącą pozycją) + skrót z zestawu.
    /// Nowa pozycja zestawu zawsze startuje od pierwszej zwrotki, także gdy ta sama pieśń jest już na ekranie.
    /// </summary>
    public void AddToSetlistAndShow(Song song)
    {
        AddToSetlist(song);
        // AddToSetlist przy pustym zaznaczeniu zestawu wczytuje sam; w trakcie projekcji tylko zaznacza
        if (SelectedSetlistItem is { } added && !ReferenceEquals(_displayedSetlistItem, added))
            LoadSongFromSetlist(added);
    }

    [RelayCommand]
    private void RemoveFromSetlist(SetlistItem item)
    {
        if (IsInlineEditorOpen) CancelInlineEdit();
        SetlistItems.Remove(item);
    }

    // Pieśń skasowana z bazy nie może zostać w bieżącym zestawie (zapis dałby martwe odwołanie)
    private void RemoveSongFromSetlist(int songId)
    {
        var removed = SetlistItems.Where(i => i.SongId == songId).ToList();
        // Zamykamy edytor tylko gdy edytowana pozycja znika (inaczej niezapisane zmiany by przepadły)
        if (IsInlineEditorOpen && _inlineEditItem != null && removed.Contains(_inlineEditItem)) CancelInlineEdit();
        foreach (var item in removed) SetlistItems.Remove(item);
        if (IsInlineEditorOpen && _inlineEditItem != null) _inlineEditIndex = SetlistItems.IndexOf(_inlineEditItem);
        for (int i = 0; i < SetlistItems.Count; i++) SetlistItems[i].Position = i + 1;
    }

    [RelayCommand]
    private void DisplaySetlistItem(SetlistItem item) => LoadSongFromSetlist(item);

    [RelayCommand]
    private async Task DisplaySongAsync(Song song)
    {
        int restore = _loadedSongId == song.Id ? CurrentSlideIndex : -1;
        _displayedSetlistItem = null; // pieśń z listy nie jest żadną pozycją zestawu
        await LoadVersesAsync(song.Id, restoreSlide: restore);
    }

    [RelayCommand]
    private async Task SaveSetlistAsync()
    {
        var name = string.IsNullOrEmpty(SetlistName.Trim())
            ? $"Zestaw {DateTime.Now:dd.MM HH:mm}" : SetlistName.Trim();
        var group = string.IsNullOrEmpty(SetlistGroup.Trim()) ? null : SetlistGroup.Trim();

        if (_loadedSetlistId != 0)
        {
            var dlg = new ConfirmOverwriteWindow(_loadedSetlistName);
            dlg.Owner = Application.Current.MainWindow;
            dlg.ShowDialog();
            switch (dlg.Result)
            {
                case OverwriteChoice.Overwrite:
                    var existing = await _db.GetSetlistAsync(_loadedSetlistId);
                    if (existing == null) goto case OverwriteChoice.AddNew;
                    existing.Name = name;
                    existing.Group = group;
                    await _db.SaveSetlistAsync(existing);
                    await _db.SaveSetlistItemsAsync(existing.Id, BuildItems());
                    SetLoadedSetlist(existing.Id, name);
                    break;
                case OverwriteChoice.AddNew:
                    await SaveAsNewAsync(name, group);
                    break;
                case OverwriteChoice.Cancel:
                    return;
            }
        }
        else
        {
            await SaveAsNewAsync(name, group);
        }

        await LoadPinnedSetlistsAsync();
    }

    /// <summary>Nazwa zestawu wczytanego z bazy („" = zestaw jeszcze nigdzie nie zapisany).</summary>
    public string LoadedSetlistName => _loadedSetlistName;

    /// <summary>Id zestawu wczytanego z bazy (0 = brak). Pulpit niewidomego rozstrzyga tym nadpisanie.</summary>
    public int LoadedSetlistId => _loadedSetlistId;

    /// <summary>
    /// Zestaw wczytany na pulpicie przestał istnieć w bazie (operator skasował go z panelu
    /// otwierania). Pieśni ZOSTAJĄ na pulpicie — w środku mszy wyczyszczenie ich byłoby
    /// nieporównanie gorsze niż zgubione powiązanie — traci się wyłącznie wskazanie na rekord,
    /// więc kolejne „Ctrl+S, Enter” założy nowy zestaw, zamiast szukać skasowanego Id.
    /// </summary>
    public void DetachLoadedSetlist() => SetLoadedSetlist(0, "");

    /// <summary>
    /// Zapis zestawu BEZ okna dialogowego — dla pulpitu organisty niewidomego, który okna
    /// <c>ConfirmOverwriteWindow</c> nie zobaczy (a modalne okno bez odczytu to dla niego
    /// zawieszony program). O nadpisaniu decyduje wołający (<see cref="AccessibleSetlist.DecideSave"/>),
    /// tutaj zostaje samo wykonanie — TĄ SAMĄ parą metod bazy co zapis widzącego operatora
    /// (<c>SaveSetlistAsync</c> + <c>SaveSetlistItemsAsync</c>), więc reguła „zapis treści
    /// podbija UpdatedAt" obowiązuje bez wyjątku.
    /// </summary>
    /// <returns>false, gdy nazwa jest pusta — pulpit ma wtedy o nią poprosić.</returns>
    public async Task<bool> SaveSetlistNoPromptAsync(string name, bool overwriteLoaded)
    {
        name = (name ?? string.Empty).Trim();
        if (name.Length == 0) return false;
        var group = string.IsNullOrEmpty(SetlistGroup.Trim()) ? null : SetlistGroup.Trim();

        if (overwriteLoaded && _loadedSetlistId != 0
            && await _db.GetSetlistAsync(_loadedSetlistId) is { } existing)
        {
            existing.Name = name;
            existing.Group = group;
            await _db.SaveSetlistAsync(existing);
            await _db.SaveSetlistItemsAsync(existing.Id, BuildItems());
            SetLoadedSetlist(existing.Id, name);
        }
        else
        {
            await SaveAsNewAsync(name, group);
        }

        // SaveAsNewAsync czyści pole nazwy (u widzącego to pole „wpisz nazwę nowego zestawu").
        // Na pulpicie niewidomego SetlistName jest PODPISEM wczytanego zestawu i czytnik ekranu
        // ogłasza go po zapisie — pusty brzmiałby jak utrata zestawu.
        SetlistName = name;
        await LoadPinnedSetlistsAsync();
        return true;
    }

    /// <summary>
    /// Zestaw opustoszał — nie ma czego wyświetlać. Czyścimy pieśń i GASIMY EKRAN: zostawienie
    /// na rzutniku slajdu pieśni, która przed chwilą wyleciała z zestawu, byłoby dla niewidomego
    /// operatora niewykrywalne (pulpit nie miałby już ani jednego slajdu, którym dałoby się to
    /// zmienić).
    /// </summary>
    public void ClearCurrentSong()
    {
        StopLoop();
        SelectedSetlistItem = null;
        SelectedSong = null;
        _loadedSongId = null;
        _loadedFontSizeOverride = null;
        _displayedSetlistItem = null;
        IsPsalmMode = false;
        ProjectedSlide = null;
        Verses.Clear();
        _slides.Clear();
        SlideList = new ObservableCollection<Slide>();
        CurrentSlideIndex = -1;
        OnPropertyChanged(nameof(CanLoop));
        _projection.ClearOperatorSlide();
        if (!ScreenBlanked)
        {
            ScreenBlanked = true;
            _projection.SetBlanked(true);
        }
    }

    private async Task SaveAsNewAsync(string name, string? group)
    {
        var setlist = new Setlist { Name = name, Group = group, CreatedAt = DateTime.UtcNow };
        await _db.SaveSetlistAsync(setlist);
        await _db.SaveSetlistItemsAsync(setlist.Id, BuildItems());
        SetLoadedSetlist(setlist.Id, setlist.Name);
        IsCurrentSetlistPinned = false;
        TogglePinSetlistCommand.NotifyCanExecuteChanged();
        SetlistName = string.Empty;
        SetlistGroup = string.Empty;
    }

    // Kopia do zapisu (bez nav property Song, pozycje 1..N) — komplet pól w SetlistSnapshot
    private List<SetlistItem> BuildItems() => SetlistSnapshot.ForSave(SetlistItems);

    [RelayCommand]
    private void AddImageToSetlist()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Wybierz obrazek",
            Filter = "Obrazki (*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.webp)|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.webp|Wszystkie pliki (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        ApplyImageItem(ImageStorage.Import(dlg.FileName), insertAfterSelected: true);
    }

    /// <summary>
    /// Dołożenie pozycji-obrazka — WSPÓLNA ścieżka przycisku 🖼 w oknie, komendy Pilota
    /// <c>setlist_add_image</c> i odtwarzania zestawu z telefonu (<c>setlist_restore</c>).
    /// </summary>
    /// <param name="imagePath">ścieżka WZGLĘDNA z <see cref="ImageStorage"/> (plik już jest w magazynie)</param>
    /// <param name="insertAfterSelected">
    /// <c>true</c> = zachowanie przycisku i komendy z Pilota: nowa pozycja ląduje tuż za aktywną
    /// i od razu idzie na ekran (operator właśnie po to obrazek dodał).
    /// <c>false</c> = dopisanie na KONIEC bez przełączania ekranu w trakcie projekcji — tak samo jak
    /// <see cref="ApplyTextItem"/> przy odtwarzaniu listy, gdzie wstawianie „za aktywną" pomieszałoby
    /// kolejność przysłaną z telefonu.
    /// </param>
    public SetlistItem ApplyImageItem(string imagePath, bool insertAfterSelected)
    {
        var newItem = new SetlistItem { ImagePath = imagePath, Type = "image" };
        var idx = insertAfterSelected && SelectedSetlistItem != null
            ? SetlistItems.IndexOf(SelectedSetlistItem) : -1;
        if (idx >= 0) SetlistItems.Insert(idx + 1, newItem);
        else SetlistItems.Add(newItem);
        for (int i = 0; i < SetlistItems.Count; i++) SetlistItems[i].Position = i + 1;

        if (!insertAfterSelected && SelectedSetlistItem != null) SelectedSetlistItem = newItem;
        else LoadSongFromSetlist(newItem);
        return newItem;
    }

    /// <summary>
    /// Ścieżka obrazka BIEŻĄCEGO slajdu albo null, gdy slajd jest tekstowy — pole <c>imageRef</c>
    /// komunikatu <c>slide</c>. Desktop zna ją w obu przypadkach: zwrotka typu <c>img</c> niesie ją
    /// w slajdzie, a pozycja-obrazek zestawu nie tworzy slajdów w ogóle
    /// (<c>LoadImageFromSetlist</c> czyści listę), więc ścieżkę daje sama pozycja.
    /// </summary>
    public string? CurrentImageRef
    {
        get
        {
            if (CurrentSlideIndex >= 0 && CurrentSlideIndex < SlideList.Count)
            {
                var path = SlideList[CurrentSlideIndex].ImagePath;
                return string.IsNullOrWhiteSpace(path) ? null : path;
            }
            var item = SelectedSetlistItem;
            return item != null && item.IsImageItem ? item.ImagePath : null;
        }
    }

    // ─── Tekst jednorazowy w zestawie ─────────────────────────────────────────
    // Treść żyje wyłącznie w SetlistItem (CustomTitle/CustomText) — nie zakłada pieśni w bazie,
    // więc nie zaśmieca wyszukiwarki ani list kategorii.

    [ObservableProperty] private bool _isTextItemEditorOpen;
    [ObservableProperty] private string _textItemTitle = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddTextItemToSetlistCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveTextItemAsSongCommand))]
    private string _textItemContent = string.Empty;

    [ObservableProperty] private Category? _textItemCategory;

    /// <summary>Edytowany element jednorazowy; null = tworzymy nowy.</summary>
    private SetlistItem? _editedTextItem;

    private bool CanSaveTextItem() => !string.IsNullOrWhiteSpace(TextItemContent);

    [RelayCommand]
    private void OpenTextItemEditor()
    {
        StopLoop();
        _editedTextItem = null;
        TextItemTitle = string.Empty;
        TextItemContent = string.Empty;
        TextItemCategory = SelectedCategory ?? Categories.FirstOrDefault();
        IsTextItemEditorOpen = true;
    }

    [RelayCommand]
    private void EditTextItem(SetlistItem item)
    {
        StopLoop();
        if (!item.IsTextItem) return;
        _editedTextItem = item;
        TextItemTitle = item.CustomTitle ?? string.Empty;
        TextItemContent = item.CustomText ?? string.Empty;
        TextItemCategory = SelectedCategory ?? Categories.FirstOrDefault();
        IsTextItemEditorOpen = true;
    }

    [RelayCommand]
    private void CloseTextItemEditor()
    {
        IsTextItemEditorOpen = false;
        _editedTextItem = null;
    }

    /// <summary>
    /// Tytuł wpisany ręcznie, a gdy pusty — pierwsza linia treści (max 40 znaków).
    /// Regułę trzyma czysty <see cref="SetlistTextItem.ResolveTitle"/>, bo tej samej używają
    /// komendy Pilota (`setlist_add_text`) — pozycja dodana z telefonu ma nazywać się tak samo.
    /// </summary>
    private string ResolveTextItemTitle() => SetlistTextItem.ResolveTitle(TextItemTitle, TextItemContent);

    /// <summary>Pusta linia rozdziela zwrotki — dalej dzieli już SlideLayoutService (jak przy pieśni).</summary>
    private static List<Verse> SplitTextToVerses(string? text)
    {
        var blocks = (text ?? string.Empty)
            .Replace("\r\n", "\n")
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(b => b.Trim())
            .Where(b => b.Length > 0)
            .ToList();
        return blocks.Select((b, i) => new Verse { Type = "v", Text = b, Position = i }).ToList();
    }

    [RelayCommand(CanExecute = nameof(CanSaveTextItem))]
    private void AddTextItemToSetlist()
    {
        var edited  = _editedTextItem;
        var title   = ResolveTextItemTitle();
        var content = TextItemContent.Trim();
        CloseTextItemEditor();
        ApplyTextItem(edited, title, content);
    }

    /// <summary>
    /// Dodanie albo edycja tekstu jednorazowego — WSPÓLNA ścieżka edytora w oknie i komend Pilota
    /// (`setlist_add_text` / `setlist_update_text`). <paramref name="edited"/> = null tworzy nową
    /// pozycję na końcu zestawu; niepuste edytuje pozycję W MIEJSCU (bez `CollectionChanged`,
    /// więc broadcast `setlist` po tej drodze musi wywołać wołający).
    /// </summary>
    public void ApplyTextItem(SetlistItem? edited, string? title, string? content)
    {
        var resolvedTitle = SetlistTextItem.ResolveTitle(title, content);
        var text = (content ?? string.Empty).Trim();

        if (edited != null)
        {
            edited.CustomTitle = resolvedTitle;
            edited.CustomText  = text;
            if (ReferenceEquals(SelectedSetlistItem, edited)) LoadTextFromSetlist(edited);
            return;
        }

        var newItem = SetlistTextItem.Create(resolvedTitle, text);
        bool projectionActive = SelectedSetlistItem != null;
        SetlistItems.Add(newItem);
        for (int i = 0; i < SetlistItems.Count; i++) SetlistItems[i].Position = i + 1;
        // W trakcie projekcji nie przełączamy ekranu — nowa pozycja tylko ląduje w zestawie
        if (projectionActive) SelectedSetlistItem = newItem;
        else LoadSongFromSetlist(newItem);
    }

    [RelayCommand(CanExecute = nameof(CanSaveTextItem))]
    private async Task SaveTextItemAsSongAsync()
    {
        var category = TextItemCategory ?? SelectedCategory ?? Categories.FirstOrDefault();
        if (category == null) return;

        var song = new Song
        {
            Title = ResolveTextItemTitle(),
            CategoryId = category.Id,
            Verses = SplitTextToVerses(TextItemContent)
        };
        await _db.SaveSongAsync(song);

        var newItem = new SetlistItem { Song = song, SongId = song.Id, Type = "song" };
        // Edycja elementu jednorazowego → zamień go w miejscu na pieśń z bazy
        var idx = _editedTextItem != null ? SetlistItems.IndexOf(_editedTextItem) : -1;
        bool wasSelected = _editedTextItem != null && ReferenceEquals(SelectedSetlistItem, _editedTextItem);
        if (idx >= 0)
        {
            SetlistItems.RemoveAt(idx);
            SetlistItems.Insert(idx, newItem);
        }
        else
        {
            SetlistItems.Add(newItem);
        }
        for (int i = 0; i < SetlistItems.Count; i++) SetlistItems[i].Position = i + 1;

        bool projectionActive = SelectedSetlistItem != null;
        CloseTextItemEditor();

        await LoadCategoriesAsync();
        await ReloadCurrentSongListAsync();

        if (wasSelected || !projectionActive) LoadSongFromSetlist(newItem);
        else SelectedSetlistItem = newItem;
    }

    [RelayCommand]
    private void ClearSetlist()
    {
        // Odpięcie PRZED Clear(): rozgłoszenie z CollectionChanged liczy stan synchronicznie i nie
        // może wysłać pustej listy ze starym setlistId (Pilot przypiąłby się do skasowanego zestawu).
        SetLoadedSetlist(0, null);
        SetlistItems.Clear();
        SetlistName = string.Empty;
        SetlistGroup = string.Empty;
        IsCurrentSetlistPinned = false;
    }

    /// <summary>
    /// Zmieniono przypięcie zestawu w OKNIE Cantio (pinezka, „Przypnij tydzień", ✕ na liście PRZYPIĘTE).
    /// `MainWindow` rozgłasza to Pilotom jako `setlist_pinned`. Komenda przychodząca Z Pilota tędy NIE
    /// idzie — jej broadcast składa `PilotSetlistPin` — żeby ten sam komunikat nie poleciał dwa razy.
    /// </summary>
    public event Action<int, bool, bool>? SetlistPinChanged; // (id, pinned, weekly = Setlist.IsWeekly)

    /// <summary>Zapis flagi przypięcia + powiadomienie Pilotów. BEZ dotykania `UpdatedAt` zestawu.</summary>
    private async Task<bool> SetPinnedAsync(Setlist setlist, bool pinned)
    {
        // Zestawu już nie ma (np. usunięty z Pilota) — cicho, bez broadcastu o nieistniejącym zestawie
        if (!await _db.SetSetlistPinnedAsync(setlist.Id, pinned)) return false;
        setlist.PinnedByWeek = false; // ręczne przypięcie/odpięcie nigdy nie jest „z tygodnia"
        SetlistPinChanged?.Invoke(setlist.Id, pinned, setlist.IsWeekly);
        return true;
    }

    /// <summary>Przypięcie przyszło z Pilota — odśwież UI dokładnie tak, jak po zmianie lokalnej.</summary>
    public async Task ApplyExternalPinAsync(int setlistId, bool pinned)
    {
        if (setlistId == _loadedSetlistId) IsCurrentSetlistPinned = pinned;
        await LoadPinnedSetlistsAsync();
    }

    [RelayCommand(CanExecute = nameof(CanTogglePin))]
    private async Task TogglePinSetlist()
    {
        var setlist = await _db.GetSetlistAsync(_loadedSetlistId);
        if (setlist == null) return;
        setlist.IsPinned = !setlist.IsPinned;
        if (await SetPinnedAsync(setlist, setlist.IsPinned)) IsCurrentSetlistPinned = setlist.IsPinned;
        await LoadPinnedSetlistsAsync();
    }

    private bool CanTogglePin() => _loadedSetlistId > 0;

    /// <summary>
    /// „Przypnij tydzień" wykonane — z podsumowaniem 7 dni. Okno pokazuje je w oknie dialogowym,
    /// komenda z Pilota odsyła je ackiem; logika przypinania siedzi w <see cref="PilotPinWeek"/>,
    /// więc obie ścieżki robią DOKŁADNIE to samo.
    /// </summary>
    public event Action<PilotPinWeek.Result>? WeekPinned;

    /// <summary>
    /// Wspólny rdzeń przycisku i komendy <c>pin_next_week</c>: przypięcie + odświeżenie UI
    /// + rozgłoszenie zmian do Pilotów. Zwraca podsumowanie tygodnia.
    /// </summary>
    public async Task<PilotPinWeek.Result> PinNextWeekAsync(bool announce = true)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var diocese = await PilotPinWeek.DioceseAsync(_db);
        var result = await PilotPinWeek.RunAsync(_db, today, diocese);

        foreach (var id in result.ChangedIds.Concat(result.AlsoBroadcastIds)) SetlistPinChanged?.Invoke(id, true, result.WeeklyIds.Contains(id));

        await LoadPinnedSetlistsAsync();
        await LoadSetlistGroupsAsync();
        if (announce) WeekPinned?.Invoke(result);
        return result;
    }

    [RelayCommand]
    private async Task PinNextWeek() => await PinNextWeekAsync();

    [RelayCommand]
    private async Task PinSetlistFromSearch(Setlist setlist)
    {
        setlist.IsPinned = true;
        await SetPinnedAsync(setlist, true);
        await LoadPinnedSetlistsAsync();
    }

    [RelayCommand]
    private async Task UnpinSetlist(Setlist setlist)
    {
        setlist.IsPinned = false;
        await SetPinnedAsync(setlist, false);
        if (setlist.Id == _loadedSetlistId) IsCurrentSetlistPinned = false;
        await LoadPinnedSetlistsAsync();
    }

    // ─── Lista „Ostatnie" (ostatnio wyświetlane pieśni) ───────────────────────

    [ObservableProperty] private ObservableCollection<Song> _recentSongs = [];
    [ObservableProperty] private bool _isRecentPopupOpen;

    [RelayCommand]
    private async Task OpenRecentSongs()
    {
        RecentSongs = new ObservableCollection<Song>(await _db.GetRecentSongsAsync(10));
        IsRecentPopupOpen = true;
    }

    [RelayCommand]
    private async Task DisplayRecentSong(Song song)
    {
        IsRecentPopupOpen = false;
        _displayedSetlistItem = null;
        await LoadVersesAsync(song.Id);
    }

    // ─── Notatka dla zmienników ────────────────────────────────────────────────

    [ObservableProperty] private string _operatorNote = "";
    [ObservableProperty] private bool _isNotePopupOpen;
    [ObservableProperty] private bool _isNoteUnread;

    private string _noteAtOpen = "";

    public bool HasOperatorNote => !string.IsNullOrWhiteSpace(OperatorNote);
    partial void OnOperatorNoteChanged(string value) => OnPropertyChanged(nameof(HasOperatorNote));

    public async Task LoadOperatorNoteAsync()
    {
        OperatorNote = await _db.GetSettingAsync("operator_note") ?? "";
        IsNoteUnread = HasOperatorNote && await _db.GetSettingAsync("operator_note_unread") == "1";
    }

    [RelayCommand]
    private void ToggleNotePopup() => IsNotePopupOpen = !IsNotePopupOpen;

    /// <summary>Otwarcie popupu = przeczytanie: gaśnie czerwone podświetlenie.</summary>
    public void MarkNoteOpened()
    {
        _noteAtOpen = OperatorNote;
        IsNoteUnread = false;
        _ = _db.SaveSettingAsync("operator_note_unread", "0");
    }

    [RelayCommand]
    private async Task SaveOperatorNote()
    {
        await _db.SaveSettingAsync("operator_note", OperatorNote ?? "");
        if (OperatorNote != _noteAtOpen)
        {
            // Zmieniona treść przy zamknięciu → nieprzeczytana dla następnej osoby (pusta nie świeci)
            IsNoteUnread = HasOperatorNote;
            await _db.SaveSettingAsync("operator_note_unread", IsNoteUnread ? "1" : "0");
        }
    }

    /// <summary>
    /// Zestaw usunięto poza aplikacją (Pilot). Treść na ekranie zostaje — tak jak przy usuwaniu
    /// z wyszukiwarki — ale znika powiązanie z rekordem w bazie (kolejny ZAPISZ = nowy zestaw)
    /// i odświeża się lista PRZYPIĘTE, żeby nie zostały kafelki wskazujące na nieistniejący zestaw.
    /// </summary>
    public async Task OnSetlistDeletedExternallyAsync(int setlistId)
    {
        if (_loadedSetlistId == setlistId)
        {
            SetLoadedSetlist(0, null);
            IsCurrentSetlistPinned = false;
            TogglePinSetlistCommand.NotifyCanExecuteChanged();
        }
        await LoadPinnedSetlistsAsync();
    }

    [RelayCommand]
    private async Task LoadPinnedSetlistAsync(Setlist setlist)
    {
        var full = await _db.GetSetlistWithItemsAsync(setlist.Id);
        if (full == null) return;
        await _db.SaveSettingAsync("last_setlist_id", setlist.Id.ToString());
        SetLoadedSetlist(full.Id, full.Name);
        ReplaceSetlistItems(full.Items);
        SetlistName = full.Name;
        SetlistGroup = full.Group ?? string.Empty;
        IsCurrentSetlistPinned = full.IsPinned;
        TogglePinSetlistCommand.NotifyCanExecuteChanged();
        await LoadSetlistGroupsAsync();
        if (SetlistItems.Count > 0) LoadSongFromSetlist(SetlistItems[0]);
    }

    private async Task LoadSetlistGroupsAsync()
    {
        var csv = await _db.GetSettingAsync("setlist_groups") ?? string.Empty;
        var groups = csv.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(g => g.Trim())
                        .Where(g => !string.IsNullOrEmpty(g))
                        .Distinct()
                        .OrderBy(g => g)
                        .ToList();
        SetlistGroups = new ObservableCollection<string>(groups);
        GroupItems = new ObservableCollection<GroupEditorItem>(
            groups.Select(g => new GroupEditorItem { OriginalName = g }));
    }

    // Zarządzanie grupami zestawów

    [ObservableProperty] private ObservableCollection<GroupEditorItem> _groupItems = [];
    [ObservableProperty] private bool _isGroupPopupOpen = false;

    [RelayCommand]
    private void OpenGroupPopup() => IsGroupPopupOpen = true;

    [RelayCommand]
    private void AddNewGroupInline()
    {
        foreach (var g in GroupItems) g.IsEditing = false;
        GroupItems.Insert(0, new GroupEditorItem { OriginalName = string.Empty, IsEditing = true });
    }

    [RelayCommand]
    private void StartEditGroup(GroupEditorItem item)
    {
        foreach (var g in GroupItems) if (g != item) g.IsEditing = false;
        item.IsEditing = true;
    }

    [RelayCommand]
    private async Task SaveGroupAsync(GroupEditorItem item)
    {
        var name = item.EditName.Trim();
        if (string.IsNullOrEmpty(name)) { GroupItems.Remove(item); return; }
        item.OriginalName = name;
        item.IsEditing = false;
        await PersistGroupsAsync();
        await ReloadGroupsAfterLocalEditAsync();
    }

    [RelayCommand]
    private async Task DeleteGroupAsync(GroupEditorItem item)
    {
        GroupItems.Remove(item);
        await PersistGroupsAsync();
        await ReloadGroupsAfterLocalEditAsync();
    }

    [RelayCommand]
    private void CancelEditGroup(GroupEditorItem item)
    {
        if (string.IsNullOrEmpty(item.OriginalName))
            GroupItems.Remove(item);
        else
            item.IsEditing = false;
    }

    private async Task PersistGroupsAsync()
    {
        var csv = string.Join(",", GroupItems
            .Where(g => !string.IsNullOrEmpty(g.OriginalName))
            .Select(g => g.OriginalName));
        await _db.SaveSettingAsync("setlist_groups", csv);
    }

    // Klawiatura

    public bool HandleKey(Key key, ModifierKeys modifiers)
    {
        // Space is kept as a secondary hardcoded alias for slide_next (remote controls)
        if (_shortcuts.IsMatch(key, modifiers, ShortcutService.SlideNext)
            || (key == Key.Space && modifiers == ModifierKeys.None))
        { NextSlide(); return true; }

        if (_shortcuts.IsMatch(key, modifiers, ShortcutService.SlidePrev))
        { PrevSlide(); return true; }

        if (_shortcuts.IsMatch(key, modifiers, ShortcutService.SongNext))
        { NextSong(); return true; }

        if (_shortcuts.IsMatch(key, modifiers, ShortcutService.SongPrev))
        { PrevSong(); return true; }

        if (_shortcuts.IsMatch(key, modifiers, ShortcutService.Blank))
        { ToggleBlank(); return true; }

        if (_shortcuts.IsMatch(key, modifiers, ShortcutService.SetlistShow))
        {
            if (SelectedSetlistItem is { } selected) LoadSongFromSetlist(selected);
            return true;
        }

        // Home always goes to first slide (not configurable)
        if (key == Key.Home && _slides.Count > 0)
        { GoToSlide(0); return true; }

        // Klawisze 1–0: skok do N-tej zwrotki
        int digit = key switch {
            Key.D1 or Key.NumPad1 => 1,
            Key.D2 or Key.NumPad2 => 2,
            Key.D3 or Key.NumPad3 => 3,
            Key.D4 or Key.NumPad4 => 4,
            Key.D5 or Key.NumPad5 => 5,
            Key.D6 or Key.NumPad6 => 6,
            Key.D7 or Key.NumPad7 => 7,
            Key.D8 or Key.NumPad8 => 8,
            Key.D9 or Key.NumPad9 => 9,
            Key.D0 or Key.NumPad0 => 0,
            _ => -1
        };
        if (digit < 0) return false;
        HandleNumericKey(digit);
        return true;
    }

    private DispatcherTimer? _slideJumpTimer;
    private int _pendingJumpDigit = -1;

    public void HandleNumericKey(int digit)
    {
        if (_pendingJumpDigit >= 0)
        {
            int target = _pendingJumpDigit * 10 + digit;
            CancelPendingJump();
            JumpToSlideByNumber(target);
        }
        else if (_slides.Count > 10 && (digit == 1 || digit == 2))
        {
            _pendingJumpDigit = digit;
            _slideJumpTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _slideJumpTimer.Tick += (_, _) => { CancelPendingJump(); JumpToSlideByNumber(digit); };
            _slideJumpTimer.Start();
        }
        else
        {
            int target = digit == 0 ? 10 : digit;
            CancelPendingJump();
            JumpToSlideByNumber(target);
        }
    }

    private void CancelPendingJump()
    {
        _slideJumpTimer?.Stop();
        _slideJumpTimer = null;
        _pendingJumpDigit = -1;
    }

    private void JumpToSlideByNumber(int number)
    {
        // Zbierz kolejność VerseIndex tylko dla nie-refrenów, zachowując kolejność wystąpień
        var verseIndices = _slides
            .Where(s => !s.IsChorusSlide)
            .Select(s => s.VerseIndex)
            .Distinct()
            .ToList();

        if (number < 1 || number > verseIndices.Count) return;
        int targetVerseIndex = verseIndices[number - 1];
        int idx = _slides.FindIndex(s => s.VerseIndex == targetVerseIndex);
        if (idx >= 0)
            GoToSlide(idx);
    }

    // Helpers

    /// <summary>
    /// JEDYNE miejsce podmieniające instancję kolekcji <see cref="Categories"/>. Podmiana zeruje
    /// <c>SelectedItem</c> ComboBoksa w edytorze pieśni, więc zaraz po niej przywracamy wybór
    /// operatora z <see cref="_editCategoryId"/>. Rozsypanie tego po kilku metodach już raz
    /// dało cichą utratę przypisania pieśni do kategorii.
    /// </summary>
    private void ReplaceCategories(IEnumerable<Category> list)
    {
        _reloadingCategories = true;
        try
        {
            Categories = new ObservableCollection<Category>(list);
            if (!IsEditMode) return;
            // Gdy kategorii już nie ma (skasowana w oknie albo z tabletu), pieśń NAPRAWDĘ zostaje
            // bez kategorii; wtedy i tylko wtedy czyścimy zapamiętany wybór.
            var restored = _editCategoryId is int id ? Categories.FirstOrDefault(c => c.Id == id) : null;
            EditCategory = restored;
            if (restored == null) _editCategoryId = null;
        }
        finally { _reloadingCategories = false; }
    }

    private async Task LoadCategoriesAsync()
    {
        var list = await _db.GetCategoriesAsync();
        ReplaceCategories(list);

        var items = list
            .Select(c => new CategoryEditorItem { Id = c.Id, Number = c.Number, Name = c.Name })
            .ToList();

        // Wirtualna pozycja „Bez kategorii" — TYLKO gdy takie pieśni istnieją. Inaczej pieśni
        // odczepione od usuniętej kategorii byłyby niewidoczne poza wyszukiwarką.
        bool hasUncategorized = await _db.CountUncategorizedSongsAsync() > 0;
        if (hasUncategorized)
            items.Add(new CategoryEditorItem
            {
                Id       = CategoryEditorItem.UncategorizedId,
                Number   = int.MaxValue,
                Name     = Loc("Category.Uncategorized", "Bez kategorii"),
                IsVirtual = true
            });
        else if (_showingUncategorized)
        {
            // Pozycja właśnie zniknęła (ostatnia pieśń bez kategorii dostała kategorię albo
            // została skasowana) — bez tego kolumna PIEŚNI zostawała pusta i bez zaznaczenia,
            // a operator nie miał czego kliknąć, żeby wrócić.
            _showingUncategorized = false;
            Songs = [];
        }

        CategoryItems = new ObservableCollection<CategoryEditorItem>(items);
        RefreshCategoryMoveFlags();
    }

    /// <summary>
    /// Tekst z zasobów lokalizacji (klucz w Strings.pl/en/es); fallback gdy klucza nie ma
    /// albo gdy nie działamy pod aplikacją WPF (harness protokołu).
    /// </summary>
    private static string Loc(string key, string fallback) =>
        System.Windows.Application.Current?.TryFindResource(key) as string is { Length: > 0 } s
            ? s : fallback;

    // ─── Sortowanie list pieśni ───────────────────────────────────────────────

    /// SQLite sortuje binarnie (Ś/Ł/Ż za "Z") — sortujemy po stronie klienta polską kulturą
    private static readonly StringComparer PlComparer =
        StringComparer.Create(new System.Globalization.CultureInfo("pl-PL"), ignoreCase: true);

    /// "number" (śpiewnik: numerowane rosnąco, potem reszta alfabetycznie) lub "alpha"
    [ObservableProperty] private string _songSortMode = "number";

    partial void OnSongSortModeChanged(string value)
    {
        _ = _db.SaveSettingAsync("song_sort", value);
        Songs = new ObservableCollection<Song>(SortSongs(Songs));
    }

    [RelayCommand] private void SetSongSort(string mode) => SongSortMode = mode;

    private IEnumerable<Song> SortSongs(IEnumerable<Song> songs) =>
        SongSortMode == "alpha"
            ? songs.OrderBy(s => s.Title, PlComparer)
            : songs.OrderBy(s => s.Number == 0 ? 1 : 0)
                   .ThenBy(s => s.Number)
                   .ThenBy(s => s.Title, PlComparer);

    private async Task LoadSongsAsync(int categoryId)
    {
        var list = categoryId == CategoryEditorItem.UncategorizedId
            ? await _db.GetUncategorizedSongsAsync()
            : await _db.GetSongsByCategoryAsync(categoryId);
        ShowSongCategory = false;
        Songs = new ObservableCollection<Song>(SortSongs(list));
    }

    /// <summary>
    /// Przeładowuje listę PIEŚNI dla tego, co jest wybrane w kolumnie KATEGORIE — łącznie
    /// z wirtualną pozycją „Bez kategorii". JEDNO miejsce, bo rozsypanie tego po komendach
    /// zostawiłoby listę „bez kategorii" nieodświeżoną po edycji pieśni.
    /// </summary>
    private async Task ReloadCurrentSongListAsync()
    {
        if (_showingUncategorized) await LoadSongsAsync(CategoryEditorItem.UncategorizedId);
        else if (SelectedCategory != null) await LoadSongsAsync(SelectedCategory.Id);
    }

    private async Task RunDebouncedSearchAsync(string query)
    {
        _searchCts.Cancel();
        _searchCts.Dispose();
        _searchCts = new CancellationTokenSource();
        var ct = _searchCts.Token;
        try
        {
            await Task.Delay(300, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(query))
        {
            await ReloadCurrentSongListAsync();
            return;
        }
        var list = await _db.SearchSongsAsync(query, ct);
        // Wyszukiwanie po numerze ma własny porządek (dokładne trafienie pierwsze) — nie przesortowuj
        var hasNumber = SongSearch.Parse(query).NumberPrefix != null;
        ShowSongCategory = true;
        Songs = new ObservableCollection<Song>(hasNumber ? list : SortSongs(list));
    }

    /// <param name="keepPosition">
    /// true = przeładowanie tej samej, właśnie poprawionej pieśni: pozycję slajdu ustala kotwica
    /// zwrotka/część w <see cref="RebuildSlides"/> (operator zostaje na swojej zwrotce), więc nie
    /// przestawiamy potem indeksu ani na początek, ani na <paramref name="restoreSlide"/>.
    /// </param>
    private async Task LoadVersesAsync(
        int songId, bool goToLast = false, int restoreSlide = -1, bool keepPosition = false)
    {
        _loadingVerses = true;
        var song = await _db.GetSongWithVersesAsync(songId);
        if (song == null) { _loadingVerses = false; return; }
        bool otherSong = _loadedSongId != songId; // względem tego, co jest w slajdach, nie zaznaczenia na liście
        SelectedSong = song;
        _loadingVerses = false;
        _ = _db.TouchSongUsageAsync(songId); // lista „Ostatnie" — fire-and-forget

        // Filtr wydania lekcjonarza: psalm-pieśń niesie zwrotki OBU wydań (N/S), pokazujemy tylko
        // wybrane + wspólne (Lekcjonarz == null). Dla zwykłych pieśni (wszystkie null) bez zmian.
        var edition = LectionaryFilter.Normalize(await _db.GetSettingAsync("lectionary"));
        var baseVerses = LectionaryFilter.Apply(song.Verses.OrderBy(v => v.Position), edition);
        List<Verse> ordered = baseVerses;

        if (!string.IsNullOrEmpty(song.PlayOrderJson))
        {
            try
            {
                var indices = JsonSerializer.Deserialize<List<int>>(song.PlayOrderJson) ?? [];
                var expanded = indices.Where(i => i >= 0 && i < baseVerses.Count).Select(i => baseVerses[i]).ToList();
                if (expanded.Count > 0) ordered = expanded;
            }
            catch { }
        }

        var psalmCategoryId = _db.GetSettings().PsalmCategoryId;
        IsPsalmMode = psalmCategoryId > 0 && song.CategoryId == psalmCategoryId;
        ProjectedSlide = null;

        // Dopiero tu: await wyżej oddaje sterowanie, a Verses/_slides nadal są poprzedniej pieśni
        _loadedSongId = songId;
        _loadedFontSizeOverride = song.FontSizeOverride;
        Verses = new ObservableCollection<Verse>(ordered);
        // Kotwica zostaje tylko przy keepPosition/restoreSlide; inaczej start od zera (bez mignięcia starej zwrotki)
        RebuildSlides(resetPosition: otherSong || (!keepPosition && restoreSlide < 0));
        // Kotwica w RebuildSlides już ustawiła slajd i wypchnęła go na projektor
        if (keepPosition) return;
        if (_slides.Count > 0)
        {
            if (restoreSlide >= 0)
                GoToSlide(Math.Min(restoreSlide, _slides.Count - 1));
            else
                GoToSlide(goToLast ? _slides.Count - 1 : 0);
        }
    }

    [ObservableProperty] private ObservableCollection<Slide> _slideList = [];

    /// <summary>
    /// Przeładowuje bieżącą pieśń z bazy — używane po zmianie wydania lekcjonarza w USTAWIENIACH:
    /// filtr zwrotek (<see cref="LectionaryFilter"/>) działa w <see cref="LoadVersesAsync"/>, więc
    /// samo <c>RebuildSlides</c> nie wystarczy (kolekcja <c>Verses</c> jest już przefiltrowana).
    /// Zachowuje pozycję kotwicą slajdu.
    /// </summary>
    public async Task ReloadCurrentSongAsync()
    {
        if (_loadedSongId is not { } loadedId) return;
        await LoadVersesAsync(loadedId, keepPosition: true);
    }

    /// <summary>
    /// Przebudowuje listę slajdów i wypycha bieżący slajd na projektor OD RAZU (zmiana wyglądu i poprawka
    /// treści muszą być widoczne natychmiast). Pozycję utrzymuje kotwica zwrotka/część (<see cref="SlideAnchor"/>).
    /// </summary>
    public void RebuildSlides(bool resetPosition = false)
    {
        // resetPosition: zmiana pieśni — stara kotwica (zwrotka z POPRZEDNIEJ pieśni) nie może przeskoczyć nowej
        int prevIndex = resetPosition ? -1 : CurrentSlideIndex;
        // Kotwica pozycji: trzymamy zwrotkę/część, bo po edycji treści indeks może wskazać inną zwrotkę
        var anchor = prevIndex >= 0 && prevIndex < _slides.Count
            ? (_slides[prevIndex].VerseIndex, _slides[prevIndex].PartIndex)
            : (VerseIndex: -1, PartIndex: 0);
        var dbSettings = _db.GetSettings();
        var settings = BuildLayoutSettings(dbSettings);
        bool hardFont = _loadedFontSizeOverride.HasValue;
        if (hardFont)
            settings.FontSize = _loadedFontSizeOverride!.Value;
        double Fit(string t, SlideLayoutSettings s) =>
            hardFont ? settings.FontSize : SlideLayoutService.ComputeFitFontSize(t, s);
        var previewOnlyTagNames = dbSettings.TextTags
            .Where(t => t.PreviewOnly && !string.IsNullOrEmpty(t.Name))
            .Select(t => t.Name.ToLower())
            .ToList();
        if (IsPsalmMode)
        {
            // Zwrotki psalmu: ForceSingleSlide + auto-fit (cały tekst na jednym slajdzie)
            // Refren/aklamacja psalmu (Type "c"): POWIĘKSZONY — FontSize × psalm_refrain_scale/100
            // jako sufit, a gdy tak duży nie wchodzi na JEDEN slajd, czcionka maleje (nigdy nie
            // dzielimy refrenu — wierni widzą na ekranie tylko jego). Zob. PsalmRefrain.
            // Pieśń ze sztywną czcionką (FontSizeOverride) zostaje przy dawnym zachowaniu: refren
            // w rozmiarze sztywnym, bez skali i bez dopasowania — operator świadomie wyłączył
            // dopasowanie dla tej pieśni.
            var verseSettings = new SlideLayoutSettings
            {
                FontFamily = settings.FontFamily, FontBold = settings.FontBold,
                FontSize = settings.FontSize, LineHeightMultiplier = settings.LineHeightMultiplier,
                SlideWidth = settings.SlideWidth, SlideHeight = settings.SlideHeight,
                MarginH = settings.MarginH, MarginV = settings.MarginV,
                ForceSingleSlide = true, AutoFit = settings.AutoFit
            };
            var chorusSettings = new SlideLayoutSettings
            {
                FontFamily = settings.FontFamily, FontBold = settings.FontBold,
                FontSize = settings.FontSize, LineHeightMultiplier = settings.LineHeightMultiplier,
                SlideWidth = settings.SlideWidth, SlideHeight = settings.SlideHeight,
                MarginH = settings.MarginH, MarginV = settings.MarginV,
                ForceSingleSlide = !hardFont, AutoFit = false
            };
            double chorusCeiling = PsalmRefrain.CeilingFontSize(settings.FontSize, dbSettings.PsalmRefrainScale);
            double ChorusFit(string t) => hardFont
                ? settings.FontSize
                : SlideLayoutService.ComputeCappedFitFontSize(t, chorusSettings, chorusCeiling);
            var psalmSlides = new List<Slide>();
            for (int vi = 0; vi < Verses.Count; vi++)
            {
                if (Verses[vi].Type == "img")
                {
                    psalmSlides.Add(new Slide { VerseIndex = vi, PartIndex = 0, ImagePath = Verses[vi].ImagePath });
                    continue;
                }
                bool isChorus = Verses[vi].Type == "c";
                var s = isChorus ? chorusSettings : verseSettings;
                var parts = SlideLayoutService.SplitVerse(Verses[vi].Text, s);
                for (int pi = 0; pi < parts.Count; pi++)
                    psalmSlides.Add(new Slide
                    {
                        Text = parts[pi],
                        FontSize = isChorus ? ChorusFit(parts[pi]) : Fit(parts[pi], s),
                        VerseIndex = vi,
                        PartIndex = pi
                    });
            }
            // Wyrównaj czcionkę zwrotek psalmu (refreny mają własny rozmiar — PsalmRefrain)
            var psalmVerseSlides = psalmSlides
                .Where(s => !s.IsImageSlide && Verses[s.VerseIndex].Type != "c")
                .ToList();
            SlideFontFit.Unify(psalmVerseSlides, settings.FitScope);

            _slides = psalmSlides;
        }
        else
        {
            // Buduj per-verse: typ "p" (prywatna) dostaje ForceSingleSlide=true
            var privateSettings = new SlideLayoutSettings
            {
                FontFamily = settings.FontFamily, FontBold = settings.FontBold,
                FontSize = settings.FontSize, LineHeightMultiplier = settings.LineHeightMultiplier,
                SlideWidth = settings.SlideWidth, SlideHeight = settings.SlideHeight,
                MarginH = settings.MarginH, MarginV = settings.MarginV,
                ForceSingleSlide = true, AutoFit = settings.AutoFit
            };
            var allSlides = new List<Slide>();
            var normalSlides = new List<Slide>();
            var privateSlides = new List<Slide>();
            for (int vi = 0; vi < Verses.Count; vi++)
            {
                if (Verses[vi].Type == "img")
                {
                    allSlides.Add(new Slide { VerseIndex = vi, PartIndex = 0, ImagePath = Verses[vi].ImagePath });
                    continue;
                }
                var isPrivate = Verses[vi].Type == "p";
                var s = isPrivate ? privateSettings : settings;
                var originalText = Verses[vi].Text;
                var strippedText = previewOnlyTagNames.Count > 0
                    ? SlideLayoutService.StripPreviewOnlyTags(originalText, previewOnlyTagNames)
                    : originalText;
                bool hasPreviewOnly = strippedText != originalText;

                if (hasPreviewOnly && string.IsNullOrWhiteSpace(strippedText))
                {
                    // Cała zwrotka jest preview-only: jeden slajd z treścią (bez markerów),
                    // wycieniony w liście, projektor trzyma poprzedni slajd (jak psalm)
                    var content = SlideLayoutService.ExtractPreviewOnlyContent(originalText, previewOnlyTagNames);
                    var opSettings = new SlideLayoutSettings
                    {
                        FontFamily = s.FontFamily, FontBold = s.FontBold,
                        FontSize = s.FontSize, LineHeightMultiplier = s.LineHeightMultiplier,
                        SlideWidth = s.SlideWidth, SlideHeight = s.SlideHeight,
                        MarginH = s.MarginH, MarginV = s.MarginV,
                        ForceSingleSlide = true, AutoFit = s.AutoFit
                    };
                    allSlides.Add(new Slide
                    {
                        Text = content,
                        FontSize = Fit(content, opSettings),
                        VerseIndex = vi, PartIndex = 0,
                        OperatorText = content,
                        IsPreviewOnlySlide = true
                    });
                }
                else if (hasPreviewOnly)
                {
                    // Częściowa preview-only: projektor widzi stripped, operator dostaje wyekstrahowany hint
                    var hint = SlideLayoutService.ExtractPreviewOnlyContent(originalText, previewOnlyTagNames);
                    var opSettings = new SlideLayoutSettings
                    {
                        FontFamily = s.FontFamily, FontBold = s.FontBold,
                        FontSize = s.FontSize, LineHeightMultiplier = s.LineHeightMultiplier,
                        SlideWidth = s.SlideWidth, SlideHeight = s.SlideHeight,
                        MarginH = s.MarginH, MarginV = s.MarginV,
                        ForceSingleSlide = true, AutoFit = s.AutoFit
                    };
                    var hintFontSize = Fit(hint, opSettings);
                    var parts = SlideLayoutService.SplitVerse(strippedText, s);
                    for (int pi = 0; pi < parts.Count; pi++)
                    {
                        var slide = new Slide
                        {
                            Text = parts[pi],
                            FontSize = Fit(parts[pi], s),
                            VerseIndex = vi, PartIndex = pi,
                            OperatorText = hint, OperatorFontSize = hintFontSize
                        };
                        allSlides.Add(slide);
                        if (isPrivate) privateSlides.Add(slide);
                        else normalSlides.Add(slide);
                    }
                }
                else
                {
                    var parts = SlideLayoutService.SplitVerse(originalText, s);
                    for (int pi = 0; pi < parts.Count; pi++)
                    {
                        var slide = new Slide
                        {
                            Text = parts[pi],
                            FontSize = Fit(parts[pi], s),
                            VerseIndex = vi, PartIndex = pi
                        };
                        allSlides.Add(slide);
                        if (isPrivate) privateSlides.Add(slide);
                        else normalSlides.Add(slide);
                    }
                }
            }
            // Normalizuj czcionkę w każdej grupie osobno (pomijaj obrazki i slajdy preview-only)
            var normalSlidesForFont = normalSlides.Where(s => !s.IsImageSlide && !s.IsPreviewOnlySlide).ToList();
            SlideFontFit.Unify(normalSlidesForFont, settings.FitScope);
            SlideFontFit.Unify(privateSlides, settings.FitScope);
            _slides = allSlides;
        }

        var typeCounts = new Dictionary<string, int>();
        var verseLabels = Verses.Select(v =>
        {
            typeCounts[v.Type] = typeCounts.GetValueOrDefault(v.Type) + 1;
            return v.Type switch
            {
                "c" => typeCounts[v.Type] == 1 ? "R" : $"R{typeCounts[v.Type]}",
                "b" => typeCounts[v.Type] == 1 ? "B" : $"B{typeCounts[v.Type]}",
                "p" => typeCounts[v.Type] == 1 ? "P" : $"P{typeCounts[v.Type]}",
                "img" => "🖼",
                _ => typeCounts[v.Type].ToString()
            };
        }).ToArray();
        foreach (var slide in _slides)
        {
            if (slide.VerseIndex >= 0 && slide.VerseIndex < verseLabels.Length)
                slide.Label = verseLabels[slide.VerseIndex];
            if (slide.VerseIndex >= 0 && slide.VerseIndex < Verses.Count)
            {
                slide.VerseType = Verses[slide.VerseIndex].Type;
                slide.BackgroundImagePath = Verses[slide.VerseIndex].BackgroundImagePath;
            }
        }

        SlideList = new ObservableCollection<Slide>(_slides);
        OnPropertyChanged(nameof(CanLoop));

        int restored = SlideAnchor.Resolve(
            anchor.VerseIndex, anchor.PartIndex, prevIndex,
            _slides.Select(s => (s.VerseIndex, s.PartIndex)).ToList());

        CurrentSlideIndex = -1; // wymuś wypchnięcie nawet gdy indeks się nie zmienił (nowe obiekty Slide)
        OnPropertyChanged(nameof(SlideInfo));
        if (restored >= 0) GoToSlide(restored);
    }

    private void GoToSlide(int index)
    {
        if (index < 0 || index >= _slides.Count) return;
        CurrentSlideIndex = index; // OnCurrentSlideIndexChanged obsługuje projekcję
    }

    private void LoadSongFromSetlist(SetlistItem item, bool goToLast = false)
    {
        if (item.IsImageItem)
        {
            SelectedSetlistItem = item;
            LoadImageFromSetlist(item);
            return;
        }
        if (item.IsTextItem)
        {
            LoadTextFromSetlist(item, goToLast);
            return;
        }
        if (!item.SongId.HasValue) return;
        // Slajd wracamy tylko dla tej samej POZYCJI zestawu — ta sama pieśń wpisana drugi raz startuje od początku
        bool sameSong = _loadedSongId == item.SongId.Value && ReferenceEquals(_displayedSetlistItem, item);
        _loadingFromSetlist = true;
        SelectedSetlistItem = item;
        _displayedSetlistItem = item;
        _loadingFromSetlist = false;
        _ = LoadVersesAsync(item.SongId.Value, goToLast, restoreSlide: sameSong ? CurrentSlideIndex : -1);
    }

    /// <summary>
    /// Tekst jednorazowy: zwrotki budowane w pamięci (bez zapisu w bazie),
    /// dalej ta sama ścieżka co przy pieśni — RebuildSlides → SlideLayoutService (tagi, preview-only, auto-fit).
    /// </summary>
    private void LoadTextFromSetlist(SetlistItem item, bool goToLast = false)
    {
        SelectedSetlistItem = item;
        _displayedSetlistItem = item;
        _loadedSongId = null;
        _loadedFontSizeOverride = null;
        // Transient Song (Id = 0, nigdy nie zapisywany) — żeby pasek/pilot pokazały tytuł elementu
        SelectedSong = new Song { Id = 0, Title = item.CustomTitle ?? string.Empty };
        IsPsalmMode = false;
        ProjectedSlide = null;
        Verses = new ObservableCollection<Verse>(SplitTextToVerses(item.CustomText));
        RebuildSlides(resetPosition: true); // bez resetu stary indeks trafiałby na projektor przed GoToSlide
        if (_slides.Count > 0) GoToSlide(goToLast ? _slides.Count - 1 : 0);
    }

    private void LoadImageFromSetlist(SetlistItem item)
    {
        StopLoop(); // element-obrazek nie ma slajdów, więc indeks się nie zmieni
        Verses.Clear();
        _slides.Clear();
        SlideList = new ObservableCollection<Slide>();
        // Stan poprzedniej pieśni zerujemy przed SetImageSlide (indeks -1 niczego nie projektuje) — inaczej Prev/Next działają na starym
        SelectedSong = null;
        _loadedSongId = null;
        _loadedFontSizeOverride = null;
        _displayedSetlistItem = item;
        IsPsalmMode = false;
        ProjectedSlide = null;
        CurrentSlideIndex = -1;
        OnPropertyChanged(nameof(CanLoop));
        _projection.ClearOperatorSlide();
        _projection.SetImageSlide(item.ImagePath!);
    }

    /// <summary>Czy okno projekcji jest otwarte (pole raportu <c>status_data</c> dla Pilota).</summary>
    public bool IsProjectionOpen => _projectionWindow != null;

    /// <summary>Ekran, na którym stoi projekcja; -1 gdy okno zamknięte.</summary>
    public int ProjectionScreenIndex { get; private set; } = -1;

    /// <summary>Liczba podłączonych ekranów — dla diagnostyki zdalnej.</summary>
    public static int ScreenCount => WpfScreenHelper.Screen.AllScreens.Count();

    /// <summary>
    /// Ratunek z Pilota: projekcja padła, zminimalizowała się albo trzeba ją przenieść na inny
    /// ekran. Gdy okno JUŻ ISTNIEJE, sama <see cref="OpenProjectionWindowAsync"/> wychodziła od
    /// razu i komenda ratunkowa kłamała ackiem — a to jedyna droga do naprawy obrazu na mini PC.
    /// Dlatego tutaj okno wraca do stanu użytecznego: odminimalizowane, na właściwym ekranie,
    /// z aktualnym <c>Topmost</c>.
    /// </summary>
    public async Task OpenProjectionFromRemoteAsync()
    {
        if (_projectionWindow == null) { await OpenProjectionWindowAsync(); return; }

        var w = _projectionWindow;
        w.Topmost = AppModeRules.ShouldProjectionBeTopmost(AppMode.Current);
        if (w.WindowState == System.Windows.WindowState.Minimized)
            w.WindowState = System.Windows.WindowState.Normal;

        // Ekran mógł się zmienić (przepięty kabel / inne ustawienie) — postaw okno tam,
        // gdzie mówi ustawienie, dokładnie jak przy otwieraniu od zera.
        var screens = WpfScreenHelper.Screen.AllScreens.ToList();
        int screenIndex = int.TryParse(await _db.GetSettingAsync("projection_screen"), out var idx) ? idx : 1;
        w.MoveToSecondaryScreen(screenIndex);
        ProjectionScreenIndex = screenIndex < screens.Count ? screenIndex : screens.Count - 1;
        w.Show();

        // Nowy ekran = możliwie INNE DPI (laptop 150% + rzutnik 100%). Wymiary i transformatę
        // czytamy dopiero po ustabilizowaniu okna na docelowym monitorze — inaczej dostaniemy
        // DPI poprzedniego ekranu i podział slajdów rozjedzie się z obrazem.
        var target = screenIndex < screens.Count ? screens[screenIndex] : screens.Last();
        await w.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        ApplyProjectionMetrics(ScreenMetrics(target, w));

        RebuildSlides();
        AppLog.Write("Pilot", $"open_projection: okno już istniało — przywrócone na ekranie {ProjectionScreenIndex}");
    }

    /// <summary>Ratunek z Pilota: zamknięcie okna projekcji.</summary>
    public void CloseProjectionFromRemote() => CloseProjectionWindow();

    private async Task OpenProjectionWindowAsync()
    {
        if (_projectionWindow != null) return;
        var screenIndexStr = await _db.GetSettingAsync("projection_screen");
        int screenIndex = int.TryParse(screenIndexStr, out var idx) ? idx : 1;

        var screens = WpfScreenHelper.Screen.AllScreens.ToList();
        var target = screenIndex < screens.Count ? screens[screenIndex] : screens.Last();

        // Wstępna wartość na wypadek gdyby PresentationSource nie był dostępny.
        // Layout liczymy w FIZYCZNYCH pikselach ekranu (target.Bounds), a skalę bierzemy
        // ze stosunku DIU do pikseli — jedyne, co da się policzyć zanim okno stanie na monitorze.
        ApplyProjectionMetrics(ScreenMetrics(target, null));

        _projectionWindow = new ProjectionWindow(_projection);
        _projectionWindow.ShowInTaskbar = false;
        // Tryb serwerowy: jedyny ekran JEST projekcją — nic nie może na nią wejść.
        _projectionWindow.Topmost = AppModeRules.ShouldProjectionBeTopmost(AppMode.Current);
        _projectionWindow.Closed += (_, _) => { _projectionWindow = null; ProjectionScreenIndex = -1; };
        // Skala pulpitu zmieniona przy WŁĄCZONEJ aplikacji (albo przepięty kabel do monitora
        // o innym DPI) — bez przeliczenia transformata zostałaby ze starą wartością i obraz
        // wyszedłby poza ekran. Rozdzielczość fizyczna się nie zmienia, więc podział slajdów
        // zostaje ten sam; przebudowa jest tu wyłącznie na wypadek zmiany samych wymiarów.
        _projectionWindow.DpiChanged += (_, e) => OnProjectionDpiChanged(e.NewDpi);
        ProjectionScreenIndex = screenIndex < screens.Count ? screenIndex : screens.Count - 1;
        _projectionWindow.MoveToSecondaryScreen(screenIndex);
        _projectionWindow.Show();

        // Jeden monitor (tylko tryb dual) — zminimalizuj okno projekcji żeby nie przykrywało aplikacji.
        // Użytkownik może je przywrócić z paska zadań lub podłączyć projektor i zmienić ustawienie ekranu.
        if (AppModeRules.ShouldMinimizeProjection(AppMode.Current, screens.Count))
            _projectionWindow.WindowState = System.Windows.WindowState.Minimized;

        // Czekaj na Background — niższy priorytet niż Loaded (6), więc wykona się po wszystkich Loaded callbackach
        // Dzięki temu odczytujemy DPI już po tym, jak okno zostało ustabilizowane na docelowym monitorze
        await _projectionWindow.Dispatcher.InvokeAsync(
            () => { }, System.Windows.Threading.DispatcherPriority.Background);

        // Pobierz faktyczny DPI okna projekcji (nie okna głównego) i przelicz wymiary
        ApplyProjectionMetrics(ScreenMetrics(target, _projectionWindow));

        // Przebuduj slajdy z poprawnymi wymiarami ekranu (AutoFit używa ProjectionScreenWidth/Height)
        RebuildSlides();

        // W trybie serwerowym okno główne jest ukryte — nie wyciągaj go na wierzch projekcji.
        if (AppModeRules.ShouldActivateMainWindow(AppMode.Current))
            Application.Current.MainWindow.Activate();
        _projection.ApplySettings(_db.GetSettings());
        _projection.SetBlanked(ScreenBlanked);
        if (CurrentSlideIndex >= 0 && CurrentSlideIndex < _slides.Count)
            _projection.SetSlide(_slides[CurrentSlideIndex]);
    }

    /// <summary>
    /// Wymiary płótna projekcji dla danego ekranu. Skala Windows pochodzi z okna projekcji
    /// (per-monitor DPI — okno główne potrafi siedzieć na monitorze o innej skali), a gdy okna
    /// jeszcze nie ma, ze stosunku wymiarów WPF do fizycznych tego ekranu.
    /// </summary>
    private static ProjectionMetrics ScreenMetrics(WpfScreenHelper.Screen target, Window? window)
    {
        double physW = target.Bounds.Width, physH = target.Bounds.Height;

        var ct = window is null ? null : System.Windows.PresentationSource.FromVisual(window)?.CompositionTarget;
        if (ct != null)
        {
            var t = ct.TransformFromDevice;
            return ProjectionMetrics.FromScreen(physW, physH, t.M11, t.M22);
        }

        return ProjectionMetrics.FromScreen(physW, physH,
            physW > 0 ? target.WpfBounds.Width  / physW : 1.0,
            physH > 0 ? target.WpfBounds.Height / physH : 1.0);
    }

    private void OnProjectionDpiChanged(DpiScale newDpi)
    {
        if (_projectionWindow == null) return;
        var screens = WpfScreenHelper.Screen.AllScreens.ToList();
        if (screens.Count == 0) return;
        var target = ProjectionScreenIndex >= 0 && ProjectionScreenIndex < screens.Count
            ? screens[ProjectionScreenIndex]
            : screens.Last();
        // W momencie zdarzenia PresentationSource/CompositionTarget okna potrafi jeszcze nie być
        // zaktualizowany na nową skalę (ScreenMetrics dałoby wtedy starą wartość) — DpiChangedEventArgs
        // niesie nową skalę wprost. DpiScaleX/Y to mnożnik DIU→urządzenie (TransformToDevice),
        // FromScreen oczekuje odwrotności (TransformFromDevice, urządzenie→DIU).
        double physW = target.Bounds.Width, physH = target.Bounds.Height;
        ApplyProjectionMetrics(ProjectionMetrics.FromScreen(physW, physH,
            1.0 / newDpi.DpiScaleX, 1.0 / newDpi.DpiScaleY));
        RebuildSlides();
    }

    /// <summary>
    /// Jedno miejsce, w którym wymiary projekcji wchodzą w życie: płótno layoutu
    /// (fizyczne piksele — w nich liczy się podział na slajdy), rozmiar okna w DIU
    /// i transformata kompensująca skalę Windows w zawartości okna.
    /// </summary>
    private void ApplyProjectionMetrics(ProjectionMetrics m)
    {
        ProjectionScreenWidth  = m.LayoutWidth;
        ProjectionScreenHeight = m.LayoutHeight;
        if (_projectionWindow == null) return;
        _projectionWindow.Width  = m.WindowWidth;
        _projectionWindow.Height = m.WindowHeight;
        _projectionWindow.ApplyDpiScale(m);
    }

    private void CloseProjectionWindow()
    {
        _projectionWindow?.Close();
        _projectionWindow = null;
        ProjectionScreenIndex = -1;
    }

    /// <summary>
    /// Lista PRZYPIĘTE została przeładowana (pin, unpin, „Przypnij tydzień", zmiana diecezji).
    /// `MainWindow` rozgłasza wtedy Pilotom podpisy obchodów — JEDEN komunikat na zmianę,
    /// zamiast siedmiu przy przypinaniu tygodnia.
    /// </summary>
    public event Action? PinnedListRefreshed;

    public async Task LoadPinnedSetlistsAsync()
    {
        var list = await _db.GetPinnedSetlistsAsync();

        // Podpis obchodu liczony PRZY WYŚWIETLANIU — nazwa zestawu zostaje nietknięta,
        // bo ten sam zestaw wraca w kolejnym roku z innym wspomnieniem.
        var diocese = await PilotPinWeek.DioceseAsync(_db);
        var captions = PinnedCelebrations.Build(
            list.Select(s => new PinnedCelebrations.PinnedRef(s.Id, s.Name)),
            DateOnly.FromDateTime(DateTime.Today), PilotPinWeek.Days, diocese);
        foreach (var s in list)
            s.Celebration = captions.TryGetValue(s.Id, out var c) ? c : "";

        PinnedSetlists = new ObservableCollection<Setlist>(list);
        PinnedWeekly = new ObservableCollection<Setlist>(list.Where(s => s.IsWeekly));
        PinnedPermanent = new ObservableCollection<Setlist>(list.Where(s => !s.IsWeekly).OrderBy(s => s.Name, PlComparer));
        PinnedListRefreshed?.Invoke();
    }

    private SlideLayoutSettings BuildLayoutSettings(DisplaySettings? s = null)
    {
        s ??= _db.GetSettings();
        return new SlideLayoutSettings
        {
            FontFamily = s.FontFamily,
            FontBold = s.FontBold,
            FontSize = s.FontSize,
            LineHeightMultiplier = s.LineHeightMultiplier,
            SlideWidth = ProjectionScreenWidth,
            SlideHeight = ProjectionScreenHeight,
            MarginH = s.TextMarginH,
            MarginV = s.TextMarginV,
            AutoFit = s.FontAutoFit,
            // Zakres wyrównania liczy się tylko przy włączonym auto-dopasowaniu — przy stałej
            // wielkości każdy slajd i tak dostaje rozmiar z ustawień, więc wymuszamy Song
            // (zachowanie sprzed wprowadzenia klucza `font_fit_scope`).
            FitScope = s.FontAutoFit ? s.FontFitScope : FontFitScope.Song
        };
    }
}

public class PlayOrderEntry
{
    public VerseEditorItem Verse { get; set; } = null!;
    public string Label => Verse.Label;
}