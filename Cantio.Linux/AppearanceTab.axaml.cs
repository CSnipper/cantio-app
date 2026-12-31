using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Cantio.Helpers;
using Cantio.Models;
using Cantio.Services;

namespace Cantio.Linux;

/// <summary>Czego zakładka WYGLĄD potrzebuje od okna operatora.</summary>
internal sealed record AppearanceWindow(
    Action<Func<Task>> Run, Action<string, Func<Task>> Ask, Func<string, IReadOnlyCollection<string>, Task<string?>> PickImage);

/// <summary>
/// Szkic wyglądu (plan 5c D4): dwie kopie z bazy, <c>_loaded</c> i <c>_draft</c>. Kontrolki zmieniają tylko szkic i podgląd;
/// ZAPISZ wysyła różnicę tą samą drogą co Pilot. Każde pole dokłada do <c>_show</c> przepisanie szkicu do kontrolki
/// (pod flagą <c>_syncing</c>). Wyjątek: motyw okna zapisuje się od razu. Wszystko na wątku UI.
/// </summary>
internal sealed partial class AppearanceTab : UserControl
{
    private sealed record Choice(string Value, string Text) { public override string ToString() => Text; }

    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".bmp", ".webp"];

    // Próbki: te z Windows (tekst, tło) plus kilka do tagów i gradientu
    private static readonly string[] TextColors = ["#FFFFFF", "#FFFDE7", "#FFF9C4", "#E3F2FD", "#c9a84c", "#e05555", "#7ec97e"];
    private static readonly string[] BackColors = ["#000000", "#0a0a1a", "#1a0a00", "#001400", "#1a1a2e", "#0d0d0d", "#FFFFFF"];

    private const string SampleVerse =
        "Bóg jest miłością i kto trwa w miłości,\ntrwa w Bogu, a Bóg trwa w nim.\nMiejcie odwagę żyć dla miłości,\nbo miłość nigdy nie ustaje.";
    private const string SampleRefrain = "Pan jest moim pasterzem,\nniczego mi nie braknie.";

    private readonly SettingsContext _c;
    private readonly DatabaseService _db;
    private readonly ProjectionSession _session;
    private readonly AppearanceWindow _w;
    private readonly List<Action> _show = [];
    private readonly ProjectionCanvas _preview = new(), _blankPreview = new();
    private readonly SlideLayout _layout = new(new AvaloniaTextMeasurer());
    private DisplaySettings _loaded = new(), _draft = new();
    private Action _showTheme = () => { };
    private bool _syncing;
    private bool _refrainSample;   // po ruszeniu suwaka refrenu podgląd pokazuje refren psalmu

    public AppearanceTab(SettingsContext context, DatabaseService db, ProjectionSession session, AppearanceWindow window)
    {
        InitializeComponent();
        _c = context; _db = db; _session = session; _w = window;
        PreviewBox.Child = _preview;
        BuildFontColumn();
        BuildColorColumn();

        AddTag.Click += (_, _) => { _draft.TextTags.Add(new TextFormatTag { Name = "tag" }); ShowTags(); };
        Save.Click += (_, _) => _w.Run(SaveAsync);
        Reload.Click += (_, _) => _w.Run(() => { Load(); return Task.CompletedTask; });
        ResetButton.Click += (_, _) => { AppearanceRules.Reset(_draft); ShowDraft(); Say("Przywrócono ustawienia domyślne. Zapisz, żeby je zastosować."); };

        _c.Admin.Changed += (source, kind) =>
        {
            if (source == PilotChangeSource.Phone && kind == PilotChangeKind.Display)
                Dispatcher.UIThread.Post(() => _w.Run(() => { PhoneChanged(); return Task.CompletedTask; }));
        };
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty && IsVisible && !Dirty) _w.Run(() => { Load(); return Task.CompletedTask; }); };
        _w.Run(() => { Load(); return Task.CompletedTask; });
    }

    private bool Dirty => AppearanceRules.Changes(_loaded, _draft).Count > 0 || AppearanceRules.TagsChanged(_loaded.TextTags, _draft.TextTags);

    private void Load()
    {
        (_loaded, _draft) = (_db.GetSettings(), _db.GetSettings());
        Reload.IsVisible = false;
        Say("");
        _syncing = true;
        try { _showTheme(); }
        finally { _syncing = false; }
        ShowDraft();
        ShowTags();
    }

    private void PhoneChanged()
    {
        if (!Dirty) { Load(); return; }
        Reload.IsVisible = true;   // szkic zostaje; zapis i tak wyśle tylko to, co użytkownik zmienił
        Say("Wygląd zmieniono z telefonu.");
    }

    private void Say(string text, bool error = false)
    {
        Message.Text = text;
        Message.Foreground = this.TryFindResource(error ? "Brush.StatusLive" : "Brush.TextMuted", ActualThemeVariant, out var v) && v is IBrush b
            ? b : Brushes.Gray;
    }

    private async Task SaveAsync()
    {
        var changes = AppearanceRules.Changes(_loaded, _draft);
        bool tags = AppearanceRules.TagsChanged(_loaded.TextTags, _draft.TextTags);
        if (changes.Count == 0 && !tags) { Say("Nie ma nic do zapisania."); return; }
        Lock(true);   // zmiana w trakcie zapisu przepadłaby przy wczytaniu
        try
        {
            if (changes.Count > 0)
            {
                var ack = await _c.Admin.ApplyDisplayAsync(AppearanceRules.Json(changes));
                if (!SettingsRules.AckTrue(ack))
                {
                    var why = AppearanceRules.Refusal(ack);
                    AppLog.Write("Linux", $"Wygląd: {why}");
                    Say(why, true);
                    return;
                }
            }
            if (tags)
            {
                await _db.SaveTextTagsAsync(_draft.TextTags);
                await _session.RefreshAsync();   // „tylko podgląd" zmienia slajdy
            }
            Load();
            Say("Zapisano ustawienia.");
        }
        finally { Lock(false); }
    }

    private void Lock(bool on) => Columns.IsEnabled = Save.IsEnabled = ResetButton.IsEnabled = !on;

    // ─── szkic → kontrolki i podgląd ──────────────────────────────────────────────────────────────────────

    private void ShowDraft()
    {
        _syncing = true;
        try { foreach (var show in _show) show(); }
        finally { _syncing = false; }
        ShowPreview();
    }

    private void Edit(Action change, bool refrain = false)
    {
        if (_syncing) return;
        _refrainSample = refrain;
        change();
        ShowDraft();
    }

    /// <summary>Te same <see cref="SongSlideBuilder"/> i rysowanie co na projekcji, w rozmiarze projekcji; całość skaluje Viewbox.</summary>
    private void ShowPreview()
    {
        double w = _session.SlideWidth, h = _session.SlideHeight;
        var verse = new Verse { Type = _refrainSample ? "c" : "v", Text = _refrainSample ? SampleRefrain : SampleVerse };
        var slide = SongSlideBuilder.BuildSlides([verse], _refrainSample, null, _draft, w, h, _layout)[0];
        var frame = new ProjectorFrame(SlideText.StripFormatTags(slide.Text), slide.FontSize, null, null);
        foreach (var (canvas, blanked) in new[] { (_preview, false), (_blankPreview, true) })
        {
            canvas.Width = w;
            canvas.Height = h;
            canvas.ShowSample(_draft, frame, blanked);
        }
    }

    // ─── kolumny ──────────────────────────────────────────────────────────────────────────────────────────

    private void BuildFontColumn()
    {
        var p = FontColumn;
        BuildTheme(p);
        Title(p, "CZCIONKA");

        Combo(p, "Dopasowanie rozmiaru czcionki", "LookFit",
            () => [new("0", "Stała wielkość"), new("1", "Dopasowana do zwrotki"), new("2", "Dopasowana do pieśni")],
            () => !_draft.FontAutoFit ? "0" : _draft.FontFitScope == FontFitScope.Verse ? "1" : "2",
            v =>
            {
                _draft.FontAutoFit = v != "0";
                if (v != "0") _draft.FontFitScope = v == "1" ? FontFitScope.Verse : FontFitScope.Song;   // „stała" nie zmienia zakresu
            });
        var sizeLabel = Slide(p, "", "LookFontSize", 10, 200, 1, () => _draft.FontSize, v => _draft.FontSize = v, "0");
        _show.Add(() => sizeLabel.Text = _draft.FontAutoFit ? "Rozmiar minimalny" : "Rozmiar czcionki");
        Slide(p, "Rozmiar refrenu psalmu (%)", "LookRefrain", PsalmRefrain.MinScale, PsalmRefrain.MaxScale, 10,
            () => _draft.PsalmRefrainScale, v => _draft.PsalmRefrainScale = (int)v, "0", refrain: true);
        Hint(p, "Refren i aklamacja w trybie psalmu: procent rozmiaru czcionki. Za długi refren zmniejsza się tak, by zmieścił się na jednym slajdzie.");

        Combo(p, "Rodzina czcionki", "LookFont",
            () =>
            {
                var names = FontCatalog.EmbeddedNames.ToList();
                if (!FontCatalog.IsEmbedded(_loaded.FontFamily)) names.Insert(0, _loaded.FontFamily);
                return names.Select(n => new Choice(n, AppearanceRules.FontLabel(n))).ToList();
            },
            // nazwa z bazy bywa inną wielkością liter niż wbudowana: wskazujemy pozycję, nie zmieniając szkicu
            () => FontCatalog.EmbeddedNames.FirstOrDefault(n => n.Equals(_draft.FontFamily, StringComparison.OrdinalIgnoreCase)) ?? _draft.FontFamily,
            v => _draft.FontFamily = v);
        Check(p, "Pogrubienie", "LookBold", () => _draft.FontBold, v => _draft.FontBold = v);
        Radios(p, "Wyrównanie", "LookAlign", [("left", "Lewo"), ("center", "Wyśrodkuj"), ("right", "Prawo")],
            () => _draft.TextAlign, v => _draft.TextAlign = v);
        Slide(p, "Odstęp między wierszami", "LookLineHeight", 1.3, 2.5, 0.05,
            () => _draft.LineHeightMultiplier, v => _draft.LineHeightMultiplier = v, "0.00");
        Radios(p, "Położenie tekstu", "LookPosition", [("top", "Góra"), ("center", "Środek"), ("bottom", "Dół")],
            () => _draft.TextPosition, v => _draft.TextPosition = v);

        Label(p, "Marginesy");
        Slide(p, "Góra", "LookMarginTop", 0, 200, 5, () => _draft.TextMarginTop, v => _draft.TextMarginTop = v, "0");
        Slide(p, "Dół", "LookMarginBottom", 0, 200, 5, () => _draft.TextMarginBottom, v => _draft.TextMarginBottom = v, "0");
        Slide(p, "Lewo", "LookMarginLeft", 0, 300, 5, () => _draft.TextMarginLeft, v => _draft.TextMarginLeft = v, "0");
        Slide(p, "Prawo", "LookMarginRight", 0, 300, 5, () => _draft.TextMarginRight, v => _draft.TextMarginRight = v, "0");
    }

    private void BuildColorColumn()
    {
        var p = ColorColumn;
        Title(p, "KOLORY");
        Color(p, "Kolor tekstu", "LookTextColor", TextColors, () => _draft.TextColor, v => _draft.TextColor = v);
        Check(p, "Włącz cień tekstu", "LookShadow", () => _draft.ShadowEnabled, v => _draft.ShadowEnabled = v);
        var shadow = new StackPanel();
        p.Children.Add(shadow);
        Slide(shadow, "Głębokość cienia", "LookShadowDepth", 0, 15, 1, () => _draft.ShadowDepth, v => _draft.ShadowDepth = v, "0");
        Slide(shadow, "Krycie cienia", "LookShadowOpacity", 0, 1, 0.05, () => _draft.ShadowOpacity, v => _draft.ShadowOpacity = v, "0%");
        _show.Add(() => shadow.IsEnabled = _draft.ShadowEnabled);
        Separator(p);

        Color(p, "Kolor tła", "LookBgColor", BackColors, () => _draft.BackgroundColor, v => _draft.BackgroundColor = v);
        Check(p, "Gradient tła", "LookGradient", () => _draft.GradientEnabled, v => _draft.GradientEnabled = v);
        var gradient = new StackPanel();
        p.Children.Add(gradient);
        Color(gradient, "Kolor 1", "LookGradient1", BackColors, () => _draft.GradientColor1, v => _draft.GradientColor1 = v);
        Color(gradient, "Kolor 2", "LookGradient2", BackColors, () => _draft.GradientColor2, v => _draft.GradientColor2 = v);
        Radios(gradient, "Rodzaj gradientu", "LookGradientType", [("linear", "Liniowy"), ("radial", "Radialny")],
            () => _draft.GradientType, v => _draft.GradientType = v);
        var angle = new StackPanel();
        gradient.Children.Add(angle);
        Slide(angle, "Kąt (°)", "LookAngle", 0, 360, 5, () => _draft.GradientAngle, v => _draft.GradientAngle = v, "0");
        _show.Add(() => { gradient.IsVisible = _draft.GradientEnabled; angle.IsVisible = _draft.GradientType == "linear"; });

        // Ścieżka tła bezwzględna jak w Windows (bg_image czytane dosłownie), wygaszonego ekranu względna
        Picture(p, "Obraz tła", "LookBgImage", () => _draft.BackgroundImagePath,
            stored => _draft.BackgroundImagePath = stored == null ? null : ImageStorage.Resolve(stored));
        Slide(p, "Krycie obrazu", "LookBgOpacity", 0, 1, 0.05,
            () => _draft.BackgroundImageOpacity, v => _draft.BackgroundImageOpacity = v, "0%");
        Separator(p);

        Title(p, "Wygaszony ekran");
        Hint(p, "Własny kolor lub obrazek (np. logo parafii) zamiast czarnego ekranu podczas wygaszenia.");
        Color(p, "Kolor", "LookBlankColor", BackColors, () => _draft.BlankColor, v => _draft.BlankColor = v);
        Picture(p, "Obrazek", "LookBlankImage", () => _draft.BlankImagePath, stored => _draft.BlankImagePath = stored);
        p.Children.Add(new Border
        {
            Width = 240, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8),
            Child = new Viewbox { Child = _blankPreview },
        });
    }

    private void BuildTheme(Panel p)
    {
        Label(p, "Motyw interfejsu");
        var box = new ComboBox
        {
            ItemsSource = new Choice[] { new("obsidian", "Obsidian i mosiądz"), new("monochrome", "Monochrome Pro"), new("sage", "Szałwia") },
        };
        box.Classes.Add("DarkCombo");
        Id(box, "LookTheme");
        var restart = Button("Uruchom ponownie teraz", "LookRestart", () => _w.Ask(
            "Uruchomić Cantio ponownie?" + (Dirty ? "\n\nNiezapisane zmiany wyglądu przepadną." : ""),
            () => { _c.Restart(); return Task.CompletedTask; }));
        restart.Margin = new Thickness(0, 8, 0, 0);
        void Select(string? theme)
        {
            var items = (Choice[])box.ItemsSource!;
            box.SelectedItem = items.FirstOrDefault(c => c.Value == theme) ?? items[0];
            restart.IsVisible = Program.ResolveTheme(theme) != Program.UiTheme;
        }
        _showTheme = () => Select(_db.GetSettingSync("ui_theme"));   // przy wczytaniu, nie przy każdym ruchu suwaka
        box.SelectionChanged += (_, _) =>
        {
            if (_syncing || box.SelectedItem is not Choice c || c.Value == _db.GetSettingSync("ui_theme")) return;
            _w.Run(async () =>
            {
                await _db.SaveSettingAsync("ui_theme", c.Value);
                Select(c.Value);
                Say("Motyw zadziała po ponownym uruchomieniu.");
            });
        };
        p.Children.Add(box);
        p.Children.Add(restart);
        Separator(p);
    }

    // ─── tagi ─────────────────────────────────────────────────────────────────────────────────────────────

    private void ShowTags()
    {
        Tags.Children.Clear();
        foreach (var tag in _draft.TextTags)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            var name = new TextBox { Text = tag.Name, Width = 100, MaxLength = 30 };
            name.Classes.Add("DarkTextBox");
            Id(name, "LookTagName");
            name.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) tag.Name = name.Text ?? ""; };
            row.Children.Add(name);

            var colors = new StackPanel { IsVisible = false };
            var swatch = Button("", "LookTagColor", () => colors.IsVisible = !colors.IsVisible);
            void Paint() => swatch.Background = Brush(tag.Color);
            Paint();
            var colorShow = ColorField(colors, "LookTagColorValue", TextColors, () => tag.Color, v => { tag.Color = v; Paint(); });
            colorShow();
            row.Children.Add(swatch);

            Toggle(row, "B", "Pogrubienie", tag.Bold, v => tag.Bold = v);
            Toggle(row, "I", "Kursywa", tag.Italic, v => tag.Italic = v);
            Toggle(row, "U", "Podkreślenie", tag.Underline, v => tag.Underline = v);
            Toggle(row, "P", "Tylko podgląd", tag.PreviewOnly, v => tag.PreviewOnly = v);
            var remove = Button("✕", "LookTagRemove", () => { _draft.TextTags.Remove(tag); ShowTags(); });
            remove.Padding = default;
            row.Children.Add(remove);
            Tags.Children.Add(row);
            Tags.Children.Add(colors);
        }
    }

    private static void Toggle(Panel row, string text, string tip, bool value, Action<bool> set)
    {
        var button = new ToggleButton { Content = text, IsChecked = value };
        button.Classes.Add("PinBtn");
        ToolTip.SetTip(button, tip);
        Id(button, $"LookTag{text}");
        button.IsCheckedChanged += (_, _) => set(button.IsChecked == true);
        row.Children.Add(button);
    }

    // ─── pola ─────────────────────────────────────────────────────────────────────────────────────────────

    private static void Id(Control c, string id) => AutomationProperties.SetAutomationId(c, id);

    private static TextBlock Text(Panel p, string text, string style)
    {
        var block = new TextBlock { Text = text };
        block.Classes.Add(style);
        p.Children.Add(block);
        return block;
    }

    private static void Title(Panel p, string text) => Text(p, text, "title");
    private static TextBlock Label(Panel p, string text) => Text(p, text, "label");
    private static void Hint(Panel p, string text) => Text(p, text, "hint");

    private static void Separator(Panel p)
    {
        var line = new Border();
        line.Classes.Add("sep");
        p.Children.Add(line);
    }

    private static Button Button(string text, string id, Action click)
    {
        var button = new Button { Content = text };
        button.Classes.Add("OutlineBtn");
        Id(button, id);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>Zwraca podpis, żeby dało się go zmieniać.</summary>
    private TextBlock Slide(Panel p, string text, string id, double min, double max, double tick,
        Func<double> get, Action<double> set, string format, bool refrain = false)
    {
        var label = Label(p, text);
        var slider = new Slider { TickFrequency = tick, IsSnapToTickEnabled = true, SmallChange = tick, LargeChange = tick };
        Id(slider, id);
        var value = new TextBlock { Width = 56, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        Id(value, id + "Value");
        DockPanel.SetDock(value, Dock.Right);
        p.Children.Add(new DockPanel { Children = { value, slider } });
        _show.Add(() =>
        {
            var v = get();
            // wartość z bazy spoza zakresu suwaka (Pilot, Windows) nie może zostać po cichu przycięta
            slider.Minimum = Math.Min(min, v);
            slider.Maximum = Math.Max(max, v);
            slider.Value = v;
            value.Text = v.ToString(format, CultureInfo.GetCultureInfo("pl-PL"));
        });
        slider.ValueChanged += (_, _) => Edit(() => set(Math.Round(slider.Value, 2)), refrain);
        return label;
    }

    private void Combo(Panel p, string text, string id, Func<List<Choice>> items, Func<string> get, Action<string> set)
    {
        Label(p, text);
        var box = new ComboBox();
        box.Classes.Add("DarkCombo");
        Id(box, id);
        p.Children.Add(box);
        _show.Add(() =>
        {
            var list = items();
            if (box.ItemsSource is not List<Choice> old || !old.SequenceEqual(list)) box.ItemsSource = old = list;
            box.SelectedItem = old.FirstOrDefault(c => c.Value == get());
        });
        box.SelectionChanged += (_, _) => { if (box.SelectedItem is Choice c) Edit(() => set(c.Value)); };
    }

    private void Check(Panel p, string text, string id, Func<bool> get, Action<bool> set)
    {
        var box = new CheckBox { Content = new TextBlock { Text = text }, Margin = new Thickness(0, 8, 0, 0) };
        Id(box, id);
        p.Children.Add(box);
        _show.Add(() => box.IsChecked = get());
        box.IsCheckedChanged += (_, _) => Edit(() => set(box.IsChecked == true));
    }

    private void Radios(Panel p, string text, string id, (string Value, string Text)[] options, Func<string> get, Action<string> set)
    {
        Label(p, text);
        var row = new WrapPanel();
        p.Children.Add(row);
        foreach (var (value, label) in options)
        {
            var radio = new RadioButton { Content = label, GroupName = id, Margin = new Thickness(0, 0, 20, 0) };
            Id(radio, id + value);
            row.Children.Add(radio);
            _show.Add(() => radio.IsChecked = get() == value);
            radio.IsCheckedChanged += (_, _) => { if (radio.IsChecked == true) Edit(() => set(value)); };
        }
    }

    private void Color(Panel p, string text, string id, string[] swatches, Func<string> get, Action<string> set)
    {
        Label(p, text);
        _show.Add(ColorField(p, id, swatches, get, v => Edit(() => set(v))));
    }

    private static IBrush Brush(string hex) => Avalonia.Media.Color.TryParse(hex, out var c) ? new SolidColorBrush(c) : Brushes.Transparent;

    /// <summary>Próbki + pole hex (wygodne bez klawiatury); zwraca przepisanie wartości do kontrolek.</summary>
    private static Action ColorField(Panel p, string id, string[] swatches, Func<string> get, Action<string> set)
    {
        var box = new TextBox { Width = 110, MaxLength = 9 };
        box.Classes.Add("DarkTextBox");
        Id(box, id);
        var current = new Border { Width = 44, Height = 44, BorderThickness = new Thickness(2), BorderBrush = Brushes.Gray };
        void Show()
        {
            box.Text = get();
            current.Background = Brush(get());
        }
        var row = new WrapPanel();
        foreach (var hex in swatches)
        {
            var swatch = Button("", $"{id}_{hex.TrimStart('#')}", () => { set(hex); Show(); });
            swatch.Background = Brush(hex);
            swatch.Width = swatch.Height = 44;
            swatch.Padding = default;
            swatch.Margin = new Thickness(0, 0, 4, 4);
            ToolTip.SetTip(swatch, hex);
            row.Children.Add(swatch);
        }
        p.Children.Add(row);
        p.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { current, box } });
        box.PropertyChanged += (_, e) =>
        {
            var hex = (box.Text ?? "").Trim();
            if (e.Property != TextBox.TextProperty || hex == get() || !PilotDisplaySettings.IsHexColor(hex)) return;
            set(hex);
            current.Background = Brush(hex);
        };
        box.LostFocus += (_, _) => Show();   // niepełny albo błędny wpis wraca do wartości szkicu
        return Show;
    }

    private void Picture(Panel p, string text, string id, Func<string?> get, Action<string?> set)
    {
        Label(p, text);
        var name = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        Id(name, id + "Name");
        var browse = Button("PRZEGLĄDAJ", id + "Browse", () => _w.Run(async () =>
        {
            var path = await _w.PickImage(text, ImageExtensions);
            if (path == null) return;
            Say("Kopiuję obraz…");
            Lock(true);   // ZAPISZ w trakcie kopiowania zapisałby wygląd bez tego obrazka
            string? stored, error;
            try { (stored, error) = await Task.Run(() => AppearanceRules.ImportImage(path)); }
            finally { Lock(false); }
            // błąd w samej zakładce: okno otwarte po długiej pracy w tle skasowałoby czekający komunikat aktualizatora
            if (error != null) { Say(error, true); return; }
            Say("");
            Edit(() => set(stored));
        }));
        var clear = Button("✕", id + "Clear", () => Edit(() => set(null)));
        p.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { browse, clear } });
        p.Children.Add(name);
        _show.Add(() => name.Text = get() is { } path ? Path.GetFileName(ImageStorage.Resolve(path)) : "Brak obrazu");
    }
}
