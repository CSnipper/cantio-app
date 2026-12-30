using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Cantio.Helpers;
using Cantio.Services;
using Cantio.Services.Import;
using Format = Cantio.Services.MaintenanceOps.SongImportFormat;

namespace Cantio.Linux;

/// <summary>
/// Import i kopie bazy (W9–W11). Operacje na bazie idą tą samą drogą co z telefonu
/// (<see cref="PilotAdminCommands.RunMaintenanceAsync"/>: jedna naraz, kontrola pliku, kopia przed, restart).
/// Stan żyje w kontrolce, więc zmiana zakładki niczego nie przerywa ani nie gubi.
/// </summary>
internal sealed partial class MaintenancePanel : UserControl
{
    private sealed record Choice(int? Id, string Text) { public override string ToString() => Text; }

    private const string NoGroup = "(bez grupy)";

    private readonly PilotAdminCommands _admin;
    private readonly DatabaseService _db;
    private readonly SettingsWindow _w;
    private bool _busy;
    private string? _copy;                    // ostatnia kopia w folderze wymiany (do skopiowania na pendrive)
    private Action? _runPending;              // przywrócenie / import ZIP wybranej i sprawdzonej kopii roboczej
    private (string Path, Format Format)? _source;

    public MaintenancePanel(PilotAdminCommands admin, DatabaseService db, SettingsWindow window)
    {
        InitializeComponent();
        _admin = admin; _db = db; _w = window;

        Backup.Click += (_, _) => Do("Backup bazy", () => CopyAsync(PilotMaintenance.OpBackupDb));
        Export.Click += (_, _) => Do("Eksport ZIP", () => CopyAsync(PilotMaintenance.OpExportZip));
        Restore.Click += (_, _) => Do("Przywracanie bazy", () => PickReplacementAsync(PilotMaintenance.OpRestoreDb));
        ImportZip.Click += (_, _) => Do("Import ZIP", () => PickReplacementAsync(PilotMaintenance.OpImportZip));
        PendingRun.Click += (_, _) => _runPending?.Invoke();
        PendingCancel.Click += (_, _) => { DropPending(); Say(""); };
        Clear.Click += (_, _) => Do("Czyszczenie bazy", AskClearAsync);

        foreach (var radio in new[] { FmtSqlite, FmtXml, FmtSong, FmtFolder }) radio.IsCheckedChanged += (_, _) => FormatChanged();
        Categories.IsCheckedChanged += (_, _) => CategorySource.IsVisible = FmtSqlite.IsChecked == true && Categories.IsChecked == true;
        PickSongs.Click += (_, _) => Do("Podgląd importu", PickSongsAsync);
        PickOsz.Click += (_, _) => Do("Podgląd importu OSZ", PickOszAsync);
        ImportRun.Click += (_, _) => Do("Import pieśni", ImportAsync);
        Psalms.Click += (_, _) => _w.Ask(
            "Zaimportować wbudowane psalmy?\nPsalmy w kategorii „Psalmy responsoryjne” zostaną zastąpione, a własne poprawki w nich przepadną.",
            () => Then("Import psalmów", ImportPsalmsAsync));
        YearSets.Click += (_, _) => Do("Zestawy na rok", AskYearSetsAsync);
    }

    // ─── wspólne ──────────────────────────────────────────────────────────────

    private async void Do(string what, Func<Task> work)
    {
        if (_busy) return;
        _busy = true;
        Body.IsEnabled = false;
        Errors.IsVisible = false;
        try { await work(); }
        catch (Exception ex)
        {
            AppLog.Write("Linux", $"{what}: {ex.GetType().Name}");   // bez treści wyjątku: bywa w niej nazwa pliku parafii
            Say(ex is RefusedException ? ex.Message : $"{what}: nie udało się (szczegóły w logu).", true);
        }
        finally
        {
            _busy = false;
            Body.IsEnabled = true;
            Progress.IsVisible = false;
        }
    }

    private Task Then(string what, Func<Task> work)
    {
        Do(what, work);
        return Task.CompletedTask;
    }

    private void Say(string text, bool error = false)
    {
        Status.Text = text;
        Status.IsVisible = text.Length > 0;
        Status.Foreground = this.TryFindResource(error ? "Brush.StatusLive" : "Brush.Accent", ActualThemeVariant, out var brush)
            ? brush as Avalonia.Media.IBrush : Status.Foreground;
    }

    private Task<PilotMaintenance.LocalResult> RunAsync(PilotMaintenance.LocalRequest request)
    {
        Progress.Value = 0;
        Progress.IsVisible = true;
        return _admin.RunMaintenanceAsync(request, p => Dispatcher.UIThread.Post(() => Progress.Value = p));
    }

    private void Fail(string? code)
    {
        var message = code switch
        {
            PilotMaintenance.ReasonBusy => "Trwa inna operacja na bazie (np. zlecona z telefonu). Spróbuj za chwilę.",
            PilotMaintenance.MessageNotADatabase => "Wybrany plik nie jest bazą danych Cantio albo jest uszkodzony. Nic nie zostało zmienione.",
            PilotMaintenance.MessageDatabaseTooNew => "Ta baza pochodzi z nowszej wersji Cantio. Najpierw zaktualizuj program. Nic nie zostało zmienione.",
            PilotMaintenance.MessageUnsafeEntry => "Archiwum zawiera coś poza bazą i obrazkami Cantio. Odrzucone w całości, nic nie zostało zmienione.",
            "zip_too_large" => "Archiwum po rozpakowaniu jest za duże. Nic nie zostało zmienione.",
            "zip_no_space" => "Za mało miejsca na dysku komputera. Nic nie zostało zmienione.",
            PilotMaintenance.MessageFileNotFound => "Pliku już nie ma (pendrive wyjęty?). Nic nie zostało zmienione.",
            PilotMaintenance.MessageCategoryMissing => "Nie znaleziono kategorii „Psalmy responsoryjne”. Utwórz ją najpierw w edytorze kategorii.",
            _ => "Operacja się nie udała: plik uszkodzony lub innego rodzaju, brak miejsca albo błąd zapisu (szczegóły w logu).",
        };
        Say(message, true);
    }

    private static string Folder => ExchangeFolder.Path;

    private Task<string?> PickAsync(string title, string[] extensions, bool folder = false) => _w.PickFile(title, extensions, folder);

    // ─── kopie i pendrive ─────────────────────────────────────────────────────

    private async Task CopyAsync(string op)
    {
        UsbList.Children.Clear();
        Say(op == PilotMaintenance.OpBackupDb ? "Robię kopię bazy…" : "Pakuję bazę i obrazki…");
        var result = await RunAsync(new(op));
        if (!result.Ok) { Fail(result.Message); return; }
        var name = (string)result.Data["file"]!;
        _copy = Path.Combine(Folder, name);
        Say($"Utworzono {name} w folderze wymiany: {Folder}");
        await ShowDrivesAsync();
    }

    private async Task ShowDrivesAsync()
    {
        UsbList.Children.Clear();
        var drives = await Task.Run(UsbDrives.Mounted);
        if (drives == null || drives.Count == 0)
        {
            var hint = new TextBlock
            {
                Text = (drives == null ? "Nie udało się sprawdzić pendrive'ów." : "Nie widzę pendrive'a.") +
                       $" Plik leży w {Folder}. Żeby go zabrać, włóż pendrive (FAT32 albo exFAT) i dotknij przycisku poniżej.",
            };
            hint.Classes.Add("hint");
            UsbList.Children.Add(hint);
            UsbList.Children.Add(Button("MaintUsbScan", "Sprawdź pendrive'a", () => Do("Pendrive", ShowDrivesAsync)));
            return;
        }
        foreach (var drive in drives)
            UsbList.Children.Add(Button("MaintUsbCopy", $"Skopiuj na pendrive {PickList.Display(drive.Name)}",
                () => Do("Zapis na pendrive", () => WriteUsbAsync(drive.Device))));
    }

    private static Button Button(string id, string text, Action click)
    {
        var button = new Button { Content = new TextBlock { Text = text } };
        button.Classes.Add("OutlineBtn");
        AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) => click();
        return button;
    }

    private async Task WriteUsbAsync(string device)
    {
        if (_copy is not { } file) return;
        Say("Kopiuję na pendrive… nie wyjmuj go.");
        var done = await UsbCopy.RunGuardedAsync(_w.BeginUsbWrite, _admin.TryHoldMaintenance, UsbDrives.CopyIo(device), file);
        Say(UsbCopy.Message(done.Result, done.Name, Folder), done.Result != UsbCopyResult.Done);
    }

    // ─── przywracanie, import ZIP, czyszczenie ────────────────────────────────

    private void DropPending()
    {
        _runPending = null;
        Pending.IsVisible = false;
        WorkCopy.Clean();
    }

    private static string Counts(MaintenanceOps.DatabaseCheck c) =>
        c.Problem != null ? "nie da się policzyć" : $"pieśni: {c.Songs}, zestawów: {c.Setlists}";

    private async Task PickReplacementAsync(string op)
    {
        bool zip = op == PilotMaintenance.OpImportZip;
        DropPending();
        var path = await PickAsync(zip ? "Importuj ZIP" : "Przywróć bazę", [zip ? ".zip" : ".db"]);
        if (path == null) return;
        Say("Sprawdzam plik…");
        var date = File.GetLastWriteTime(path).ToString("dd.MM.yyyy HH:mm", CultureInfo.GetCultureInfo("pl-PL"));
        var name = PickList.Display(Path.GetFileName(path));
        // WorkCopy dołącza dziennik leżący obok; operator ma o tym wiedzieć, bo mógł zostać po innej, starszej kopii.
        var journal = zip ? "" : string.Concat(new[] { "-wal", "-journal" }.Where(s => File.Exists(path + s)).Select(s =>
            $"\nRazem z plikiem ostatnich zmian {name}{s} z {File.GetLastWriteTime(path + s):dd.MM.yyyy HH:mm}, który leży obok."));
        string work;
        MaintenanceOps.DatabaseCheck check;
        try
        {
            (work, check) = await Task.Run(() =>
            {
                var copy = WorkCopy.Create(path);
                return (copy, zip ? MaintenanceOps.CheckArchive(copy) : MaintenanceOps.CheckDatabase(copy));
            });
        }
        catch (Exception ex) when (ex is MaintenanceOps.UnsafeZipEntryException or InvalidDataException or IOException)
        {
            WorkCopy.Clean();
            AppLog.Write("Linux", $"Plik do odtworzenia odrzucony: {ex.GetType().Name}");
            Fail(ex switch
            {
                MaintenanceOps.NotADatabaseEntryException or InvalidDataException => PilotMaintenance.MessageNotADatabase,
                MaintenanceOps.ZipRefusedException refused => refused.EntryName,
                MaintenanceOps.UnsafeZipEntryException => PilotMaintenance.MessageUnsafeEntry,
                _ => null,
            });
            return;
        }
        if (check.Problem != null || !check.HasDatabase)
        {
            WorkCopy.Clean();
            Fail(check.Problem ?? PilotMaintenance.MessageNotADatabase);
            return;
        }

        PendingText.Text = $"Sprawdzony plik {name} z {date}: {Counts(check)}.{journal}";
        Pending.IsVisible = true;
        Say("");
        _runPending = () => Do("Sprawdzenie bazy", async () =>
        {
            var now = await Task.Run(() => MaintenanceOps.CheckDatabase(AppPaths.DbPath));
            _w.Ask($"W bazie jest teraz {Counts(now)}.\nZastąpi je plik {name} z {date} ({Counts(check)})" +
                   (zip ? " razem z obrazkami" : "") + ". Nazwa parafii, PIN i sparowane telefony zostają takie jak teraz.\n\n" +
                   $"Wcześniej powstanie kopia obecnej bazy w folderze wymiany:\n{Folder}\n\nCantio uruchomi się ponownie. Zastąpić?",
                () => Then(zip ? "Import ZIP" : "Przywracanie bazy", () => DestroyAsync(op, work)));
        });
    }

    private async Task AskClearAsync()
    {
        DropPending();
        var now = await Task.Run(() => MaintenanceOps.CheckDatabase(AppPaths.DbPath));
        _w.Ask($"W bazie jest teraz {Counts(now)}.\nWyczyszczenie usunie wszystkie pieśni, kategorie i zestawy; ustawienia zostaną.\n\n" +
               $"Wcześniej powstanie kopia w folderze wymiany:\n{Folder}\n\nCantio uruchomi się ponownie. Wyczyścić bazę?",
            () =>
            {
                _w.Ask($"Na pewno? Znikną: {Counts(now)}.\nWrócić można tylko przez „Przywróć bazę” z kopii.",
                    () => Then("Czyszczenie bazy", () => DestroyAsync(PilotMaintenance.OpClearDb, null)));
                return Task.CompletedTask;
            });
    }

    private async Task DestroyAsync(string op, string? file)
    {
        Say("Robię kopię i zmieniam bazę… nie wyłączaj komputera.");
        var result = await RunAsync(new(op, file, Confirm: true));
        if (!result.Ok)
        {
            Fail(result.Message);
            if (result.Message != PilotMaintenance.ReasonBusy) DropPending();
            return;
        }
        Say($"Gotowe. Kopia poprzedniej bazy: {result.Data["backupFile"]} w folderze wymiany. Cantio uruchamia się ponownie…");
        DropPending();   // przywracanie odroczone ma własny plik obok bazy
    }

    // ─── import pieśni ────────────────────────────────────────────────────────

    public async Task LoadChoicesAsync()
    {
        var categories = new[] { new Choice(null, "(z pliku / domyślna)") }
            .Concat((await _db.GetCategoriesAsync()).OrderBy(c => c.Name).Select(c => new Choice(c.Id, c.Name))).ToList();
        var selected = (Fallback.SelectedItem as Choice)?.Id;
        Fallback.ItemsSource = categories;
        Fallback.SelectedItem = categories.FirstOrDefault(c => c.Id == selected) ?? categories[0];
        var group = OszGroup.SelectedItem as string;
        var groups = new[] { NoGroup }.Concat((await _db.GetSettingAsync("setlist_groups") ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Order()).ToList();
        OszGroup.ItemsSource = groups;
        OszGroup.SelectedItem = group != null && groups.Contains(group) ? group : NoGroup;
    }

    private void FormatChanged()
    {
        CategorySource.IsVisible = FmtSqlite.IsChecked == true && Categories.IsChecked == true;
        _source = null;
        Preview.IsVisible = false;
    }

    private async Task PickSongsAsync()
    {
        _source = null;
        Preview.IsVisible = false;
        var (format, importFormat, extensions) =
            FmtSqlite.IsChecked == true ? (Format.OpenLpSqlite, ImportFormat.OpenLPSqlite, new[] { ".sqlite", ".sqlite3" })
            : FmtXml.IsChecked == true ? (Format.OpenLpXml, ImportFormat.OpenLPXml, new[] { ".xml" })
            : (Format.OpenSong, ImportFormat.OpenSongXml, Array.Empty<string>());
        bool folder = FmtFolder.IsChecked == true;
        var path = await PickAsync(folder ? "Folder OpenSong" : "Plik z pieśniami", extensions, folder);
        if (path == null) return;
        Say("Czytam plik…");
        ImportPreview preview;
        try { preview = await Task.Run(() => ImporterFactory.Create(importFormat, path).GetPreviewAsync()); }
        catch (Exception ex) { Unreadable(ex); return; }
        ShowPreview(path, format, preview.Songs, $"{PickList.Display(Path.GetFileName(path))} — {preview.Summary}");
    }

    private async Task PickOszAsync()
    {
        _source = null;
        Preview.IsVisible = false;
        var path = await PickAsync("Zestaw OpenLP (.osz)", [".osz"]);
        if (path == null) return;
        Say("Czytam plik…");
        int songs;
        try { songs = await Task.Run(() => OszImporter.CountSongsAsync(path)); }
        catch (Exception ex) { Unreadable(ex); return; }
        ShowPreview(path, Format.Osz, 1, $"{PickList.Display(Path.GetFileName(path))} — zestaw, pieśni: {songs}");
    }

    private void Unreadable(Exception ex)
    {
        AppLog.Write("Linux", $"Podgląd importu: {ex.GetType().Name}");
        Say("Nie da się odczytać tego pliku: jest uszkodzony albo innego rodzaju. Nic nie zostało zmienione.", true);
    }

    private void ShowPreview(string path, Format format, int count, string text)
    {
        Say("");
        PreviewText.Text = count > 0 ? text : $"{text}\nNie ma czego importować.";
        Preview.IsVisible = true;
        ImportRun.IsVisible = count > 0;
        _source = (path, format);
    }

    private async Task ImportAsync()
    {
        if (_source is not var (path, format)) return;
        var options = new ImportOptions
        {
            ImportCategories = Categories.IsChecked == true,
            OverwriteExisting = Overwrite.IsChecked == true,
            OpenLpCategorySource = SourceTopics.IsChecked == true ? OpenLpCategorySource.Topics : OpenLpCategorySource.SongBooks,
            FallbackCategoryId = (Fallback.SelectedItem as Choice)?.Id,
        };
        Say("Importuję…");
        var result = await RunAsync(new(PilotMaintenance.OpImportSongs, path, Format: format, Options: options,
            OszGroup: OszGroup.SelectedItem is string g && g != NoGroup ? g : null));
        if (result.Ok)
        {
            Say(format == Format.Osz
                ? $"Zaimportowano zestawów: {result.Data["setlists"]}, błędy: {result.Data["errors"]}."
                : $"Import zakończony: zaimportowano {result.Data["imported"]}, pominięto {result.Data["skipped"]}, błędy {result.Data["errors"]}.",
                Convert.ToInt32(result.Data["errors"]) > 0);
            _source = null;
            Preview.IsVisible = false;
        }
        else Fail(result.Message);
        if (result.Errors.Count > 0)
        {
            Errors.Text = string.Join("\n", result.Errors.Take(100));   // tylko na ekran: są w nich tytuły pieśni
            Errors.IsVisible = true;
        }
        if (result.Message != PilotMaintenance.ReasonBusy) await RefreshAsync();   // także po porażce: część mogła wejść
    }

    private async Task ImportPsalmsAsync()
    {
        Say("Importuję psalmy…");
        var result = await RunAsync(new(PilotMaintenance.OpImportPsalms));
        if (!result.Ok) { Fail(result.Message); return; }
        Say($"Zaimportowano {result.Data["count"]} psalmów responsoryjnych.");
        await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        await LoadChoicesAsync();
        await _w.ReloadLibrary();
    }

    // ─── zestawy na rok liturgiczny ───────────────────────────────────────────

    private async Task<(string Diocese, List<LiturgicalYearSetlists.NewSetlist> Setlists)> PlanAsync(bool weekdays)
    {
        var diocese = await PilotPinWeek.DioceseAsync(_db);
        var plan = await LiturgicalYearSetlists.PlanAsync(_db, DateOnly.FromDateTime(DateTime.Today), diocese);
        return (diocese, [.. plan.Main, .. weekdays ? plan.Weekdays : []]);
    }

    private async Task AskYearSetsAsync()
    {
        Say("Liczę…");
        var (diocese, setlists) = await PlanAsync(Weekdays.IsChecked == true);
        if (setlists.Count == 0) { Say("Wszystkie zestawy już są, nic nie dodano."); return; }
        Say("");
        _w.Ask($"Diecezja: {(diocese.Length > 0 ? diocese : "kalendarz ogólny")}\nNowych zestawów: {setlists.Count}\n\nUtworzyć?",
            () => Then("Zestawy na rok", CreateYearSetsAsync));
    }

    private async Task CreateYearSetsAsync()
    {
        Say("Tworzę zestawy…");
        bool weekdays = Weekdays.IsChecked == true;
        // Poza wątkiem UI, jak UsbCopy.RunGuardedAsync: zamknięcie okna nie urywa pracy ani nie zostawia blokady.
        var created = await Task.Run<int?>(async () =>
        {
            using var hold = _admin.TryHoldMaintenance();
            if (hold == null) return null;
            var (_, setlists) = await PlanAsync(weekdays);   // od nowa pod blokadą: od pytania coś mogło dojść
            await LiturgicalYearSetlists.CreateAsync(_db, setlists);
            return setlists.Count;
        });
        if (created == null) { Say("Trwa inna operacja na bazie. Spróbuj za chwilę.", true); return; }
        Say($"Utworzono zestawów: {created}.");
        await _w.ReloadLibrary();
    }
}
