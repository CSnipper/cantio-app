using Avalonia.Controls;
using Avalonia.Threading;

namespace Cantio.Linux;

/// <summary>Zmiana sieci w oknie operatora; czynności i reguły w <see cref="Network"/>. Wszystko na wątku UI, nmcli w tle.</summary>
internal sealed partial class NetworkPanel : UserControl
{
    private sealed record Choice(WifiNetwork Network, bool Known) { public override string ToString() => Network.Ssid + (Network.Security == WifiSecurity.Open ? " (bez hasła)" : ""); }

    private readonly Network _net = new();
    private readonly SettingsWindow _w;
    private NetworkState? _state;
    private bool _busy, _own;

    public NetworkPanel(SettingsWindow window)
    {
        InitializeComponent();
        _w = window;
        Search.Click += (_, _) =>
        {
            if (_state?.Hotspot == null) Do(SearchAsync);
            else _w.Ask("Poszukać sieci Wi-Fi?\nNa kilkanaście sekund wyłączy to własną sieć Cantio i rozłączy telefony.", () => { Do(SearchAsync); return Task.CompletedTask; });
        };
        Own.Click += (_, _) => ShowOwn();
        Cancel.Click += (_, _) => { HideForm(); Say(""); };
        Ok.Click += (_, _) => Do(_own ? StartOwnAsync : ConnectAsync);
        List.SelectionChanged += (_, _) => ShowPasswordHint();
        Reveal.IsCheckedChanged += (_, _) => PasswordBox.PasswordChar = Reveal.IsChecked == true ? '\0' : '•';
    }

    /// <summary>Stan sieci od nowa; wołane po wejściu na zakładkę i po zmianie adresów.</summary>
    public async Task RefreshAsync()
    {
        if (_busy) return;   // odświeży się po zakończeniu
        var state = await Task.Run(_net.State);
        _state = state;
        Now.Text = Network.Sentence(state);
        Body.IsVisible = state?.HasWifi == true;
        Own.Content = state?.Hotspot == null ? "Włącz własną sieć Cantio…" : "Zmień własną sieć Cantio…";
    }

    private void Do(Func<Task> work)
    {
        if (!_busy) _w.Run(() => BusyAsync(work));
    }

    private async Task BusyAsync(Func<Task> work)
    {
        _busy = true;
        Body.IsEnabled = false;
        try { await work(); }
        finally
        {
            _busy = false;
            Body.IsEnabled = true;
        }
        await RefreshAsync();
    }

    private async Task SearchAsync()
    {
        HideForm();
        Say("Szukam sieci…");
        var (found, problem) = await Task.Run(() =>
        {
            var scan = _net.Scan();
            return (scan.Found.Select(n => new Choice(n, _net.Knows(n.Ssid))).ToList(), scan.Problem);
        });
        Say(problem ?? (found.Count == 0 ? "Nie widzę żadnej sieci Wi-Fi w zasięgu." : ""));
        if (found.Count == 0) return;
        ShowForm(own: false);
        List.ItemsSource = found;
        List.SelectedIndex = 0;
    }

    private void ShowOwn()
    {
        Say("");
        ShowForm(own: true);
        NameBox.Text = _state?.SavedHotspot ?? "Cantio";
        ShowPasswordHint();
    }

    private async Task ConnectAsync()
    {
        if (List.SelectedItem is not Choice choice) return;
        var password = PasswordBox.Text ?? "";
        Say("Łączę… może to potrwać do minuty.");
        Finish(await Task.Run(() => _net.Connect(choice.Network, choice.Network.Security == WifiSecurity.Open ? "" : password)),
            $"Połączono z siecią „{choice.Network.Ssid}”.");
    }

    private async Task StartOwnAsync()
    {
        string name = NameBox.Text ?? "", password = PasswordBox.Text ?? "";
        Say("Włączam własną sieć… może to potrwać do minuty.");
        Finish(await Task.Run(() => _net.StartHotspot(name, password)), $"Działa własna sieć „{name}”. Połącz z nią telefon.");
    }

    private void Finish(string? problem, string success)
    {
        if (problem == null) HideForm();
        Say(problem ?? success + " Adres i kod dla telefonu są wyżej; Pilot może poprosić o PIN.");
    }

    private void ShowForm(bool own)
    {
        _own = own;
        ListPanel.IsVisible = !own;
        NamePanel.IsVisible = own;
        PasswordPanel.IsVisible = true;
        PasswordBox.Text = "";
        Reveal.IsChecked = own;   // własne hasło trzeba przepisać do telefonu
        Ok.Content = own ? "Włącz" : "Połącz";
        Form.IsVisible = true;
        Dispatcher.UIThread.Post(() => Form.BringIntoView(), DispatcherPriority.Background);   // na niskim ekranie „Połącz” byłoby pod krawędzią
    }

    private void HideForm()
    {
        Form.IsVisible = false;
        PasswordBox.Text = "";
    }

    private void ShowPasswordHint()
    {
        PasswordBox.Text = "";   // hasło jednej sieci nie może pojechać do innej
        var choice = _own ? null : List.SelectedItem as Choice;
        PasswordPanel.IsVisible = choice?.Network.Security != WifiSecurity.Open;
        PasswordHint.Text = _own
            ? (_state?.SavedHotspot != null ? "Zostaw puste, żeby hasło się nie zmieniło." : "Wymyśl hasło: od 8 znaków, bez polskich liter.")
            : choice?.Known == true ? "Ta sieć jest zapamiętana. Zostaw puste, żeby użyć zapisanego hasła." : "";
        PasswordHint.IsVisible = PasswordHint.Text.Length > 0;
    }

    private void Say(string text)
    {
        Status.Text = text;
        Status.IsVisible = text.Length > 0;
    }
}
