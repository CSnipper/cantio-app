using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Cantio.Services;

namespace Cantio.Linux;

/// <summary>Czego zakładka USTAWIENIA potrzebuje od <see cref="Startup"/>.</summary>
internal sealed record SettingsContext(PilotAdminCommands Admin, DevicesHost DeviceHost, Func<PilotPanelInfo> Pilot, Action Restart);

/// <summary>Czego zakładka potrzebuje od okna operatora (komunikaty, pytania, łapanie wyjątków).</summary>
internal sealed record SettingsWindow(
    Action<Func<Task>> Run, Action<string, bool> Say, Action<string, Func<Task>> Ask,
    Action<Func<Task>, Func<Task>, Func<bool>> AskScreen, Action RefreshLitDay, DeviceActions Devices,
    Func<string, IReadOnlyCollection<string>, bool, Task<string?>> PickFile, Func<Task> ReloadLibrary, Func<Action?> BeginUsbWrite);

/// <summary>
/// Zapisuje od razu, tymi samymi drogami co Pilot (plan 5c D1a). Wartości czyta z <c>system_settings_data</c>;
/// wczytywanie idzie pod flagą <c>_syncing</c> i nic nie zapisuje. Wszystko na wątku UI.
/// </summary>
internal sealed partial class SettingsTab : UserControl
{
    private sealed record Choice(int Id, string Text) { public override string ToString() => Text; }

    private const string NoDiocese = "— kalendarz ogólny —";

    private readonly SettingsContext _c;
    private readonly DatabaseService _db;
    private readonly ProjectionSession _session;
    private readonly SettingsWindow _w;
    private readonly DevicesPanel _devicesPanel;
    private readonly NetworkPanel _network;
    private readonly MaintenancePanel _maintenance;
    private bool _syncing;
    private string _loop = "", _parish = "";   // ostatnio wczytane: pole w edycji ich nie traci
    private int _screen;
    private string? _address;                  // adres, którego dotyczy kod QR
    private string _shownAddresses = "", _qrText = "";

    public SettingsTab(SettingsContext context, DatabaseService db, ProjectionSession session, SettingsWindow window)
    {
        InitializeComponent();
        _c = context; _db = db; _session = session; _w = window;
        NetworkHost.Content = _network = new NetworkPanel(window);
        Devices.Content = _devicesPanel = new DevicesPanel(window.Devices, window);
        Maintenance.Content = _maintenance = new MaintenancePanel(context.Admin, db, window);

        LoadLast.IsCheckedChanged += (_, _) => Save(() => SystemAsync(PilotSystemSettings.KeyLoadLastSetlist, LoadLast.IsChecked == true));
        ServerMode.IsCheckedChanged += (_, _) => Save(ServerModeChangedAsync);
        LectNew.IsCheckedChanged += (_, _) => Save(() => SystemAsync(PilotSystemSettings.KeyLectionary, LectNew.IsChecked == true ? "N" : "S"));
        Diocese.SelectionChanged += (_, _) => Save(() =>
            SystemAsync(PilotSystemSettings.KeyDiocese, Diocese.SelectedItem is string d && d != NoDiocese ? d : ""));
        PsalmCategory.SelectionChanged += (_, _) => Save(PsalmCategoryChangedAsync);
        PsalmFull.IsCheckedChanged += (_, _) => Save(PsalmFullChangedAsync);
        LoopBox.LostFocus += (_, _) => Save(() => _textSave = LoopChangedAsync());
        ParishBox.LostFocus += (_, _) => Save(() => _textSave = ParishChangedAsync());
        NewPin.Click += (_, _) => _w.Ask("Ustawić nowy PIN?\nWszystkie telefony trzeba będzie sparować od nowa.", NewPinAsync);

        // Zmiana z telefonu (dowolny wątek) i powrót na zakładkę: wartości od nowa
        _c.Admin.Changed += (_, _) => Dispatcher.UIThread.Post(() => _w.Run(LoadAsync));
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty && IsVisible) { _w.Run(LoadAsync); _w.Run(_network.RefreshAsync); } };
        ShowPilot();
        _w.Run(LoadAsync);
    }

    /// <summary>Ostatnie zapisy pól tekstowych: zamknięcie okna na nie czeka.</summary>
    public Task TextSave => Task.WhenAll(_textSave, _devicesPanel.TextSave);
    private Task _textSave = Task.CompletedTask;

    private void Save(Func<Task> work) { if (!_syncing) _w.Run(work); }

    private async Task LoadAsync()
    {
        var json = await _c.Admin.ApplySystemAsync("""{"type":"get_system_settings"}""");
        if (json == null) { _w.Say("Nie udało się wczytać ustawień (szczegóły w logu).", true); return; }
        await _maintenance.LoadChoicesAsync();   // kategorie i grupy mogły się zmienić
        var categories = await _db.GetCategoriesAsync();
        var display = _db.GetSettings();

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var s = root.GetProperty("settings");
        var screens = root.GetProperty("screens").EnumerateArray().Select(x => new PilotSystemSettings.ScreenInfo(
            x.GetProperty("index").GetInt32(), x.GetProperty("label").GetString() ?? "",
            x.GetProperty("width").GetInt32(), x.GetProperty("height").GetInt32(), x.GetProperty("primary").GetBoolean())).ToList();

        _syncing = true;
        try
        {
            LoadLast.IsChecked = s.GetProperty(PilotSystemSettings.KeyLoadLastSetlist).GetBoolean();
            ServerMode.IsChecked = s.GetProperty(PilotSystemSettings.KeyMode).GetString() == "server";
            RestartHint.IsVisible = root.GetProperty("restartRequired").GetBoolean();
            SetText(LoopBox, s.GetProperty(PilotSystemSettings.KeyLoopInterval).GetInt32().ToString(CultureInfo.InvariantCulture), ref _loop);
            SetText(ParishBox, s.GetProperty(PilotSystemSettings.KeyParishName).GetString() ?? "", ref _parish);
            bool isNew = s.GetProperty(PilotSystemSettings.KeyLectionary).GetString() == "N";
            LectNew.IsChecked = isNew;
            LectOld.IsChecked = !isNew;
            Diocese.ItemsSource ??= new[] { NoDiocese }.Concat(DiocesanCalendarService.Diecezje).ToList();
            var diocese = s.GetProperty(PilotSystemSettings.KeyDiocese).GetString();
            Diocese.SelectedItem = string.IsNullOrEmpty(diocese) ? NoDiocese : diocese;
            var cats = new[] { new Choice(0, "wyłączone") }.Concat(categories.OrderBy(c => c.Number).Select(c => new Choice(c.Id, c.Name))).ToList();
            PsalmCategory.ItemsSource = cats;
            PsalmCategory.SelectedItem = cats.FirstOrDefault(c => c.Id == display.PsalmCategoryId) ?? cats[0];
            PsalmFull.IsChecked = display.PsalmFullText;
            ShowScreens(screens, s.GetProperty(PilotSystemSettings.KeyScreen).GetInt32());
        }
        finally { _syncing = false; }
        _w.RefreshLitDay();   // przycisk „Psalm" i dzień liturgiczny zależą od kategorii i diecezji
    }

    private static void SetText(TextBox box, string value, ref string loaded)
    {
        if (!box.IsFocused || box.Text == loaded) box.Text = value;
        loaded = value;
    }

    private async Task<string?> SystemAsync(string key, object value)
    {
        var ack = await _c.Admin.ApplySystemAsync(SettingsRules.SystemJson(key, value));
        if (SettingsRules.AckTrue(ack)) return ack;
        await RefusedAsync(SettingsRules.Refusal(ack));
        return null;
    }

    /// <summary>Odmowa: komunikat i poprzednie wartości z bazy z powrotem w polach.</summary>
    private Task RefusedAsync(string message)
    {
        Refuse(message);
        return LoadAsync();
    }

    private void Refuse(string message)
    {
        AppLog.Write("Linux", $"Ustawienia: {message}");
        _w.Say(message, true);
    }

    private Task LoopChangedAsync()
    {
        var text = (LoopBox.Text ?? "").Trim();
        if (text == _loop) return Task.CompletedTask;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? SystemAsync(PilotSystemSettings.KeyLoopInterval, seconds)
            : RefusedAsync("Nie zapisano: odstęp pętli to liczba od 3 do 120.");
    }

    private Task ParishChangedAsync() => (ParishBox.Text ?? "") == _parish
        ? Task.CompletedTask : SystemAsync(PilotSystemSettings.KeyParishName, ParishBox.Text ?? "");

    private async Task ServerModeChangedAsync()
    {
        if (ServerMode.IsChecked != true) { await SystemAsync(PilotSystemSettings.KeyMode, "dual"); return; }
        _syncing = true;
        ServerMode.IsChecked = false;   // zaznaczenie wraca dopiero z zapisanym trybem; „Nie" nie ma czego cofać
        _syncing = false;
        _w.Ask("Włączyć tryb serwerowy? Cantio uruchomi się ponownie i to okno zniknie.\n\nPowrót: Pilot → Ustawienia → Serwer → " +
               "Tryb pracy „Okno + projekcja” → uruchom Cantio ponownie.\nBez telefonu: klawisz F2, gdy na ekranie widać PIN.",
            async () => { if (await SystemAsync(PilotSystemSettings.KeyMode, "server") != null) _c.Restart(); });
    }

    private async Task PsalmCategoryChangedAsync()
    {
        if (PsalmCategory.SelectedItem is not Choice c) return;
        var ack = await _c.Admin.ApplyDisplayAsync(SettingsRules.DisplayJson("psalm_category_id", c.Id));
        if (!SettingsRules.AckTrue(ack)) await RefusedAsync(SettingsRules.Refusal(ack));
    }

    private async Task PsalmFullChangedAsync()
    {
        try
        {
            await _db.SaveSettingAsync("psalm_full_text", PsalmFull.IsChecked == true ? "true" : "false");
        }
        catch (Exception ex)
        {
            AppLog.Write("Linux", $"Zapis psalm_full_text: {ex.Message}");
            await RefusedAsync("Nie zapisano zmiany (szczegóły w logu).");
            return;
        }
        await _session.RefreshAsync();
    }

    // ─── ekran ────────────────────────────────────────────────────────────────────────────────────────────

    private void ShowScreens(List<PilotSystemSettings.ScreenInfo> screens, int saved)
    {
        var choice = SettingsRules.Screens(screens, saved);
        _screen = choice.Selected;
        ScreenSentence.Text = choice.Sentence ?? "Wybierz ekran, na którym ma być projekcja.";
        ScreenList.Children.Clear();
        if (choice.Sentence != null) return;
        foreach (var screen in screens)
        {
            var button = new Button
            {
                Content = screen.Primary ? $"{screen.Label} — tu jest okno operatora" : screen.Label,
                IsEnabled = !screen.Primary,
            };
            Avalonia.Automation.AutomationProperties.SetAutomationId(button, $"SetScreen{screen.Index}");
            button.Classes.Add("OutlineBtn");
            button.Classes.Set("active", screen.Index == _screen);
            int index = screen.Index;
            button.Click += (_, _) => _w.Run(() => PickScreenAsync(index));
            ScreenList.Children.Add(button);
        }
    }

    private async Task PickScreenAsync(int index)
    {
        if (index == _screen) return;
        var ack = await SystemAsync(PilotSystemSettings.KeyScreen, index);
        if (ack == null || !SettingsRules.AckTrue(ack, "trial")) return;
        _w.AskScreen(() => TrialAsync(PilotSystemSettings.ConfirmCommand), () => TrialAsync(PilotSystemSettings.RevertCommand),
            () => _c.Admin.ScreenTrialPending);
    }

    private async Task TrialAsync(string command)
    {
        var ack = await _c.Admin.ApplySystemAsync(JsonSerializer.Serialize(new { type = command }));
        if (!SettingsRules.AckTrue(ack)) Refuse(SettingsRules.Refusal(ack));
        await LoadAsync();
    }

    // ─── Pilot ────────────────────────────────────────────────────────────────────────────────────────────

    private async Task NewPinAsync()
    {
        var ack = await _c.Admin.ApplySystemAsync(JsonSerializer.Serialize(new { type = PilotSystemSettings.ForgetDevicesCommand }));
        if (!SettingsRules.AckTrue(ack)) Refuse(SettingsRules.Refusal(ack));
    }

    /// <summary>PIN, adresy, kod QR i liczniki; woła okno po każdej zmianie serwera, sieci i połączeń.</summary>
    public void ShowPilot()
    {
        if (IsVisible) _w.Run(_network.RefreshAsync);
        var info = _c.Pilot();
        PinText.Text = info.Pin;
        Counts.Text = $"Połączone telefony: {info.Connected}   Sparowane: {info.Paired}";
        var addresses = info.Running ? info.Addresses.Where(a => !a.StartsWith("http://localhost:")).ToList() : [];
        NoServer.Text = !info.Running ? "Serwer Pilota nie działa, więc telefony nie mogą się połączyć."
            : addresses.Count == 0 ? "Brak sieci. Podłącz komputer do sieci, a adres i kod QR pojawią się same." : "";
        NoServer.IsVisible = NoServer.Text.Length > 0;
        Connect.IsVisible = addresses.Count > 0;
        if (addresses.Count == 0) return;
        if (_address == null || !addresses.Contains(_address)) _address = addresses[0];

        var key = string.Join("|", addresses);
        if (key != _shownAddresses)
        {
            _shownAddresses = key;
            Addresses.Children.Clear();
            foreach (var address in addresses)
            {
                var text = new TextBlock { Text = address, FontSize = 26, FontWeight = Avalonia.Media.FontWeight.Bold };
                Avalonia.Automation.AutomationProperties.SetAutomationId(text, "PilotAddress");
                if (addresses.Count == 1) { Addresses.Children.Add(text); continue; }
                var radio = new RadioButton { GroupName = "pilotAddress", Content = text, IsChecked = address == _address };
                radio.IsCheckedChanged += (_, _) => { if (radio.IsChecked == true) { _address = address; ShowQr(); } };
                Addresses.Children.Add(radio);
            }
        }
        ShowQr();
    }

    private void ShowQr()
    {
        var url = PairingUrl.Build(_address!, _c.Pilot().Pin, requirePin: true);
        if (url == _qrText) return;
        _qrText = url;
        Qr.Source = QrImage.Create(url);
    }
}
