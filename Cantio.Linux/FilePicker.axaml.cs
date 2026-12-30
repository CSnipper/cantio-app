using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Cantio.Helpers;
using Cantio.Services;

namespace Cantio.Linux;

internal sealed record FileRow(PickEntry Entry, bool CanPick)
{
    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");

    public string Name => PickList.Display(Entry.Name);
    public string Size => Entry.IsFolder ? "folder"
        : Entry.Size < 1024 ? $"{Entry.Size} B"
        : Entry.Size < 1024 * 1024 ? string.Create(Polish, $"{Entry.Size / 1024.0:0} kB")
        : string.Create(Polish, $"{Entry.Size / (1024.0 * 1024):0.0} MB");
    public string Date => Entry.Modified.ToString("dd.MM.yyyy HH:mm", Polish);
}

/// <summary>
/// Lista wyboru pliku pod dotyk: pendrive'y, Pobrane i folder wymiany. Reguły w <see cref="PickList"/>, nośniki w
/// <see cref="UsbDrives"/>; dysk czytany poza wątkiem UI. Nakładką (otwarcie, Esc, zamknięcie) zarządza okno operatora.
/// </summary>
internal sealed partial class FilePicker : UserControl
{
    private sealed record Place(string Name, string Root, bool Usb);

    private const string Removed = "Pendrive wyjęty albo nieczytelny. Włóż go i dotknij „Odśwież”.";

    private TaskCompletionSource<string?>? _result;
    private Action _close = () => { };
    private IReadOnlyCollection<string> _extensions = [];
    private bool _folderMode;
    private Place? _place;
    private string _relative = "";
    private int _scan, _listing;   // wynik z tła z innym numerem jest spóźniony i przepada

    public FilePicker()
    {
        InitializeComponent();
        UpButton.Click += (_, _) => { _relative = Path.GetDirectoryName(_relative) ?? ""; Run(ShowFolderAsync); };
        RefreshButton.Click += (_, _) => Run(ScanAsync);
        ChooseButton.Click += (_, _) => Run(() => PickAsync(_relative, folder: true));
        CancelButton.Click += (_, _) => _close();
    }

    public Task<string?> OpenAsync(string title, IReadOnlyCollection<string> extensions, bool folder, Action close)
    {
        Cancel();
        var result = _result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        (_close, _extensions, _folderMode, _place, _relative) = (close, extensions, folder, null, "");
        Title.Text = title;
        ChooseButton.IsVisible = folder;
        ChooseButton.IsEnabled = UpButton.IsEnabled = false;
        Places.Children.Clear();
        PathText.Text = Message.Text = "";
        Run(ScanAsync);
        return result.Task;
    }

    /// <summary>Kończy czekający wybór wynikiem null (no-op po wyborze).</summary>
    public void Cancel()
    {
        _scan++;
        _listing++;
        Rows.ItemsSource = null;
        var result = _result;
        _result = null;
        result?.TrySetResult(null);
    }

    private async void Run(Func<Task> work)
    {
        var request = _result;
        try { await work(); }
        catch (Exception ex)
        {
            AppLog.Write("Linux", $"Wybór pliku: {ex.GetType().Name}");
            if (_result == request) Message.Text = "Nie udało się odczytać. Dotknij „Odśwież”.";
        }
    }

    // ─── miejsca ──────────────────────────────────────────────────────────────

    private static List<Place> LocalPlaces()
    {
        var places = new List<Place>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = new[] { Environment.GetEnvironmentVariable("XDG_DOWNLOAD_DIR"), Path.Combine(home, "Pobrane"), Path.Combine(home, "Downloads") }
            .FirstOrDefault(Directory.Exists);
        if (downloads != null) places.Add(new("Pobrane", downloads, false));
        try { places.Add(new("Folder wymiany", ExchangeFolder.EnsureCreated(), false)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Write("Linux", $"Folder wymiany: {e.GetType().Name}"); }
        return places;
    }

    /// <summary>Najpierw miejsca na dysku (od razu do użycia), potem pendrive'y: montowanie potrafi potrwać.</summary>
    private async Task ScanAsync()
    {
        int scan = ++_scan;
        RefreshButton.IsEnabled = false;   // kolejne dotknięcia czekałyby w kolejce na zawieszony pendrive
        try { await ScanAsync(scan); }
        finally { if (scan == _scan) RefreshButton.IsEnabled = true; }
    }

    private async Task ScanAsync(int scan)
    {
        DriveHint.Text = "Szukam pendrive'a…";
        var local = await Task.Run(LocalPlaces);
        if (scan != _scan) return;
        if (Places.Children.Count == 0) ShowPlaces(local);
        var drives = await Task.Run(() =>
        {
            try { return UsbDrives.Mounted(); }
            catch (Exception ex) { AppLog.Write("Linux", $"Pendrive'y do wyboru pliku: {ex.GetType().Name}"); return null; }
        });
        if (scan != _scan) return;
        List<Place> places = [.. (drives ?? []).Select(d => new Place($"Pendrive {PickList.Display(d.Name)}", d.MountPoint, true)), .. local];
        ShowPlaces(places);
        DriveHint.Text = drives == null ? "Nie udało się sprawdzić pendrive'ów. Dotknij „Odśwież”."
            : drives.Count == 0 ? "Nie widzę pendrive'a. Włóż go (FAT32 albo exFAT) i dotknij „Odśwież”." : "";

        var current = _place;
        _place = current == null ? places.FirstOrDefault() : places.Find(p => p.Root == current.Root);
        if (_place == null)
        {
            _listing++;
            Rows.ItemsSource = null;
            ChooseButton.IsEnabled = UpButton.IsEnabled = false;
            PathText.Text = "";
            Message.Text = current is { Usb: true } ? Removed : "Wybierz miejsce.";
            return;
        }
        if (_place.Root != current?.Root) _relative = "";
        await ShowFolderAsync();
    }

    private void ShowPlaces(List<Place> places)
    {
        Places.Children.Clear();
        foreach (var place in places)
        {
            var button = new Button { Content = place.Name, Tag = place.Root };
            button.Classes.Add("OutlineBtn");
            button.Classes.Set("active", place.Root == _place?.Root);
            AutomationProperties.SetAutomationId(button, "FilePlace");
            button.Click += (_, _) => { (_place, _relative) = (place, ""); Run(ShowFolderAsync); };
            Places.Children.Add(button);
        }
    }

    // ─── zawartość ────────────────────────────────────────────────────────────

    private async Task ShowFolderAsync()
    {
        if (_place is not { } place) return;
        int listing = ++_listing;
        var (relative, extensions) = (_relative, _extensions);
        foreach (var button in Places.Children.OfType<Button>()) button.Classes.Set("active", (string?)button.Tag == place.Root);
        PathText.Text = relative.Length == 0 ? place.Name : Path.Combine(place.Name, PickList.Display(relative));
        UpButton.IsEnabled = relative.Length > 0;
        ChooseButton.IsEnabled = false;
        Rows.ItemsSource = null;
        Message.Text = "Czytam…";

        var list = await Task.Run(() => PickList.List(place.Root, relative, extensions));
        if (listing != _listing) return;
        if (list.Unavailable)
        {
            Message.Text = place.Usb ? Removed : "Nie można odczytać tego folderu.";
            return;
        }
        Rows.ItemsSource = list.Entries.Select(e => new FileRow(e, e.IsFolder || !_folderMode)).ToList();
        Scroller.Offset = default;
        ChooseButton.IsEnabled = true;
        Message.Text = list.Truncated ? $"Za dużo pozycji: pokazano {list.Entries.Count}, reszty nie widać."
            : list.Entries.Count == 0 ? "Pusty folder albo brak plików tego rodzaju." : "";
    }

    private void OnRowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: FileRow row }) return;
        var relative = Path.Combine(_relative, row.Entry.Name);
        if (row.Entry.IsFolder) { _relative = relative; Run(ShowFolderAsync); }
        else Run(() => PickAsync(relative, folder: false));
    }

    /// <summary>Reguły sprawdzane jeszcze raz: od wylistowania plik mógł się zmienić, a pendrive zniknąć.</summary>
    private async Task PickAsync(string relative, bool folder)
    {
        if (_place is not { } place || _result is not { } result) return;
        int listing = _listing;
        var extensions = _extensions;
        var (path, gone) = await Task.Run(() => (PickList.Resolve(place.Root, relative, folder, extensions), !Directory.Exists(place.Root)));
        if (listing != _listing || _result != result) return;
        if (path == null)
        {
            Message.Text = place.Usb && gone ? Removed : "Tego już nie ma albo nie można tego użyć. Dotknij „Odśwież”.";
            return;
        }
        _result = null;
        result.TrySetResult(path);
        _close();
    }
}
