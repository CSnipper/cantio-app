using Avalonia.Controls;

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
