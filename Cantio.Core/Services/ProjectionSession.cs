using System.Text.Json;
using Cantio.Helpers;
using Cantio.Models;

namespace Cantio.Services;

/// <summary>
/// To, co okno projekcji ma NARYSOWAĆ na projektorze (stan, nie polecenie). Tekst jest już oczyszczony z tagów
/// formatowania (<see cref="SlideText.StripFormatTags"/>); znacznik pustej linii (<see cref="SlideText.BlankLine"/>)
/// zostaje, bo to niewidoczny znak, który trzyma pustą linię w układzie. Ścieżki obrazków są pełne
/// (<see cref="ImageStorage.Resolve"/>).
/// </summary>
/// <param name="Text">Tekst slajdu (pusty dla obrazka).</param>
/// <param name="FontSize">Rozmiar czcionki wyliczony przez układ; 0 dla obrazka.</param>
/// <param name="BackgroundImagePath">Obrazek tła zwrotki albo null (wtedy tło z ustawień).</param>
/// <param name="ImagePath">Slajd-obrazek / pozycja-obrazek: plik na cały ekran; null dla tekstu.</param>
public sealed record ProjectorFrame(string Text, double FontSize, string? BackgroundImagePath, string? ImagePath)
{
    public bool IsImage => ImagePath != null;
}

/// <summary>
/// Sesja projekcji bez okna (Linux/Avalonia; WPF ma własną w <c>DisplayViewModel</c>): wczytuje zestaw z bazy,
/// buduje slajdy przez <see cref="SongSlideBuilder"/> z wstrzykniętym miernikiem i rozmiarem płótna, prowadzi
/// pozycję i wygaszenie oraz oddaje stan Pilotowi (<see cref="IPilotSession"/>) i oknu (<see cref="Frame"/>,
/// <see cref="ScreenBlanked"/>, <see cref="ProjectionChanged"/>).
///
/// Nawigacja jak w WPF (<c>NextSlide</c>/<c>PrevSlide</c>): koniec pieśni → następna pozycja zestawu od slajdu 0,
/// początek → poprzednia pozycja od OSTATNIEGO slajdu, na skrajach zestawu bez zmian. Ta sama pieśń wpisana
/// drugi raz jest INNĄ pozycją (porównanie po referencji) i startuje od 0; ponowny wybór TEJ SAMEJ pozycji
/// tekstowej wraca na slajd 0 (jak WPF). Start: ekran WYGASZONY, pierwsza pozycja zestawu wczytana.
///
/// WĄTKI: wszystkie polecenia, zmiany rozmiaru i odczyty stanu na JEDNYM wątku (UI). Wyjątek: przy włączonej
/// budowie w tle (<c>prefetch</c>) jeden wątek roboczy naraz liczy slajdy pozycji z wyprzedzeniem — dostaje tylko
/// niezmienne migawki zebrane na wątku UI i woła miernik, więc ten musi być bezpieczny wątkowo; do słownika
/// wyników sięga pod <c>lock</c>, reszty stanu nie rusza. <see cref="LoadSetlistAsync"/> wołaj z wątku UI
/// (kontynuacja po <c>await</c> wraca na kontekst synchronizacji wołającego). Zdarzenia lecą na tym samym
/// wątku, PO ustawieniu pełnego stanu (kontroler Pilota czyta stan synchronicznie w handlerze), najpierw
/// <see cref="SetlistStateChanged"/>, potem <see cref="SlideStateChanged"/>, na końcu <see cref="ProjectionChanged"/>.
///
/// Odstępstwa od WPF (świadome): pieśni biorą się z zestawu wczytanego raz (bez ponownego czytania bazy przy
/// każdym wyborze), wydanie lekcjonarza czytane przy wczytaniu zestawu; ustawienia wyglądu (<c>GetSettings</c>)
/// przy każdej budowie slajdów, jak w WPF.
/// </summary>
public sealed class ProjectionSession : IPilotSetlistHost
{
    private readonly DatabaseService _db;
    private readonly SlideLayout _layout;
    private double _width, _height;

    private int _setlistId;
    private string _setlistName = "";
    private List<SetlistItem> _items = [];
    private SetlistItem? _active;        // SelectedSetlistItem w WPF
    private SetlistItem? _displayed;     // pozycja, której zawartość jest w slajdach (_displayedSetlistItem w WPF)
    private string _lectionary = LectionaryFilter.Default;

    private int? _loadedSongId;
    private bool _hasSlideSource;        // slajdy pochodzą z pieśni albo tekstu (da się je przebudować)
    private List<Verse> _verses = [];
    private bool _psalm;
    private bool _psalmLayout;   // układ psalmu (PsalmLayout), także przy „cały psalm"
    private double? _fontOverride;
    private bool _fitVerse;
    private string _title = "";
    private List<Slide> _slides = [];
    private int _index = -1;

    private bool _blanked = true;
    private ProjectorFrame? _frame;
    private int _projectedIndex = -1;   // slajd NA PROJEKTORZE (nie zaznaczenie); _frame nie jest zerowany, więc osobne pole

    private bool _slideDirty, _setlistDirty, _projectionDirty;

    // Budowa w tle: wynik ważny tylko przy tym samym źródle (Song po referencji / treść tekstu), lekcjonarzu,
    // ustawieniach (JSON, porównanie wartościowe) i rozmiarze — czyli gdy ShowItem policzyłby to samo.
    private sealed record Prefetched(object Source, string Lectionary, string Settings, double Width, double Height, List<Slide> Slides);
    private sealed record Job(SetlistItem Item, Prefetched Key, List<Verse> Verses, bool PsalmLayout, double? FontOverride, bool FitVerse);

    private readonly ITextMeasurer _measurer;
    private readonly bool _prefetch;
    private readonly object _lock = new();
    private readonly Dictionary<SetlistItem, Prefetched> _ready = new(ReferenceEqualityComparer.Instance);
    private HashSet<SetlistItem> _live = new(ReferenceEqualityComparer.Instance);
    private Task _worker = Task.CompletedTask;
    private int _plan;                   // numer planu; stary plan przerywa się między pozycjami
    private bool _planDirty;
    private DisplaySettings? _display;   // ustawienia z ostatniego SetSongSource / pozycji tekstowej: jeden odczyt bazy na przełączenie

    /// <param name="prefetch">Budowa slajdów kolejnych pozycji w tle (miernik musi być bezpieczny wątkowo). Wyłączona = wszystko na bieżąco.</param>
    public ProjectionSession(DatabaseService db, ITextMeasurer measurer, double slideWidth, double slideHeight, bool prefetch = false)
    {
        _db = db;
        _measurer = measurer;
        _prefetch = prefetch;
        _layout = new SlideLayout(measurer);
        _width = slideWidth;
        _height = slideHeight;
    }

    public event Action? SlideStateChanged;
    public event Action? SetlistStateChanged;
    /// <summary>Zmienił się <see cref="Frame"/> albo <see cref="ScreenBlanked"/> — okno ma się przerysować.</summary>
    public event Action? ProjectionChanged;

    // ─── Dla okna ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Co jest na projektorze. Slajd „tylko podgląd operatora" (zwrotka psalmu, prywatna, cała preview-only)
    /// NIE zmienia ramki — projektor trzyma poprzedni slajd. null = jeszcze nic nie pokazano (samo tło).
    /// </summary>
    public ProjectorFrame? Frame => _frame;
    public bool ScreenBlanked => _blanked;

    /// <summary>
    /// Indeks slajdu, który jest NA PROJEKTORZE (nie zaznaczenia): -1, gdy projektor pokazuje coś spoza listy
    /// slajdów (obrazek-pozycja, pieśń z pierwszym slajdem tylko dla operatora, nic).
    /// </summary>
    public int ProjectedSlideIndex => _projectedIndex;
    public bool IsPsalm => _psalm;
    public double SlideWidth => _width;
    public double SlideHeight => _height;

    /// <summary>
    /// Zmiana rozmiaru obszaru rysowania (okno, DPI): slajdy przebudowane, pozycja zachowana kotwicą
    /// zwrotka/część (<see cref="SlideAnchor"/>), bieżący slajd wypchnięty na projektor od razu.
    /// </summary>
    public void Resize(double slideWidth, double slideHeight)
    {
        if (slideWidth == _width && slideHeight == _height) return;
        _width = slideWidth;
        _height = slideHeight;
        _planDirty = true;
        if (_hasSlideSource) RebuildKeepingAnchor();
        Flush();
    }

    /// <summary>
    /// Wygląd albo wydanie lekcjonarza zmienione z Pilota (D10): slajdy przebudowane z zachowaniem pozycji, ekran
    /// odświeżony od razu. Pieśń na ekranie czytana z bazy ponownie (psalm, lekcjonarz, rozmiar sztywny).
    /// </summary>
    public async Task RefreshAsync()
    {
        _lectionary = LectionaryFilter.Normalize(await _db.GetSettingAsync("lectionary"));
        var fresh = _loadedSongId is int id ? await _db.GetSongWithVersesAsync(id) : null;
        if (_hasSlideSource) RebuildKeepingAnchor(fresh != null ? () => SetSongSource(fresh) : null);
        _projectionDirty = _planDirty = true;
        Flush();
    }

    /// <summary>Wczytuje zestaw i pokazuje jego pierwszą pozycję (ekran zostaje w obecnym stanie wygaszenia). false = brak zestawu.</summary>
    public async Task<bool> LoadSetlistAsync(int setlistId)
    {
        var full = await _db.GetSetlistWithItemsAsync(setlistId);
        if (full == null) return false;
        _lectionary = LectionaryFilter.Normalize(await _db.GetSettingAsync("lectionary"));

        _setlistId = full.Id;
        _setlistName = full.Name ?? "";
        _items = full.Items.ToList();
        _active = null;
        _displayed = null;
        _loadedSongId = null;
        _hasSlideSource = false;
        _verses = [];
        _psalm = false; _psalmLayout = false;
        _fontOverride = null;
        _fitVerse = false;
        _title = "";
        _slides = [];
        _index = -1;
        _projectedIndex = -1;
        _slideDirty = _setlistDirty = _planDirty = true;
        if (_items.Count > 0) ShowItem(_items[0], goToLast: false);
        Flush();
        return true;
    }

    /// <summary>
    /// Dopisuje pozycje zapisanego zestawu na koniec bieżącego (jak WPF <c>AppendSetlistFromSearchAsync</c>).
    /// Tożsamość wczytanego zestawu bez zmian, baza nietknięta. false = brak takiego zestawu.
    /// </summary>
    public async Task<bool> AppendSetlistAsync(int setlistId)
    {
        var full = await _db.GetSetlistWithItemsAsync(setlistId);
        if (full == null) return false;
        _items.AddRange(full.Items);
        Renumber();
        _setlistDirty = _planDirty = true;
        Flush();
        return true;
    }

    // ─── IPilotSession ────────────────────────────────────────────────────────

    public IReadOnlyList<Slide> Slides => _slides;
    public int CurrentSlideIndex => _index;
    public string CurrentSlideText => _index >= 0 && _index < _slides.Count ? _slides[_index].Text : string.Empty;
    public string Title => _title;
    public IReadOnlyList<SetlistItem> SetlistItems => _items;
    public int ActiveSetlistIndex => _active != null ? _items.IndexOf(_active) : -1;
    public int LoadedSetlistId => _setlistId;
    public string LoadedSetlistName => _setlistName;

    /// <summary>Ścieżka obrazka BIEŻĄCEGO slajdu albo pozycji-obrazka; null dla tekstu (jak <c>DisplayViewModel.CurrentImageRef</c>).</summary>
    public string? CurrentImageRef
    {
        get
        {
            if (_index >= 0 && _index < _slides.Count)
            {
                var path = _slides[_index].ImagePath;
                return string.IsNullOrWhiteSpace(path) ? null : path;
            }
            return _active != null && _active.IsImageItem ? _active.ImagePath : null;
        }
    }

    public void NextSlide()
    {
        if (_index < _slides.Count - 1) GoTo(_index + 1);
        else StepItem(+1);
        Flush();
    }

    public void PrevSlide()
    {
        if (_index > 0) GoTo(_index - 1);
        else StepItem(-1);
        Flush();
    }

    public void ToggleBlank()
    {
        _blanked = !_blanked;
        _slideDirty = _projectionDirty = true;
        Flush();
    }

    /// <summary>Poza zakresem = bez zmian (kontroler Pilota sprawdza zakres, tu drugi bezpiecznik).</summary>
    public void GoToSlide(int index)
    {
        GoTo(index);
        Flush();
    }

    /// <summary>Skok do N-tej zwrotki (bez refrenów, jak klawisze cyfr w WPF). Brak takiej zwrotki = bez zmian.</summary>
    public void GoToVerse(int number)
    {
        int idx = SlideJump.IndexForVerse(_slides, number);
        if (idx >= 0) GoTo(idx);
        Flush();
    }

    /// <summary>
    /// Zapis bieżącego zestawu (reguły jak WPF <c>SaveSetlistAsync</c>/<c>SaveAsNewAsync</c>): pusta nazwa → „Zestaw dd.MM HH:mm";
    /// <paramref name="asNew"/> = false i wczytany zestaw istnieje w bazie → nadpisanie (nazwa z parametru, Group bez zmian),
    /// inaczej nowy rekord. Pozycje i nazwa są zbierane SYNCHRONICZNIE przed pierwszym await — Pilot może w trakcie
    /// zapisu zmienić zestaw, do bazy idzie stan z chwili wywołania. Tożsamość sesji zmienia się tylko, gdy w trakcie
    /// zapisu Pilot nie wczytał innego zestawu. Zwraca id zapisanego zestawu.
    /// </summary>
    public async Task<int> SaveSetlistAsync(string? name, bool asNew)
    {
        var snapshot = SetlistSnapshot.ForSave(_items);
        var finalName = string.IsNullOrWhiteSpace(name) ? $"Zestaw {DateTime.Now:dd.MM HH:mm}" : name.Trim();
        int idBefore = _setlistId;

        var setlist = !asNew && idBefore != 0 ? await _db.GetSetlistAsync(idBefore) : null;
        if (setlist != null) setlist.Name = finalName;
        else setlist = new Setlist { Name = finalName, CreatedAt = DateTime.UtcNow };
        await _db.SaveSetlistAsync(setlist);
        await _db.SaveSetlistItemsAsync(setlist.Id, snapshot);

        if (_setlistId == idBefore)
        {
            _setlistId = setlist.Id;
            _setlistName = finalName;
            _setlistDirty = true;
            await _db.SaveSettingAsync("last_setlist_id", setlist.Id.ToString()); // tylko gdy Pilot nie wczytał innego
        }
        Flush();
        return setlist.Id;
    }

    /// <summary>Pokazuje pozycję zestawu od slajdu 0 (ta sama pozycja ponownie: zostaje na bieżącym slajdzie). Poza zakresem = bez zmian.</summary>
    public void ShowSetlistItem(int index)
    {
        if (index < 0 || index >= _items.Count) return;
        ShowItem(_items[index], goToLast: false);
        Flush();
    }

    // ─── IPilotSetlistHost: zmiany bieżącego zestawu z Pilota (semantyka jak komendy okna WPF) ──────────────

    /// <summary>Wyłącza/włącza wygaszenie wprost (`close_projection`/`open_projection` na Linuxie), bez przełączania.</summary>
    public void SetBlanked(bool blanked)
    {
        if (_blanked != blanked) ToggleBlank();
    }

    /// <summary>Pieśń ZA bieżącą pozycją; w trakcie projekcji tylko zaznaczona (ekran bez zmian), przy braku aktywnej — na ekran.</summary>
    public void AddSong(Song song)
    {
        bool projectionActive = _active != null;
        var item = new SetlistItem { Song = song, SongId = song.Id, Type = "song" };
        InsertItem(item, afterActive: true);
        if (projectionActive) Activate(item); else ShowItem(item, goToLast: false);
        Flush();
    }

    /// <summary>Pieśń na ekran, bez dodawania do zestawu i bez ruszania zaznaczenia (oko 👁).</summary>
    public void ShowSong(Song song)
    {
        int restore = _loadedSongId == song.Id ? _index : -1;
        _displayed = null; // pieśń spoza zestawu nie jest żadną jego pozycją
        SetSongSource(song);
        LoadSlides(goToLast: false, restore);
        Flush();
    }

    public void RemoveAt(int index)
    {
        if (index < 0 || index >= _items.Count) return;
        var item = _items[index];
        _items.RemoveAt(index);
        if (ReferenceEquals(_active, item)) _active = null;
        Renumber();
        _setlistDirty = _planDirty = true;
        Flush();
    }

    public void Move(int from, int to)
    {
        if (from < 0 || to < 0 || from >= _items.Count || to >= _items.Count || from == to) return;
        var item = _items[from];
        _items.RemoveAt(from);
        _items.Insert(to, item);
        Renumber();
        _setlistDirty = _planDirty = true;
        Flush();
    }

    /// <summary>Czyści zestaw i odpina go od rekordu; zawartość ekranu zostaje (jak WPF).</summary>
    public void Clear()
    {
        _setlistId = 0;
        _setlistName = "";
        _items.Clear();
        _active = null;
        _projectedIndex = -1;
        _setlistDirty = _planDirty = true;
        Flush();
    }

    /// <summary>Zestaw skasowany z Pilota: treść na ekranie zostaje, znika tylko powiązanie z rekordem (jak WPF).</summary>
    public void DetachSetlist(int setlistId)
    {
        if (_setlistId != setlistId) return;
        _setlistId = 0;
        _setlistName = "";
        _setlistDirty = true;
        Flush();
    }

    public void ApplyText(SetlistItem? edited, string? title, string? text)
    {
        var resolvedTitle = SetlistTextItem.ResolveTitle(title, text);
        var content = (text ?? string.Empty).Trim();
        if (edited != null)
        {
            edited.CustomTitle = resolvedTitle;
            edited.CustomText = content;
            _planDirty = true;
            if (ReferenceEquals(_active, edited)) ShowItem(edited, goToLast: false);
            Flush();
            return;
        }
        bool projectionActive = _active != null;
        var item = SetlistTextItem.Create(resolvedTitle, content);
        InsertItem(item, afterActive: false);
        if (projectionActive) Activate(item); else ShowItem(item, goToLast: false);
        Flush();
    }

    public void AddImage(string imageRef, bool insertAfterSelected)
    {
        var item = new SetlistItem { ImagePath = imageRef, Type = "image" };
        InsertItem(item, afterActive: insertAfterSelected);
        if (!insertAfterSelected && _active != null) Activate(item); else ShowItem(item, goToLast: false);
        Flush();
    }

    /// <summary>Wczytuje zestaw i zapamiętuje go jako ostatni (<c>last_setlist_id</c>), jak okno WPF.</summary>
    public async Task OpenSetlistAsync(Setlist setlist)
    {
        if (await LoadSetlistAsync(setlist.Id))
            await _db.SaveSettingAsync("last_setlist_id", setlist.Id.ToString());
    }

    /// <summary>
    /// Pieśń zmieniona z Pilota: pozycje zestawu dostają świeży rekord, a gdy pieśń jest na ekranie, slajdy są
    /// przebudowane z zachowaniem pozycji (kotwica zwrotka/część). Skasowana: znika z zestawu, ekran zostaje.
    /// </summary>
    public async Task OnSongEditedAsync(int songId, bool deleted)
    {
        if (deleted)
        {
            var removed = _items.Where(i => i.SongId == songId).ToList();
            foreach (var item in removed)
            {
                _items.Remove(item);
                if (ReferenceEquals(_active, item)) _active = null;
            }
            if (removed.Count > 0) { Renumber(); _setlistDirty = _planDirty = true; Flush(); }
            return;
        }
        var fresh = await _db.GetSongWithVersesAsync(songId);
        if (fresh == null) return;
        foreach (var item in _items.Where(i => i.SongId == songId)) item.Song = fresh;
        _planDirty = true;
        if (_loadedSongId == songId) { RebuildKeepingAnchor(() => SetSongSource(fresh)); Flush(); }
    }

    // ─── Wnętrze ──────────────────────────────────────────────────────────────

    private void InsertItem(SetlistItem item, bool afterActive)
    {
        int idx = afterActive && _active != null ? _items.IndexOf(_active) : -1;
        if (idx >= 0) _items.Insert(idx + 1, item); else _items.Add(item);
        Renumber();
        _setlistDirty = _planDirty = true;
    }

    private void Renumber()
    {
        for (int i = 0; i < _items.Count; i++) _items[i].Position = i + 1;
    }

    /// <summary>Źródło slajdów = pieśń: tytuł, zwrotki w kolejności grania, psalm, rozmiar sztywny.</summary>
    private void SetSongSource(Song song)
    {
        var display = _display = _db.GetSettings();
        _loadedSongId = song.Id;
        _fontOverride = song.FontSizeOverride;
        _fitVerse = song.FitVerseOnSlide;
        _title = song.Title;
        _verses = SongSlideBuilder.OrderVerses(song, _lectionary);
        _psalm = SongSlideBuilder.IsPsalm(song, display);
        _psalmLayout = SongSlideBuilder.PsalmLayout(song, display);
    }

    /// <summary>Przebudowa slajdów z tą samą pozycją (kotwica zwrotka/część); <paramref name="reload"/> zmienia źródło przed budową.</summary>
    private void RebuildKeepingAnchor(Action? reload = null)
    {
        int prev = _index;
        var anchor = prev >= 0 && prev < _slides.Count
            ? (_slides[prev].VerseIndex, _slides[prev].PartIndex)
            : (VerseIndex: -1, PartIndex: 0);
        var projAnchor = _projectedIndex >= 0 && _projectedIndex < _slides.Count
            ? (_slides[_projectedIndex].VerseIndex, _slides[_projectedIndex].PartIndex)
            : (VerseIndex: -1, PartIndex: 0);
        int prevProjected = _projectedIndex;
        reload?.Invoke();
        BuildSlidesNow();
        // slajd z projektora szukany kotwicą; nie ma go albo teraz byłby tylko dla operatora → -1
        _projectedIndex = prevProjected < 0 ? -1 : SlideAnchor.Resolve(projAnchor.Item1, projAnchor.Item2, prevProjected,
            _slides.Select(s => (s.VerseIndex, s.PartIndex)).ToList());
        if (_projectedIndex >= 0 && SlideProjection.Classify(_slides[_projectedIndex], _psalm) == ProjectorAction.OperatorOnly)
            _projectedIndex = -1;
        int restored = SlideAnchor.Resolve(anchor.Item1, anchor.Item2, prev,
            _slides.Select(s => (s.VerseIndex, s.PartIndex)).ToList());
        _index = -1; // wymuś wypchnięcie (nowe obiekty Slide)
        if (restored >= 0) SetIndex(restored);
        _slideDirty = true;
    }

    private void GoTo(int index)
    {
        if (index < 0 || index >= _slides.Count || index == _index) return;
        SetIndex(index);
    }

    /// <summary>Ustawia indeks i wypycha slajd na projektor wg <see cref="SlideProjection"/>.</summary>
    private void SetIndex(int index)
    {
        _index = index;
        _slideDirty = true;
        var slide = _slides[index];
        switch (SlideProjection.Classify(slide, _psalm))
        {
            case ProjectorAction.Image:
                _frame = ImageFrame(slide.ImagePath!);
                _projectedIndex = index;
                _projectionDirty = true;
                break;
            case ProjectorAction.Text:
                _frame = new ProjectorFrame(
                    SlideText.StripFormatTags(slide.Text), slide.FontSize,
                    string.IsNullOrEmpty(slide.BackgroundImagePath) ? null : ImageStorage.Resolve(slide.BackgroundImagePath),
                    null);
                _projectedIndex = index;
                _projectionDirty = true;
                break;
            // OperatorOnly: projektor trzyma poprzedni slajd
        }
    }

    private static ProjectorFrame ImageFrame(string path) => new("", 0, null, ImageStorage.Resolve(path));

    private void StepItem(int delta)
    {
        if (_active == null) return;
        int idx = _items.IndexOf(_active);
        int target = idx + delta;
        if (idx < 0 || target < 0 || target >= _items.Count) return;
        ShowItem(_items[target], goToLast: delta < 0);
    }

    private void ShowItem(SetlistItem item, bool goToLast)
    {
        if (item.IsImageItem)
        {
            Activate(item);
            _displayed = item;
            _loadedSongId = null;
            _hasSlideSource = false;
            _verses = [];
            _slides = [];
            _index = -1;
            _psalm = false; _psalmLayout = false;
            _fontOverride = null;
            _fitVerse = false;
            _title = "";
            _frame = ImageFrame(item.ImagePath!);
            _projectedIndex = -1;
            _slideDirty = _projectionDirty = true;
            return;
        }
        if (item.IsTextItem)
        {
            Activate(item);
            _displayed = item;
            _loadedSongId = null;
            _fontOverride = null;
            _fitVerse = false;
            _title = item.CustomTitle ?? string.Empty;
            _psalm = false; _psalmLayout = false;
            _verses = SongSlideBuilder.TextToVerses(item.CustomText);
            _display = _prefetch ? _db.GetSettings() : null;
            LoadSlides(goToLast, restore: -1, item.CustomText ?? string.Empty, item);
            return;
        }
        if (!item.SongId.HasValue) return;

        bool sameItem = _loadedSongId == item.SongId.Value && ReferenceEquals(_displayed, item);
        int restore = sameItem ? _index : -1;
        Activate(item);
        _displayed = item;
        var song = item.Song;
        if (song == null) return; // pieśń usunięta z bazy: jak WPF — zostaje poprzednia zawartość

        SetSongSource(song);
        LoadSlides(goToLast, restore, song, item);
    }

    private void Activate(SetlistItem item)
    {
        if (ReferenceEquals(_active, item)) return;
        _active = item;
        _setlistDirty = true;
    }

    private void LoadSlides(bool goToLast, int restore, object? source = null, SetlistItem? item = null)
    {
        _hasSlideSource = true;
        if (!TakePrefetched(item, source)) BuildSlidesNow();
        _index = -1;
        _projectedIndex = -1; // pierwszy slajd tylko dla operatora: projektor trzyma klatkę poprzedniej pieśni
        _slideDirty = true;
        if (_slides.Count == 0) return;
        SetIndex(restore >= 0 ? Math.Min(restore, _slides.Count - 1) : goToLast ? _slides.Count - 1 : 0);
    }

    private void BuildSlidesNow()
        => _slides = SongSlideBuilder.BuildSlides(_verses, _psalmLayout, _fontOverride, _db.GetSettings(), _width, _height, _layout, _fitVerse);

    // ─── Budowa w tle ─────────────────────────────────────────────────────────

    /// <summary>Źródło slajdów pozycji: Song (po referencji) albo treść tekstu; null = obrazek / pieśń usunięta z bazy.</summary>
    private static object? SourceOf(SetlistItem item)
        => item.IsImageItem ? null : item.IsTextItem ? item.CustomText ?? string.Empty : item.SongId.HasValue ? item.Song : null;

    private static bool SameSource(object a, object b) => a is string sa ? b is string sb && sa == sb : ReferenceEquals(a, b);

    // Poprawność klucza zakłada, że Song nie jest mutowany w miejscu (Pilot podmienia cały obiekt, zob. OnSongEditedAsync).
    private bool Matches(Prefetched p, object source, string settingsJson)
        => SameInputs(p, new Prefetched(source, _lectionary, settingsJson, _width, _height, []));

    /// <summary>Gotowe slajdy z tła, jeśli dane wejściowe są dokładnie te, które policzyłby <see cref="BuildSlidesNow"/>; inaczej false (budowa na bieżąco).</summary>
    private bool TakePrefetched(SetlistItem? item, object? source)
    {
        if (!_prefetch || item == null || source == null) return false;
        try
        {
            var json = JsonSerializer.Serialize(_display ?? _db.GetSettings());
            lock (_lock)
            {
                if (_ready.TryGetValue(item, out var p) && Matches(p, source, json))
                {
                    _slides = p.Slides; // Slide'y nikt po budowie nie zmienia, więc ta sama lista może iść dalej
                    return true;
                }
            }
        }
        catch (Exception ex) { AppLog.Write("Projekcja", $"Odczyt gotowych slajdów nie powiódł się: {ex.Message}"); }
        _planDirty = true; // chybienie: zaplanuj od nowa
        return false;
    }

    /// <summary>
    /// Planuje budowę brakujących/nieaktualnych pozycji tekstowych i pieśni: najpierw za aktywną, potem dalsze,
    /// potem wcześniejsze. Migawki liczone tu (wątek UI); jeden wątek roboczy naraz.
    /// </summary>
    private void Prefetch()
    {
        _planDirty = false;
        try { PlanPrefetch(); }
        catch (Exception ex) { AppLog.Write("Projekcja", $"Planowanie budowy w tle nie powiodło się: {ex.Message}"); }
    }

    private void PlanPrefetch()
    {
        var live = new HashSet<SetlistItem>(_items, ReferenceEqualityComparer.Instance);
        var display = _db.GetSettings();
        var json = JsonSerializer.Serialize(display);
        int active = _active != null ? _items.IndexOf(_active) : -1;
        var order = Enumerable.Range(active + 1, _items.Count - active - 1).Concat(Enumerable.Range(0, active + 1).Reverse());
        double w = _width, h = _height;
        var jobs = new List<Job>();
        lock (_lock)
        {
            _live = live;
            foreach (var k in _ready.Keys.Where(k => !live.Contains(k)).ToList()) _ready.Remove(k);
            foreach (int i in order)
            {
                var item = _items[i];
                if (SourceOf(item) is not { } src || (_ready.TryGetValue(item, out var p) && Matches(p, src, json))) continue;
                var key = new Prefetched(src, _lectionary, json, w, h, []);
                jobs.Add(item.IsTextItem
                    ? new Job(item, key, SongSlideBuilder.TextToVerses(item.CustomText), false, null, false)
                    : new Job(item, key, SongSlideBuilder.OrderVerses(item.Song!, _lectionary), SongSlideBuilder.PsalmLayout(item.Song!, display),
                        item.Song!.FontSizeOverride, item.Song.FitVerseOnSlide));
            }
        }
        int plan = ++_plan;
        if (jobs.Count == 0) return;
        var prev = _worker;
        _worker = Task.Run(async () =>
        {
            await prev.ConfigureAwait(false);
            var layout = new SlideLayout(_measurer);
            foreach (var j in jobs)
            {
                if (plan != Volatile.Read(ref _plan)) return; // nowy plan zna aktualny stan
                lock (_lock) { if (_ready.TryGetValue(j.Item, out var p) && SameInputs(p, j.Key)) continue; }
                try
                {
                    var slides = SongSlideBuilder.BuildSlides(j.Verses, j.PsalmLayout, j.FontOverride, display, j.Key.Width, j.Key.Height, layout, j.FitVerse);
                    lock (_lock) { if (_live.Contains(j.Item)) _ready[j.Item] = j.Key with { Slides = slides }; }
                }
                catch (Exception ex) { AppLog.Write("Projekcja", $"Budowa slajdów w tle nie powiodła się: {ex.Message}"); }
            }
        });
    }

    private static bool SameInputs(Prefetched a, Prefetched b)
        => SameSource(a.Source, b.Source) && a.Lectionary == b.Lectionary && a.Settings == b.Settings && a.Width == b.Width && a.Height == b.Height;

    /// <summary>Czeka, aż tło skończy zaplanowaną pracę (dla testów).</summary>
    public Task WaitForPrefetchAsync() => _worker;

    private void Flush()
    {
        if (_prefetch && _planDirty) Prefetch();
        bool setlist = _setlistDirty, slide = _slideDirty, projection = _projectionDirty;
        _setlistDirty = _slideDirty = _projectionDirty = false;
        if (setlist) SetlistStateChanged?.Invoke();
        if (slide) SlideStateChanged?.Invoke();
        if (projection) ProjectionChanged?.Invoke();
    }
}
