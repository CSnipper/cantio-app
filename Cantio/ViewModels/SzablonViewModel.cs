using Cantio.Helpers;
using Cantio.Models;
using Cantio.Services;
using Cantio.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using WpfScreenHelper;
using WinReg = Microsoft.Win32.Registry;

namespace Cantio.ViewModels;

public partial class SzablonViewModel : ObservableObject
{
    private readonly DatabaseService _db;
    private readonly ProjectionViewModel _projection;
    private readonly DisplayViewModel _display;

    public event Action? Saved;

    public ProjectionViewModel PreviewProjection { get; } = new();

    public SzablonViewModel(DatabaseService db, ProjectionViewModel projection, DisplayViewModel display)
    {
        _db = db;
        _projection = projection;
        _display = display;
        LoadScreens();
        _ = LoadAsync().ContinueWith(
            t => System.Diagnostics.Debug.WriteLine($"[SzablonViewModel] LoadAsync: {t.Exception}"),
            TaskContinuationOptions.OnlyOnFaulted);
        PropertyChanged += (_, e) =>
        {
            SyncPreview();
            if (!_loading && e.PropertyName is { } n && _liveNames.Contains(n)) ScheduleLive();
        };
    }

    // ─── Podgląd na żywo na rzutniku ─────────────────────────────────────────
    // Zmiana kontrolki wygląda na projekcji od razu (po krótkim debounce, bo suwak sypie zdarzeniami,
    // a każda zmiana przebudowuje slajdy). Baza zmienia się dopiero w „Zapisz”; do tego czasu
    // niezapisany stan żyje w DisplayViewModel.SettingsOverride.

    private static readonly HashSet<string> _liveNames =
    [
        nameof(FontFamily), nameof(FontSize), nameof(FontBold), nameof(TextAlign), nameof(LineHeightMultiplier),
        nameof(TextColor), nameof(ShadowEnabled), nameof(ShadowBlur), nameof(ShadowDepth), nameof(ShadowOpacity),
        nameof(BackgroundColor), nameof(BackgroundImagePath), nameof(BackgroundImageOpacity),
        nameof(GradientEnabled), nameof(GradientType), nameof(GradientColor1), nameof(GradientColor2), nameof(GradientAngle),
        nameof(TextPosition), nameof(TextMarginTop), nameof(TextMarginBottom), nameof(TextMarginLeft), nameof(TextMarginRight),
        nameof(FontAutoFit), nameof(FitScope), nameof(PsalmRefrainScale),
    ];

    private bool _loading;
    private DispatcherTimer? _liveTimer;

    private void ScheduleLive()
    {
        _liveTimer ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
        _liveTimer.Tick -= OnLiveTick;
        _liveTimer.Tick += OnLiveTick;
        _liveTimer.Stop();
        _liveTimer.Start();   // restart = debounce
    }

    private void OnLiveTick(object? sender, EventArgs e)
    {
        _liveTimer?.Stop();
        // Reszta pól (ekran, psalmy, ...) zostaje z bazy — nadpisujemy tylko to, co edytuje ta zakładka.
        var s = _db.GetSettings();
        ApplyFields(s);
        _display.SettingsOverride = s;
        _projection.ApplySettings(s);
        _display.RebuildSlides();
    }

    /// <summary>Są niezapisane zmiany wyglądu pokazane na rzutniku (albo czekające na debounce).</summary>
    public bool HasUnsavedPreview => _display.SettingsOverride != null || _liveTimer?.IsEnabled == true;

    /// <summary>
    /// Porzuca niezapisane zmiany: pola wracają do bazy, projekcja do zapisanych ustawień.
    /// Woła je <c>MainWindow.ShowPane</c> przy wyjściu z zakładki WYGLĄD bez „Zapisz”.
    /// </summary>
    public async Task DiscardChangesAsync()
    {
        await ApplyExternalSettingsAsync();
        _display.RebuildSlides();
    }

    /// <summary>Wpisuje do <paramref name="s"/> pola edytowane w tej zakładce (reszta bez zmian).</summary>
    private void ApplyFields(Services.DisplaySettings s)
    {
        s.FontFamily            = FontFamily;
        s.FontSize              = FontSize;
        s.FontBold              = FontBold;
        s.LineHeightMultiplier  = LineHeightMultiplier;
        s.TextAlign             = TextAlign;
        s.TextColor             = TextColor;
        s.ShadowEnabled         = ShadowEnabled;
        s.ShadowBlur            = ShadowBlur;
        s.ShadowDepth           = ShadowDepth;
        s.ShadowOpacity         = ShadowOpacity;
        s.BackgroundColor       = BackgroundColor;
        s.BackgroundImagePath   = BackgroundImagePath;
        s.BackgroundImageOpacity = BackgroundImageOpacity;
        s.GradientEnabled       = GradientEnabled;
        s.GradientType          = GradientType;
        s.GradientColor1        = GradientColor1;
        s.GradientColor2        = GradientColor2;
        s.GradientAngle         = GradientAngle;
        s.TextPosition          = TextPosition;
        s.TextMarginTop         = TextMarginTop;
        s.TextMarginBottom      = TextMarginBottom;
        s.TextMarginLeft        = TextMarginLeft;
        s.TextMarginRight       = TextMarginRight;
        s.TextTags              = TextTags.ToList();
        s.FontAutoFit           = FontAutoFit;
        s.FontFitScope          = FitScope;
        s.PsalmRefrainScale     = PsalmRefrainScale;
    }

    private void SyncPreview()
    {
        var settings = new Services.DisplaySettings();
        ApplyFields(settings);
        PreviewProjection.ApplySettings(settings);

        var w = _display.ProjectionScreenWidth  > 0 ? _display.ProjectionScreenWidth  : 1920;
        var h = _display.ProjectionScreenHeight > 0 ? _display.ProjectionScreenHeight : 1080;
        var layout = new Services.SlideLayoutSettings
        {
            FontFamily           = FontFamily,
            FontBold             = FontBold,
            FontSize             = FontSize,
            LineHeightMultiplier = LineHeightMultiplier,
            SlideWidth           = w,
            SlideHeight          = h,
            MarginTop            = TextMarginTop,
            MarginBottom         = TextMarginBottom,
            MarginLeft           = TextMarginLeft,
            MarginRight          = TextMarginRight,
            AutoFit              = FontAutoFit,
            FitScope             = FontAutoFit ? FitScope : FontFitScope.Song,
        };
        var parts = Services.SlideLayoutService.SplitVerse(PreviewText, layout);
        var firstSlide = parts.Count > 0 ? parts[0] : PreviewText;
        PreviewProjection.FontSize = FontAutoFit
            ? Services.SlideLayoutService.ComputeFitFontSize(firstSlide, layout)
            : FontSize;
        PreviewProjection.SlideText = firstSlide;
    }

    // Lista czcionek (wbudowane + systemowe), z grupowaniem

    public record FontEntry(string Name, string Group);

    public static IReadOnlyList<FontEntry> SystemFonts { get; } = BuildFontList();

    public System.ComponentModel.ICollectionView FontsView { get; } = BuildFontsView();

    private static System.ComponentModel.ICollectionView BuildFontsView()
    {
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(SystemFonts);
        if (view.GroupDescriptions.Count == 0)
            view.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(FontEntry.Group)));
        return view;
    }

    private static IReadOnlyList<FontEntry> BuildFontList()
    {
        var embedded = Helpers.EmbeddedFonts.Names
            .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
            .Select(n => new FontEntry(n, LocalizationManager.Get("Font.GroupEmbedded")));
        var system = System.Windows.Media.Fonts.SystemFontFamilies
            .Select(f => f.Source)
            .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
            .Select(n => new FontEntry(n, LocalizationManager.Get("Font.GroupSystem")));
        return embedded.Concat(system).ToList();
    }

    // Czcionka

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewFontFamily))]
    [NotifyPropertyChangedFor(nameof(PreviewFontSize))]
    [NotifyPropertyChangedFor(nameof(PreviewLineHeight))]
    private string _fontFamily = "Segoe UI";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewFontSize))]
    [NotifyPropertyChangedFor(nameof(PreviewLineHeight))]
    private double _fontSize = 36;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewFontWeight))]
    private bool _fontBold = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewTextAlignment))]
    private string _textAlign = "center";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewLineHeight))]
    private double _lineHeightMultiplier = 1;

    // Kolor tekstu

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewTextBrush))]
    [NotifyPropertyChangedFor(nameof(TextColorSwatch))]
    private string _textColor = "#FFFFFF";

    // Cień

    [ObservableProperty] private bool _shadowEnabled = true;
    [ObservableProperty] private double _shadowBlur = 8;
    [ObservableProperty] private double _shadowDepth = 2;
    [ObservableProperty] private double _shadowOpacity = 0.8;

    // Tło

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewBackgroundBrush))]
    [NotifyPropertyChangedFor(nameof(BgColorSwatch))]
    private string _backgroundColor = "#000000";

    [ObservableProperty] private string? _backgroundImagePath;
    [ObservableProperty] private double _backgroundImageOpacity = 1.0;

    // Gradient

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewBackgroundBrush))]
    private bool _gradientEnabled = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewBackgroundBrush))]
    [NotifyPropertyChangedFor(nameof(IsLinearGradient))]
    private string _gradientType = "linear";

    public bool IsLinearGradient => GradientType == "linear";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewBackgroundBrush))]
    [NotifyPropertyChangedFor(nameof(GradientColor1Swatch))]
    private string _gradientColor1 = "#000000";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewBackgroundBrush))]
    [NotifyPropertyChangedFor(nameof(GradientColor2Swatch))]
    private string _gradientColor2 = "#1a1a2e";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewBackgroundBrush))]
    private double _gradientAngle = 180;

    // Pozycja

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewVerticalAlignment))]
    private string _textPosition = "center";

    [ObservableProperty] private double _textMarginTop = 60;
    [ObservableProperty] private double _textMarginBottom = 60;
    [ObservableProperty] private double _textMarginLeft = 80;
    [ObservableProperty] private double _textMarginRight = 80;

    // Ekran

    [ObservableProperty] private List<ScreenOption> _screens = [];
    [ObservableProperty] private ScreenOption? _selectedScreen;

    // Język

    [ObservableProperty] private string _selectedLanguage = "pl";

    partial void OnSelectedLanguageChanged(string value)
    {
        LocalizationManager.SetLanguage(value);
        OnPropertyChanged(nameof(FontSizeLabel));
    }

    [RelayCommand] private void SetLanguage(string lang) => SelectedLanguage = lang;

    // Motyw interfejsu (zapis od razu, bez przycisku Zapisz)
    [ObservableProperty] private string _selectedTheme = "obsidian";

    partial void OnSelectedThemeChanged(string value)
    {
        ThemeManager.SetTheme(value);
        _ = _db.SaveSettingAsync("ui_theme", value);
    }

    // Diecezja (kalendarz diecezji polskich)

    /// <summary>Wywoływane po zmianie diecezji — MainWindow odświeża zegar/formularze.</summary>
    public event Action? DioceseChanged;

    /// <summary>Zmieniona kategoria psalmów albo zaimportowane psalmy — MainWindow odświeża przycisk „psalm dnia".</summary>
    public event Action? PsalmsChanged;

    public IReadOnlyList<string> DioceseOptions { get; } =
        new[] { "— kalendarz ogólny —" }.Concat(DiocesanCalendarService.Diecezje).ToList();

    [ObservableProperty] private string _selectedDioceseOption = "— kalendarz ogólny —";

    private bool _dioceseLoading;

    partial void OnSelectedDioceseOptionChanged(string value)
    {
        var diocese = value == "— kalendarz ogólny —" ? "" : value;
        DiocesanCalendarService.CurrentDiocese = diocese;
        if (_dioceseLoading) return;
        _ = _db.SaveSettingAsync("diocese", diocese);
        DioceseChanged?.Invoke();
    }

    /// <summary>
    /// Diecezja zmieniona Z ZEWNĄTRZ (tablet). Zapis zrobił już rdzeń, a <c>LoadAsync</c>
    /// wczytuje wartość z guardem (żeby nie zapisywać drugi raz), więc skutki uboczne odpalamy
    /// TYM SAMYM zdarzeniem co zmiana w oknie — bez drugiej listy odbiorców.
    /// </summary>
    public void RaiseDioceseChanged() => DioceseChanged?.Invoke();

    // Lekcjonarz (wydanie: nowy "N" / stary "S") — steruje FILTREM ZWROTEK psalmu na PROJEKCJI.
    // Ustawienie desktopu, świadomie NIEZALEŻNE od ustawienia „Dziś" w Pilocie (organista ustawia
    // wydanie parafii na desktopie sterującym projektorem).

    /// <summary>Wywoływane po zmianie wydania lekcjonarza — MainWindow przeładowuje bieżącą pieśń.</summary>
    public event Action? LectionaryChanged;

    /// <summary>true = nowy lekcjonarz ("N"), false = stary ("S").</summary>
    [ObservableProperty] private bool _lectionaryNew = true;

    private bool _lectionaryLoading;

    partial void OnLectionaryNewChanged(bool value)
    {
        if (_lectionaryLoading) return;
        _ = _db.SaveSettingAsync("lectionary", value ? "N" : "S");
        LectionaryChanged?.Invoke();
    }

    /// <summary>Wydanie lekcjonarza zmienione Z ZEWNĄTRZ (tablet) — zob. <see cref="RaiseDioceseChanged"/>.</summary>
    public void RaiseLectionaryChanged() => LectionaryChanged?.Invoke();

    // Pętla slajdów („tryb przed mszą") — interwał w sekundach

    [ObservableProperty] private int _loopIntervalSeconds = SlideLoop.DefaultIntervalSeconds;

    private bool _loopIntervalLoading;

    partial void OnLoopIntervalSecondsChanged(int value)
    {
        var clamped = SlideLoop.ClampInterval(value);
        if (clamped != value) { LoopIntervalSeconds = clamped; return; }
        _display.LoopIntervalSeconds = clamped;
        if (_loopIntervalLoading) return;
        _ = _db.SaveSettingAsync("loop_interval", clamped.ToString());
    }

    // Nazwa parafii — tak Cantio przedstawia się Pilotowi (zapis od razu, bez przycisku Zapisz)

    /// <summary>Nazwa zapisana — MainWindow rozgłasza ją Pilotom.</summary>
    public event Action? ParishNameChanged;

    [ObservableProperty] private string _parishName = "";

    private bool _parishNameLoading;

    partial void OnParishNameChanged(string value)
    {
        if (!_parishNameLoading) _ = SaveParishNameAsync(value.Trim());
    }

    private async Task SaveParishNameAsync(string name)
    {
        await _db.SaveSettingAsync(BaseIdentity.KeyParishName, name);
        ParishNameChanged?.Invoke();
    }

    // Tagi formatowania

    [ObservableProperty] private ObservableCollection<TextFormatTag> _textTags = [];

    // Preview

    private static readonly string[] _sampleLines =
    [
        "Bóg jest miłością i kto trwa w miłości,",
        "trwa w Bogu, a Bóg trwa w nim.",
        "Miejcie odwagę żyć dla miłości,",
        "bo miłość nigdy nie ustaje."
    ];

    public string PreviewText => string.Join("\n", _sampleLines);

    public FontFamily PreviewFontFamily => Helpers.EmbeddedFonts.Resolve(FontFamily);
    public FontWeight PreviewFontWeight => FontBold ? FontWeights.Bold : FontWeights.Normal;
    public TextAlignment PreviewTextAlignment => TextAlign switch
    {
        "left" => TextAlignment.Left,
        "right" => TextAlignment.Right,
        _ => TextAlignment.Center
    };
    public Brush PreviewTextBrush => ToBrush(TextColor) ?? Brushes.White;
    public Brush PreviewBackgroundBrush => GradientEnabled
        ? BuildGradient(GradientType, GradientColor1, GradientColor2, GradientAngle)
        : ToBrush(BackgroundColor) ?? Brushes.Black;
    public Brush TextColorSwatch => PreviewTextBrush;
    public Brush BgColorSwatch => ToBrush(BackgroundColor) ?? Brushes.Black;
    public Brush GradientColor1Swatch => ToBrush(GradientColor1) ?? Brushes.Black;
    public Brush GradientColor2Swatch => ToBrush(GradientColor2) ?? Brushes.DarkBlue;

    public VerticalAlignment PreviewVerticalAlignment => TextPosition switch
    {
        "top" => VerticalAlignment.Top,
        "bottom" => VerticalAlignment.Bottom,
        _ => VerticalAlignment.Center
    };

    public double PreviewFontSize
    {
        get
        {
            const double previewWidth = 960;
            const double slideWidth = 1920;
            double scale = previewWidth / slideWidth;
            return FontSize * scale;
        }
    }

    public double PreviewLineHeight => PreviewFontSize * LineHeightMultiplier;

    // Presets

    public List<ColorPreset> BgPresets { get; } =
    [
        new("#000000", "Czarny"),
        new("#0a0a1a", "Granat"),
        new("#1a0a00", "Brąz"),
        new("#001400", "Zieleń"),
        new("#1a1a2e", "Granat 2"),
        new("#0d0d0d", "Prawie czarny"),
    ];

    public List<ColorPreset> TextPresets { get; } =
    [
        new("#FFFFFF", "Biały"),
        new("#FFFDE7", "Kremowy"),
        new("#FFF9C4", "Żółtawy"),
        new("#E3F2FD", "Błękitny"),
        new("#c9a84c", "Złoty"),
    ];

    // Commands

    [RelayCommand] private void SetGradientType(string t) => GradientType = t;

    [RelayCommand] private void PickTextColor() => PickColor(c => TextColor = c, TextColor);
    [RelayCommand] private void PickBgColor() => PickColor(c => BackgroundColor = c, BackgroundColor);
    [RelayCommand] private void PickGradientColor1() => PickColor(c => GradientColor1 = c, GradientColor1);
    [RelayCommand] private void PickGradientColor2() => PickColor(c => GradientColor2 = c, GradientColor2);

    private void PickColor(Action<string> setter, string current)
    {
        Color initial;
        try { initial = (Color)ColorConverter.ConvertFromString(current); }
        catch { initial = Colors.White; }
        var dlg = new ColorPickerWindow(initial) { Owner = Application.Current.MainWindow };
        if (dlg.ShowDialog() == true) setter(dlg.SelectedHex);
    }

    // ─── Wygaszony ekran (własny kolor/obrazek zamiast czerni) ────────────────

    [ObservableProperty] private string _blankColor = "#000000";
    [ObservableProperty] private string? _blankImagePath;

    private bool _blankLoading;

    partial void OnBlankColorChanged(string value) => ApplyBlank();
    partial void OnBlankImagePathChanged(string? value) => ApplyBlank();

    private void ApplyBlank()
    {
        Brush brush;
        try { brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(BlankColor)); }
        catch { brush = Brushes.Black; }
        brush.Freeze();
        _projection.BlankBrush = brush;
        // W settings trzymamy ścieżkę relatywną; projektor potrzebuje absolutnej
        _projection.BlankImagePath = BlankImagePath == null ? null : ImageStorage.Resolve(BlankImagePath);
        if (_blankLoading) return;
        _ = _db.SaveSettingAsync("blank_color", BlankColor);
        _ = _db.SaveSettingAsync("blank_image_path", BlankImagePath ?? "");
    }

    [RelayCommand] private void PickBlankColor() => PickColor(c => BlankColor = c, BlankColor);

    [RelayCommand]
    private void SelectBlankImage()
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Obrazki (*.jpg;*.jpeg;*.png;*.bmp;*.webp)|*.jpg;*.jpeg;*.png;*.bmp;*.webp|Wszystkie pliki (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        BlankImagePath = ImageStorage.Import(dlg.FileName);
    }

    [RelayCommand] private void RemoveBlankImage() => BlankImagePath = null;

    [RelayCommand] private void AddTag() => TextTags.Add(new TextFormatTag { Name = "tag" });

    [RelayCommand] private void RemoveTag(TextFormatTag tag) => TextTags.Remove(tag);

    [RelayCommand]
    private void PickTagColor(TextFormatTag tag)
    {
        Color initial;
        try { initial = (Color)ColorConverter.ConvertFromString(tag.Color); }
        catch { initial = Colors.White; }
        var dlg = new ColorPickerWindow(initial) { Owner = Application.Current.MainWindow };
        if (dlg.ShowDialog() == true) tag.Color = dlg.SelectedHex;
    }

    private void RebuildCustomTags() => TextBlockHelper.SetCustomTagsFromDefinitions(TextTags);

    [RelayCommand] private void SetTextAlign(string a) => TextAlign = a;
    [RelayCommand] private void SetTextPosition(string p) => TextPosition = p;
    [RelayCommand] private void SetBgColor(string c) => BackgroundColor = c;
    [RelayCommand] private void SetTextColor(string c) => TextColor = c;
    [RelayCommand] private void SelectScreen(ScreenOption screen) => SelectedScreen = screen;

    [RelayCommand]
    private void BrowseBackground()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Wybierz obraz tła",
            Filter = "Obrazy (*.jpg;*.jpeg;*.png;*.bmp)|*.jpg;*.jpeg;*.png;*.bmp"
        };
        if (dlg.ShowDialog() == true)
            BackgroundImagePath = dlg.FileName;
    }

    [RelayCommand] private void ClearBackground() => BackgroundImagePath = null;

    [RelayCommand]
    private async Task SaveAsync()
    {
        _liveTimer?.Stop();   // nie dogoni zapisu starym stanem
        await _db.SaveSettingAsync("font_family", FontFamily);
        await _db.SaveSettingAsync("font_size", FontSize.ToString());
        await _db.SaveSettingAsync("font_bold", FontBold ? "true" : "false");
        await _db.SaveSettingAsync("text_align", TextAlign);
        await _db.SaveSettingAsync("line_height", LineHeightMultiplier.ToString());
        await _db.SaveSettingAsync("text_color", TextColor);
        await _db.SaveSettingAsync("shadow_enabled", ShadowEnabled ? "true" : "false");
        await _db.SaveSettingAsync("shadow_blur", ShadowBlur.ToString());
        await _db.SaveSettingAsync("shadow_depth", ShadowDepth.ToString());
        await _db.SaveSettingAsync("shadow_opacity", ShadowOpacity.ToString());
        await _db.SaveSettingAsync("bg_color", BackgroundColor);
        await _db.SaveSettingAsync("bg_image", BackgroundImagePath ?? "");
        await _db.SaveSettingAsync("bg_image_opacity", BackgroundImageOpacity.ToString());
        await _db.SaveSettingAsync("text_position", TextPosition);
        await _db.SaveSettingAsync("text_margin_top", TextMarginTop.ToString());
        await _db.SaveSettingAsync("text_margin_bottom", TextMarginBottom.ToString());
        await _db.SaveSettingAsync("text_margin_left", TextMarginLeft.ToString());
        await _db.SaveSettingAsync("text_margin_right", TextMarginRight.ToString());
        // Stare klucze (lewo/góra) — dla starego Pilota i starszych ścieżek odczytu.
        await _db.SaveSettingAsync("text_margin_h", TextMarginLeft.ToString());
        await _db.SaveSettingAsync("text_margin_v", TextMarginTop.ToString());
        if (SelectedScreen != null)
            await _db.SaveSettingAsync("projection_screen", SelectedScreen.Index.ToString());
        await _db.SaveSettingAsync("bg_gradient_enabled", GradientEnabled ? "true" : "false");
        await _db.SaveSettingAsync("bg_gradient_type", GradientType);
        await _db.SaveSettingAsync("bg_gradient_color1", GradientColor1);
        await _db.SaveSettingAsync("bg_gradient_color2", GradientColor2);
        await _db.SaveSettingAsync("bg_gradient_angle", GradientAngle.ToString());

        await _db.SaveSettingAsync("language", SelectedLanguage);
        await _db.SaveSettingAsync("load_last_setlist", LoadLastSetlistOnStartup ? "1" : "0");
        await _db.SaveSettingAsync("font_auto_fit", FontAutoFit ? "true" : "false");
        await _db.SaveSettingAsync(SlideFontFit.SettingKey, SlideFontFit.ToSetting(FitScope));
        await _db.SaveSettingAsync("psalm_category_id", (SelectedPsalmCategory?.Id ?? 0).ToString());
        await _db.SaveSettingAsync("psalm_full_text", PsalmFullText ? "true" : "false");
        PsalmsChanged?.Invoke();
        await _db.SaveSettingAsync(PsalmRefrain.SettingKey, PsalmRefrain.ToSetting(PsalmRefrainScale));
        await _db.SaveTextTagsAsync(TextTags.ToList());
        RebuildCustomTags();
        _display.SettingsOverride = null;   // od teraz źródłem jest baza
        _projection.ApplySettings(_db.GetSettings());
        Saved?.Invoke();
    }

    /// <summary>
    /// Ustawienia zmieniono Z ZEWNĄTRZ (komenda <c>set_display_settings</c> z tabletu) — pola
    /// zakładki WYGLĄD muszą pokazać nowy stan bazy, inaczej najbliższe „ZAPISZ USTAWIENIA"
    /// w oknie cofnęłoby zmianę operatora przy tablecie.
    ///
    /// Świadomie NIE odpala <see cref="Saved"/>: ten event rozgłasza teraz <c>display_settings_data</c>
    /// do Pilotów, a broadcast po komendzie z tabletu poszedł już z handlera — poleciałby drugi raz.
    /// Przebudowę slajdów wywołuje `MainWindow` tuż po tej metodzie.
    /// </summary>
    public async Task ApplyExternalSettingsAsync()
    {
        await LoadAsync();
        _projection.ApplySettings(_db.GetSettings());
    }

    [RelayCommand]
    private async Task ResetAsync()
    {
        FontFamily = "Segoe UI"; FontSize = 36; FontBold = false;
        TextAlign = "center"; LineHeightMultiplier = 1.35;
        TextColor = "#FFFFFF"; ShadowEnabled = true;
        ShadowBlur = 8; ShadowDepth = 2; ShadowOpacity = 0.8;
        BackgroundColor = "#000000"; BackgroundImagePath = null;
        BackgroundImageOpacity = 1.0;
        GradientEnabled = false; GradientType = "linear"; GradientColor1 = "#000000"; GradientColor2 = "#1a1a2e"; GradientAngle = 180;
        TextPosition = "center";
        TextMarginTop = 60; TextMarginBottom = 60; TextMarginLeft = 80; TextMarginRight = 80;
        FontAutoFit = true;
        FitScope = FontFitScope.Song;
        PsalmRefrainScale = PsalmRefrain.DefaultScale;
        await SaveAsync();
    }

    // Ogólne

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FontSizeLabel))]
    [NotifyPropertyChangedFor(nameof(FontFitMode))]
    [NotifyPropertyChangedFor(nameof(FontSizeLabel))]
    private bool _fontAutoFit = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FontFitMode))]
    private FontFitScope _fitScope = FontFitScope.Song;

    /// <summary>
    /// Trzy tryby dopasowania czcionki jako JEDNA pozycja comboboksa (0 = stała wielkość,
    /// 1 = dopasowana do zwrotki, 2 = dopasowana do pieśni). Nośnikiem w bazie zostają DWA
    /// niezależne klucze (`font_auto_fit` + `font_fit_scope`) — stary Pilot i stare bazy
    /// rozumieją pierwszy z nich bez zmiany znaczenia.
    /// </summary>
    public int FontFitMode
    {
        get => !FontAutoFit ? 0 : (FitScope == FontFitScope.Verse ? 1 : 2);
        set
        {
            FontAutoFit = value != 0;
            // Tryb „stała wielkość" nie ma zakresu — zostaje ostatnio wybrany, żeby powrót do
            // auto-dopasowania nie gubił wyboru użytkownika.
            if (value != 0) FitScope = value == 1 ? FontFitScope.Verse : FontFitScope.Song;
        }
    }

    // Autostart

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    [ObservableProperty] private bool _runOnStartup;

    partial void OnRunOnStartupChanged(bool value)
    {
        using var key = WinReg.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (key == null) return;
        if (value) key.SetValue("Cantio", $"\"{Environment.ProcessPath}\"");
        else key.DeleteValue("Cantio", throwOnMissingValue: false);
    }

    // Tryb pracy (dual / serwer dla CantioPilota)

    private bool _serverModeLoading;

    [ObservableProperty] private bool _serverMode;

    /// <summary>Zmiana działa po restarcie — tryb czytany jest raz, przy starcie aplikacji.</summary>
    public bool ServerModeRestartHintVisible => ServerMode != AppMode.IsServer;

    partial void OnServerModeChanged(bool value)
    {
        OnPropertyChanged(nameof(ServerModeRestartHintVisible));
        if (_serverModeLoading) return;
        // Zapis NATYCHMIAST — pole nie jest objęte globalnym „ZAPISZ USTAWIENIA",
        // a cicho zgubiony wybór trybu oznacza mini PC, który po restarcie wraca do trybu dual.
        _ = _db.SaveSettingAsync(
            AppMode.SettingKey,
            AppMode.ToSettingValue(value ? AppModeKind.Server : AppModeKind.Dual));

        // Włączenie trybu serwerowego wymusza autostart (mini PC musi wstać sam po
        // zaniku prądu) — świadomie ASYMETRYCZNE: wyłączenie trybu serwerowego NIE
        // wyłącza autostartu, bo użytkownik mógł go chcieć niezależnie od trybu.
        // Reużywa OnRunOnStartupChanged (ta sama ścieżka co checkbox autostartu),
        // więc UI nie kłamie o stanie rejestru.
        if (value) RunOnStartup = true;
    }

    // Baza danych

    // Ścieżki liczy Helpers/AppPaths — to samo miejsce, z którego korzystają operacje
    // wywoływane z tabletu (PilotMaintenance). Dwie niezależne arytmetyki tych samych
    // ścieżek oznaczałyby, że kopia z okna i kopia z tabletu mogą dotyczyć innej bazy.
    private static string DbPath => AppPaths.DbPath;

    private static string AppDataFolder => AppPaths.Root;

    [RelayCommand]
    private void BackupDatabase()
    {
        var dlg = new SaveFileDialog
        {
            Title = LocalizationManager.Get("Settings.BackupDb"),
            Filter = "SQLite (*.db)|*.db",
            FileName = MaintenanceOps.BackupFileName(DateTime.Now)
        };
        if (dlg.ShowDialog() != true) return;
        // Ta sama operacja, co `maintenance_run {op:"backup_db"}` z tabletu — różni się
        // WYŁĄCZNIE tym, skąd bierze się ścieżka docelowa.
        MaintenanceOps.BackupDatabase(dlg.FileName);
    }

    [RelayCommand]
    private void RestoreDatabase()
    {
        var dlg = new OpenFileDialog
        {
            Title = LocalizationManager.Get("Settings.RestoreDb"),
            Filter = "SQLite (*.db)|*.db"
        };
        if (dlg.ShowDialog() != true) return;
        // Ta sama kontrola, co przy przywracaniu z tabletu: plik, który nie jest bazą SQLite,
        // daje program, który nie wstaje. W oknie ktoś to odkręci, przy mini PC w zakrystii nikt.
        if (!MaintenanceOps.LooksLikeSqliteDatabase(dlg.FileName))
        {
            MessageBox.Show(LocalizationManager.Get("Msg.RestoreDbNotDatabase"), "Cantio",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (MessageBox.Show(LocalizationManager.Get("Msg.RestoreDbConfirm"), "Cantio",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try { MaintenanceOps.RestoreDatabase(dlg.FileName); }
        catch (Microsoft.Data.Sqlite.SqliteException ex) { ShowDatabaseUntouched(ex); return; }
        RestartApp();
    }

    [RelayCommand]
    private async Task ClearDatabaseAsync()
    {
        if (MessageBox.Show(LocalizationManager.Get("Msg.ClearDbConfirm"), "Cantio",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await MaintenanceOps.ClearDatabaseAsync(_db);
        RestartApp();
    }

    [RelayCommand]
    private void ExportZip()
    {
        var dlg = new SaveFileDialog
        {
            Title = LocalizationManager.Get("Settings.ExportZip"),
            Filter = "ZIP (*.zip)|*.zip",
            FileName = MaintenanceOps.ExportFileName(DateTime.Now)
        };
        if (dlg.ShowDialog() != true) return;
        // Jak przy kopii zapasowej: identyczna operacja co `maintenance_run {op:"export_zip"}`,
        // tylko ścieżka pochodzi z okna dialogowego zamiast z folderu wymiany.
        MaintenanceOps.ExportZip(dlg.FileName);
    }

    /// <summary>Plik z nagłówkiem SQLite, ale uszkodzony w środku (albo bieżąca baza zablokowana): nic nie podmieniono.</summary>
    private static void ShowDatabaseUntouched(Exception ex) =>
        MessageBox.Show(LocalizationManager.Get("Msg.RestoreDbNotDatabase") + "\n\n" + ex.Message,
            "Cantio", MessageBoxButton.OK, MessageBoxImage.Error);

    [RelayCommand]
    private void ImportZip()
    {
        var dlg = new OpenFileDialog
        {
            Title = LocalizationManager.Get("Settings.ImportZip"),
            Filter = "ZIP (*.zip)|*.zip"
        };
        if (dlg.ShowDialog() != true) return;
        if (MessageBox.Show(LocalizationManager.Get("Msg.ImportZipConfirm"), "Cantio",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            // Rozpakowanie ma JEDNĄ implementację (`MaintenanceOps.ImportZip`) wspólną z komendą
            // z tabletu — i to ona odrzuca wpisy wychodzące poza katalog danych („zip slip”).
            // Wcześniej pętla tutaj rozpakowywała `Path.Combine(katalog, entry.FullName)` bez
            // żadnej kontroli, więc wpis `..\..\cokolwiek` zapisywał plik gdzie indziej.
            MaintenanceOps.ImportZip(dlg.FileName);
        }
        catch (MaintenanceOps.NotADatabaseEntryException)
        {
            MessageBox.Show(LocalizationManager.Get("Msg.ImportZipNotADatabase"),
                "Cantio", MessageBoxButton.OK, MessageBoxImage.Error);
            return;   // NIC nie zostało rozpakowane (podklasa UnsafeZipEntryException — musi być przed nią)
        }
        catch (MaintenanceOps.ZipRefusedException ex)
        {
            MessageBox.Show(LocalizationManager.Get("Msg.ImportZipRefused." + ex.EntryName),
                "Cantio", MessageBoxButton.OK, MessageBoxImage.Error);
            return;   // też podklasa UnsafeZipEntryException
        }
        catch (MaintenanceOps.UnsafeZipEntryException ex)
        {
            MessageBox.Show(
                LocalizationManager.Get("Msg.ImportZipUnsafeEntry") + "\n\n" + ex.EntryName,
                "Cantio", MessageBoxButton.OK, MessageBoxImage.Error);
            return;   // NIC nie zostało rozpakowane — restart byłby kłamstwem o wykonanej operacji
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) { ShowDatabaseUntouched(ex); return; }
        RestartApp();
    }

    private static void RestartApp()
    {
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true });
        App.IsShuttingDown = true;
        Application.Current.Shutdown();
    }

    [ObservableProperty] private bool _isImportingPsalmy = false;

    [RelayCommand(CanExecute = nameof(CanImportPsalmy))]
    private async Task ImportPsalmyAsync()
    {
        IsImportingPsalmy = true;
        try
        {
            int count = await _db.ImportPsalmySeedAsync();
            if (count >= 0) PsalmsChanged?.Invoke();
            if (count == -1)
                MessageBox.Show(
                    LocalizationManager.Get("Msg.PsalmyCategoryMissing"),
                    "Cantio", MessageBoxButton.OK, MessageBoxImage.Warning);
            else
                MessageBox.Show(
                    string.Format(LocalizationManager.Get("Msg.PsalmyImported"), count),
                    "Cantio", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally { IsImportingPsalmy = false; }
    }

    private bool CanImportPsalmy() => !IsImportingPsalmy;

    partial void OnIsImportingPsalmyChanged(bool value) => ImportPsalmyCommand.NotifyCanExecuteChanged();

    public string FontSizeLabel => FontAutoFit
        ? (Application.Current.TryFindResource("Settings.FontSizeMin") as string ?? "Rozmiar minimalny")
        : (Application.Current.TryFindResource("Settings.FontSize") as string ?? "Rozmiar czcionki");

    [ObservableProperty]
    private bool _loadLastSetlistOnStartup;

    [ObservableProperty] private ObservableCollection<Category> _psalmCategories = [];
    [ObservableProperty] private Category? _selectedPsalmCategory;
    [ObservableProperty] private bool _psalmFullText;

    /// <summary>
    /// Rozmiar refrenu/aklamacji psalmu w % czcionki (klucz <c>psalm_refrain_scale</c>). Zapisywany
    /// razem z resztą przez „ZAPISZ USTAWIENIA"; wartość spoza zakresu przycinana (<see cref="PsalmRefrain"/>).
    /// </summary>
    [ObservableProperty] private int _psalmRefrainScale = PsalmRefrain.DefaultScale;

    partial void OnPsalmRefrainScaleChanged(int value)
    {
        var clamped = PsalmRefrain.Clamp(value);
        if (clamped != value) PsalmRefrainScale = clamped;
    }

    // Load

    private async Task LoadAsync()
    {
        _loading = true;   // wczytanie z bazy to nie edycja — bez podglądu na żywo
        _liveTimer?.Stop();
        _display.SettingsOverride = null;
        try { await LoadCoreAsync(); }
        finally { _loading = false; }
    }

    private async Task LoadCoreAsync()
    {
        var s = _db.GetSettings();
        FontFamily = s.FontFamily;
        FontSize = s.FontSize;
        FontBold = s.FontBold;
        TextAlign = s.TextAlign;
        LineHeightMultiplier = s.LineHeightMultiplier;
        TextColor = s.TextColor;
        ShadowEnabled = s.ShadowEnabled;
        ShadowBlur = s.ShadowBlur;
        ShadowDepth = s.ShadowDepth;
        ShadowOpacity = s.ShadowOpacity;
        BackgroundColor = s.BackgroundColor;
        BackgroundImagePath = s.BackgroundImagePath;
        BackgroundImageOpacity = s.BackgroundImageOpacity;
        GradientEnabled = s.GradientEnabled;
        GradientType = s.GradientType;
        GradientColor1 = s.GradientColor1;
        GradientColor2 = s.GradientColor2;
        GradientAngle = s.GradientAngle;
        TextPosition = s.TextPosition;
        TextMarginTop = s.TextMarginTop;
        TextMarginBottom = s.TextMarginBottom;
        TextMarginLeft = s.TextMarginLeft;
        TextMarginRight = s.TextMarginRight;
        TextTags = new ObservableCollection<TextFormatTag>(s.TextTags);
        RebuildCustomTags();

        var screenIdx = await _db.GetSettingAsync("projection_screen");
        SelectedScreen = int.TryParse(screenIdx, out int idx)
            ? Screens.FirstOrDefault(s2 => s2.Index == idx) ?? Screens.FirstOrDefault()
            : Screens.Count > 1 ? Screens[1] : Screens.FirstOrDefault();

        SelectedLanguage = await _db.GetSettingAsync("language") ?? "pl";
        SelectedTheme = await _db.GetSettingAsync("ui_theme") ?? "obsidian";
        RunOnStartup = WinReg.CurrentUser.OpenSubKey(RunKey)?.GetValue("Cantio") != null;

        _serverModeLoading = true;
        ServerMode = AppMode.Parse(await _db.GetSettingAsync(AppMode.SettingKey)
                                   ?? AppMode.ToSettingValue(AppMode.Current)) == AppModeKind.Server;
        _serverModeLoading = false;
        OnPropertyChanged(nameof(ServerModeRestartHintVisible));

        _dioceseLoading = true;
        var diocese = await _db.GetSettingAsync("diocese") ?? "";
        SelectedDioceseOption = diocese.Length > 0 && DioceseOptions.Contains(diocese)
            ? diocese : "— kalendarz ogólny —";
        _dioceseLoading = false;

        _lectionaryLoading = true;
        LectionaryNew = LectionaryFilter.Normalize(await _db.GetSettingAsync("lectionary")) == "N";
        _lectionaryLoading = false;

        _blankLoading = true;
        BlankColor = await _db.GetSettingAsync("blank_color") ?? "#000000";
        var blankImg = await _db.GetSettingAsync("blank_image_path");
        BlankImagePath = string.IsNullOrEmpty(blankImg) ? null : blankImg;
        _blankLoading = false;
        ApplyBlank();

        var loadLast = await _db.GetSettingAsync("load_last_setlist");
        LoadLastSetlistOnStartup = loadLast == "1";

        _loopIntervalLoading = true;
        LoopIntervalSeconds = SlideLoop.ParseInterval(await _db.GetSettingAsync("loop_interval"));
        _loopIntervalLoading = false;

        _parishNameLoading = true;
        ParishName = await _db.GetSettingAsync(BaseIdentity.KeyParishName) ?? "";
        _parishNameLoading = false;
        FontAutoFit = s.FontAutoFit;
        FitScope = s.FontFitScope;

        var allCategories = await _db.GetCategoriesAsync();
        var noneCategory = new Category { Id = 0, Name = "(brak)" };
        PsalmCategories = new ObservableCollection<Category>(
            new[] { noneCategory }.Concat(allCategories.OrderBy(c => c.Number))
        );
        SelectedPsalmCategory = PsalmCategories.FirstOrDefault(c => c.Id == s.PsalmCategoryId) ?? noneCategory;
        PsalmRefrainScale = s.PsalmRefrainScale;
        PsalmFullText = s.PsalmFullText;
    }

    private void LoadScreens()
    {
        var screenWord  = Application.Current.TryFindResource("Settings.Screen")  as string ?? "Screen";
        var primaryWord = Application.Current.TryFindResource("Settings.ScreenPrimary") as string ?? "(primary)";
        Screens = Screen.AllScreens
            .Select((s, i) => new ScreenOption
            {
                Index = i,
                Label = $"{screenWord} {i + 1}{(s.Primary ? $" {primaryWord}" : "")}  {(int)s.WpfBounds.Width}×{(int)s.WpfBounds.Height}"
            }).ToList();
    }

    private static Brush? ToBrush(string hex)
    {
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); }
        catch { return null; }
    }

    private static Brush BuildGradient(string type, string hex1, string hex2, double angleDeg)
    {
        Color c1, c2;
        try { c1 = (Color)ColorConverter.ConvertFromString(hex1); } catch { c1 = Colors.Black; }
        try { c2 = (Color)ColorConverter.ConvertFromString(hex2); } catch { c2 = Colors.Black; }

        if (type == "radial")
            return new RadialGradientBrush(c1, c2);

        var rad = angleDeg * Math.PI / 180.0;
        return new LinearGradientBrush(c1, c2,
            new Point(0.5 - Math.Cos(rad) / 2, 0.5 - Math.Sin(rad) / 2),
            new Point(0.5 + Math.Cos(rad) / 2, 0.5 + Math.Sin(rad) / 2));
    }
}