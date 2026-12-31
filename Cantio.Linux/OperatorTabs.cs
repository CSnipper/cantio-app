using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Cantio.Linux;

internal enum OperatorTab { Show, Settings, Appearance, About, Support }

/// <summary>Zakładki okna operatora. WYŚWIETLANIE to <c>Body</c> z XAML; reszta powstaje przy pierwszym otwarciu.
/// Zmiana zakładki nie dotyka sesji projekcji; klawisze obsługuje tylko <c>HandleKey</c>.</summary>
internal sealed partial class OperatorWindow
{
    private OperatorTab _tab = OperatorTab.Show;
    private readonly Dictionary<OperatorTab, Control> _tabs = [];

    /// <summary>Jedna pozycja na zakładkę. Brak wpisu = przycisk zostaje wyszarzony „Wkrótce”.</summary>
    private Dictionary<OperatorTab, Func<Control>> TabFactories => new()
    {
        [OperatorTab.Settings] = () => new SettingsTab(_settings!, _db!, _s!,
            new SettingsWindow(Run, Say, (text, yes) => ShowDialog(text, yes, yesPrimary: false), AskScreen, RefreshLitDay, _devices!,
                PickFileAsync, ReloadLibraryAsync, BeginUsbWrite)),
        [OperatorTab.Appearance] = () => new AppearanceTab(_settings!, _db!, _s!,
            new AppearanceWindow(Run, (text, yes) => ShowDialog(text, yes, yesPrimary: false), (title, ext) => PickFileAsync(title, ext))),
        [OperatorTab.About] = () => new AboutTab(),
        [OperatorTab.Support] = () => new SupportTab(),
    };

    private Button TabButton(OperatorTab tab) => tab switch
    {
        OperatorTab.Settings => TabSettings, OperatorTab.Appearance => TabAppearance,
        OperatorTab.About => TabAbout, OperatorTab.Support => TabSupport, _ => TabShow,
    };

    private void WireTabs()
    {
        foreach (var tab in Enum.GetValues<OperatorTab>()) TabButton(tab).Click += (_, _) => SelectTab(tab);
        // Kontrolki zakładek nie biorą fokusu, więc klik obok pola tekstowego musi go zabrać sam (LostFocus = zapis pola).
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (TabTextBox() is { } box && !(e.Source is Visual v && (v == box || box.IsVisualAncestorOf(v)))) RootGrid.Focus();
        }, RoutingStrategies.Tunnel);
    }

    /// <summary>Pole tekstowe zakładki, w którym operator właśnie pisze.</summary>
    private TextBox? TabTextBox() =>
        FocusManager?.GetFocusedElement() is TextBox box && _tabs.Values.Any(t => t.IsVisualAncestorOf(box)) ? box : null;

    /// <summary>Oddaje fokus z pola zakładki (to je zapisuje) i zwraca trwający zapis.</summary>
    private Task SaveTabText()
    {
        if (TabTextBox() != null) RootGrid.Focus();
        return (_tabs.GetValueOrDefault(OperatorTab.Settings) as SettingsTab)?.TextSave ?? Task.CompletedTask;
    }

    /// <summary>Po podłączeniu sesji i bazy (fabryki mogą z nich korzystać).</summary>
    private void EnableTabs()
    {
        foreach (var tab in TabFactories.Keys)
        {
            TabButton(tab).IsEnabled = true;
            ToolTip.SetTip(TabButton(tab), null);
        }
    }

    /// <summary>Startup po każdej zmianie PIN-u, portu, sieci i połączeń.</summary>
    public void PilotChanged() => (_tabs.GetValueOrDefault(OperatorTab.Settings) as SettingsTab)?.ShowPilot();

    private void SetTabActive(OperatorTab tab, bool active)
    {
        TabButton(tab).Classes.Set("TabBtn", !active);
        TabButton(tab).Classes.Set("TabBtnActive", active);
    }

    private void SelectTab(OperatorTab tab)
    {
        CloseOverlay();
        RootGrid.Focus();   // pole tekstowe opuszczanej zakładki nie może dalej brać klawiszy
        if (tab == _tab) return;
        if (tab != OperatorTab.Show && !_tabs.ContainsKey(tab))
        {
            var content = TabFactories[tab]();
            content.Classes.Add("OpTab");   // styl: kontrolki zakładki bez fokusu
            Grid.SetRow(content, 1);
            RootGrid.Children.Insert(RootGrid.Children.IndexOf(Overlay), content);   // nakładki zostają na wierzchu
            _tabs[tab] = content;
        }
        SetTabActive(_tab, false);
        _tab = tab;
        SetTabActive(tab, true);
        Body.IsVisible = tab == OperatorTab.Show;
        foreach (var (key, content) in _tabs) content.IsVisible = key == tab;
    }
}
