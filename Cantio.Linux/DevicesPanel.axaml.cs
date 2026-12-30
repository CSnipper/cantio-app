using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Cantio.Services;
using Cantio.Services.Devices;

namespace Cantio.Linux;

/// <summary>Lista i dodawanie urządzeń; wszystkie operacje robi <see cref="DeviceActions"/>. Wszystko na wątku UI.</summary>
internal sealed partial class DevicesPanel : UserControl
{
    private sealed record Choice(string Kind) { public override string ToString() => DeviceActions.KindName(Kind); }

    /// <summary>Pole zapisywane po wyjściu z niego. <c>Saved</c> = ostatnio wczytana wartość: pole w edycji jej nie traci.</summary>
    private sealed record Field(TextBox Box)
    {
        public string Saved = "";

        public void Load(string value)
        {
            if (!Box.IsFocused || Box.Text == Saved) Box.Text = value;
            Saved = value;
        }
    }

    private sealed record Row(Control Root, Field Name, TextBlock State, Field Label, List<Button> Buttons);

    private readonly DeviceActions _actions;
    private readonly SettingsWindow _w;
    private readonly Dictionary<string, Row> _rows = [];

    public DevicesPanel(DeviceActions actions, SettingsWindow window)
    {
        InitializeComponent();
        _actions = actions; _w = window;

        Kind.ItemsSource = new[] { "samsung", "pjlink", "sony", "wol" }.Select(k => new Choice(k)).ToList();
        Kind.SelectionChanged += (_, _) => ShowForm();
        Kind.SelectedIndex = 0;

        AllOn.Click += (_, _) => _w.Run(() => _actions.PowerAllAsync(true));
        AllOff.Click += (_, _) => _w.Run(() => _actions.PowerAllAsync(false));
        Refresh.Click += (_, _) => _w.Run(() => BusyAsync(Refresh, "Sprawdzam…", async () => { await _actions.RefreshAsync(); return null; }));
        Discover.Click += (_, _) => _w.Run(() => BusyAsync(Discover, "Szukam…", DiscoverAsync));
        Test.Click += (_, _) => _w.Run(() => BusyAsync(Test, "Łączę…", () => _actions.TestNewAsync(Form())));
        Add.Click += (_, _) => _w.Run(AddAsync);

        _actions.Host.DevicesChanged += () => Dispatcher.UIThread.Post(Show);   // dowolny wątek
        _actions.BusyChanged += Show;
        Show();
    }

    /// <summary>Zapisy nazw i oznaczeń: zamknięcie okna na nie czeka.</summary>
    public Task TextSave { get; private set; } = Task.CompletedTask;

    private string SelectedKind => (Kind.SelectedItem as Choice)?.Kind ?? "samsung";

    private DeviceForm Form() => new(SelectedKind, IpBox.Text ?? "", PortBox.Text ?? "", SecretBox.Text ?? "",
        MacBox.Text ?? "", NameBox.Text ?? "", LabelBox.Text ?? "");

    private void ShowForm()
    {
        var kind = SelectedKind;
        SamsungPanel.IsVisible = kind == "samsung";
        SonyHint.IsVisible = kind == "sony";
        NamePanel.IsVisible = kind != "samsung";   // Samsung dostaje nazwę od telewizora
        IpPanel.IsVisible = kind != "wol";
        IpLabel.Text = kind == "samsung" ? "albo podaj adres IP ręcznie" : "Adres IP";
        PortPanel.IsVisible = kind == "pjlink";
        SecretPanel.IsVisible = kind is "pjlink" or "sony";
        SecretLabel.Text = kind == "sony" ? "Klucz PSK" : "Hasło";
        SecretBox.Text = "";   // hasło PJLink nie może pojechać jako PSK Sony
        MacPanel.IsVisible = kind is "sony" or "wol";
        MacLabel.Text = kind == "sony" ? "MAC (opcjonalnie, do wybudzania)" : "Adres MAC";
        Test.IsVisible = kind is "pjlink" or "sony";
        Add.Content = kind == "samsung" ? "Połącz i sparuj" : "Dodaj urządzenie";
        Status.Text = "";
    }

    /// <summary>Przycisk nieaktywny i napis postępu na czas operacji; wynik (albo pustka) w tym samym miejscu.</summary>
    private async Task BusyAsync(Button button, string progress, Func<Task<string?>> work)
    {
        button.IsEnabled = false;
        Status.Text = progress;
        string? result = null;
        try { result = await work(); }
        finally { button.IsEnabled = true; Status.Text = result ?? ""; }
    }

    private async Task<string?> DiscoverAsync()
    {
        Found.Children.Clear();
        if (await _actions.DiscoverAsync() is not { } found) return null;
        foreach (var (id, name, ip) in found)
        {
            var pair = Button($"Sparuj i dodaj: {name} ({ip})", "DevPairFound");
            pair.Click += (_, _) => _w.Run(() => BusyAsync(pair, "Potwierdź połączenie na ekranie telewizora…", async () =>
            {
                if (await _actions.PairAsync(id, ip)) Found.Children.Remove(pair);
                return null;
            }));
            Found.Children.Add(pair);
        }
        return found.Count == 0 ? "Nie znaleziono telewizorów" : $"Znaleziono {found.Count}";
    }

    private Task AddAsync() => BusyAsync(Add, SelectedKind == "samsung" ? "Potwierdź połączenie na ekranie telewizora…" : "Dodaję…", async () =>
    {
        var added = SelectedKind == "samsung" ? await _actions.PairAsync(null, IpBox.Text ?? "") : await _actions.AddAsync(Form());
        if (!added) return null;
        NameBox.Text = LabelBox.Text = IpBox.Text = SecretBox.Text = MacBox.Text = "";
        PortBox.Text = "4352";
        return "Dodano urządzenie.";
    });

    // ─── lista ────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Wiersze zostają te same, dopóki urządzenie jest na liście: odpytywanie i zmiany z telefonu nie zabierają fokusu z pola.</summary>
    private void Show()
    {
        var list = _actions.Host.SnapshotForRemote();
        Bulk.IsVisible = list.Count > 0;
        Bulk.IsEnabled = _actions.Busy.Count == 0;
        foreach (var id in _rows.Keys.Except(list.Select(e => e.Device.Id)).ToList())
            if (_rows.Remove(id, out var gone)) Rows.Children.Remove(gone.Root);
        foreach (var entry in list)   // DevicesHost dopisuje nowe na końcu i nie zmienia kolejności
            if (!_rows.ContainsKey(entry.Device.Id)) Rows.Children.Add((_rows[entry.Device.Id] = NewRow(entry)).Root);
        foreach (var entry in list)
        {
            var row = _rows[entry.Device.Id];
            bool busy = _actions.Busy.Contains(entry.Device.Id);
            row.Name.Load(entry.Device.Name);
            // Wake-on-LAN nie zgłasza stanu
            row.State.Text = DeviceActions.KindName(entry.Device.Type)
                + (entry.Device.Type == "wol" ? "" : " · " + (busy ? "czekam…" : DeviceActions.StateText(entry.State)));
            row.State.Classes.Set("on", entry.State == DevicePowerState.On);
            row.State.Classes.Set("unknown", entry.State == DevicePowerState.Unknown && entry.Device.Type != "wol");
            row.Label.Load(entry.Device.Label);
            foreach (var button in row.Buttons) button.IsEnabled = !busy;
        }
    }

    private static Button Button(string text, string automationId)
    {
        var button = new Button { Content = text };
        button.Classes.Add("OutlineBtn");
        AutomationProperties.SetAutomationId(button, automationId);
        return button;
    }

    private Row NewRow(PilotDevices.DeviceEntry entry)
    {
        var id = entry.Device.Id;
        var name = new TextBox { MaxLength = 60, Margin = new(0, 0, 8, 0) };
        name.Classes.Add("DarkTextBox");
        AutomationProperties.SetAutomationId(name, "DevRowName");
        var state = new TextBlock { FontSize = 13 };
        state.Classes.Add("state");
        AutomationProperties.SetAutomationId(state, "DevRowState");
        var label = new TextBox { MaxLength = PilotDevices.MaxLabelLength, Width = 76, VerticalAlignment = VerticalAlignment.Top, PlaceholderText = "ozn." };
        label.Classes.Add("DarkTextBox");
        AutomationProperties.SetAutomationId(label, "DevRowLabel");

        var buttons = new List<Button>();
        var actions = new WrapPanel();
        void Act(string text, string automationId, Func<Task> work)
        {
            var button = Button(text, automationId);
            button.Click += (_, _) => _w.Run(work);
            buttons.Add(button);
            actions.Children.Add(button);
        }
        Act("Włącz", "DevRowOn", () => _actions.PowerAsync(id, true));
        Act("Wyłącz", "DevRowOff", () => _actions.PowerAsync(id, false));
        if (entry.Device.Type != "wol")
            Act("Testuj", "DevRowTest", async () =>
            {
                if (await _actions.TestAsync(id)) Status.Text = $"{entry.Device.Name}: odpowiada.";
            });
        Act("Usuń", "DevRowRemove", () =>
        {
            _w.Ask($"Usunąć urządzenie „{entry.Device.Name}”?", async () => { await _actions.RemoveAsync(id); });
            return Task.CompletedTask;
        });

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { name, state } };
        Grid.SetColumn(label, 1);
        head.Children.Add(texts);
        head.Children.Add(label);
        var root = new Border { BorderThickness = new(1), Padding = new(10, 8), Child = new StackPanel { Children = { head, actions } } };
        root.Classes.Add("device");

        var row = new Row(root, new Field(name), state, new Field(label), buttons);
        name.LostFocus += (_, _) => Save(id, row.Name, _actions.SetNameAsync);
        label.LostFocus += (_, _) => Save(id, row.Label, _actions.RenameAsync);
        return row;
    }

    private void Save(string id, Field field, Func<string, string, Task<bool>> write) =>
        _w.Run(() =>
        {
            var pending = TextSave.IsCompleted ? Task.CompletedTask : TextSave;   // dawny nieudany zapis nie psuje następnych
            return TextSave = Task.WhenAll(pending, SaveAsync(id, field, write));
        });

    private async Task SaveAsync(string id, Field field, Func<string, string, Task<bool>> write)
    {
        var text = (field.Box.Text ?? "").Trim();
        // Urządzenie usunięte, gdy w polu był fokus: nie ma czego zapisywać ani o czym mówić
        if (text == field.Saved || !_actions.Host.SnapshotForRemote().Any(e => e.Device.Id == id)) return;
        if (!await write(id, text)) field.Box.Text = field.Saved;
        else Show();   // pusta nazwa = bez zmian, więc nic nie rozgłosi, a pole ma pokazać dotychczasową
    }
}
