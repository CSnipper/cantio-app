using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Cantio.Helpers;
using Cantio.Services;

namespace Cantio.Linux;

/// <summary>
/// Aktualizacja z pendrive'a (6a): <c>udisksctl monitor</c> → <c>lsblk</c> → montowanie tylko do odczytu → paczka →
/// pytanie (desktop) albo czekanie na pusty ekran (serwer). Reguły i pliki: <see cref="UpdateMarkers"/> w Core.
/// Stan zmieniany tylko na wątku UI; procesy i praca na dysku poza nim. Żaden błąd nie może zatrzymać programu.
/// </summary>
internal sealed class UsbUpdater
{
    private readonly ProjectionSession _session;
    private readonly OperatorWindow? _op;          // null = tryb serwer
    private readonly ProjectionCanvas _canvas;
    private readonly UpdateMarkers _markers = new(AppPaths.Root);
    private readonly UpdateOffers _offers = new();
    private readonly Version _current;
    private readonly string _appDir = AppContext.BaseDirectory;

    private UsbPackage? _offer;        // zaproponowana: pytanie (desktop) albo czeka na pusty ekran (serwer)
    private UsbPackage? _installing;   // trwa kopia / sprawdzanie
    private CancellationTokenSource? _cts;
    private (Version Version, string Device)? _staged;   // rozpakowana, czeka na wyjście programu
    private bool _exiting;

    private Process? _monitor;
    private readonly AutoResetEvent _changed = new(true);   // true = jedno przejrzenie przy starcie
    private volatile bool _closed;
    private readonly HashSet<string> _mountTried = [];      // tylko wątek skanowania
    private static readonly HashSet<string> Logged = [];

    private UsbUpdater(ProjectionSession session, OperatorWindow? op, ProjectionCanvas canvas, Version current)
    {
        _session = session;
        _op = op;
        _canvas = canvas;
        _current = current;
    }

    public static void Start(ProjectionSession session, OperatorWindow? op, ProjectionCanvas canvas, Window owner)
    {
        try
        {
            if (!OperatingSystem.IsLinux() || !Version.TryParse(PilotStatus.AppVersion(), out var current)) return;
            var updater = new UsbUpdater(session, op, canvas, current);
            updater.ShowRollback();
            if (!UpdateMarkers.LoopSupportsUpdates(updater._appDir))
            {
                Log("Pętla cantio-run.sh nie obsługuje aktualizacji (brak PETLA_WERSJA) - pendrive'y pomijane.");
                return;
            }
            owner.Closed += (_, _) => updater.Close();
            if (op == null) session.ProjectionChanged += updater.OnProjectionChanged;
            updater.StartWatching();
        }
        catch (Exception ex) { Log($"Obsługa aktualizacji nie wystartowała: {ex.Message}"); }
    }

    private static void Log(string message) => AppLog.Write("Aktualizacja", message);

    private void ShowRollback()
    {
        if (_markers.TakeRollback() is not var (old, next)) return;
        var text = $"Nowa wersja {next} nie uruchomiła się — przywrócono wersję {old}";
        Log(text);
        if (_op != null) { _op.ShowInfo(text); _op.SetUpdateStatus(text); }
        else Flash(text);
    }

    /// <summary>Serwer: komunikat na ekranie projekcji na 10 s (nowszy komunikat go nie traci).</summary>
    private void Flash(string text)
    {
        _canvas.SetNotice(text);
        DispatcherTimer.RunOnce(() => { if (_canvas.Notice == text) _canvas.SetNotice(null); }, TimeSpan.FromSeconds(10));
    }

    // ─── nośniki (wątek w tle) ────────────────────────────────────────────────

    private void StartWatching()
    {
        try
        {
            _monitor = Process.Start(Command("udisksctl", "monitor"))!;
            _monitor.OutputDataReceived += (_, e) => { if (e.Data != null) _changed.Set(); else if (!_closed) LogOnce("udisksctl monitor zakończył pracę - nowe pendrive'y nie będą zauważane."); };
            _monitor.ErrorDataReceived += (_, _) => { };
            _monitor.BeginOutputReadLine();
            _monitor.BeginErrorReadLine();
        }
        catch (Exception ex) { LogOnce($"udisksctl monitor: {ex.Message}"); }
        new Thread(ScanLoop) { IsBackground = true, Name = "usb" }.Start();
    }

    private void Close()
    {
        _closed = true;
        _cts?.Cancel();
        _changed.Set();
        try { _monitor?.Kill(); } catch { }
    }

    private void ScanLoop()
    {
        while (true)
        {
            _changed.WaitOne();
            Thread.Sleep(1000);   // seria zdarzeń jednego włożenia = jedno przejrzenie
            if (_closed) return;
            try { Scan(); }
            catch (Exception ex) { LogOnce($"Przeglądanie nośników: {ex.Message}"); }
        }
    }

    private static List<(string Device, string? MountPoint)>? Partitions()
        => Run(5, "lsblk", "-J", "-l", "-o", "PATH,RM,HOTPLUG,FSTYPE,MOUNTPOINT") is { } json ? UpdateMarkers.RemovablePartitions(json) : null;

    private void Scan()
    {
        var parts = Partitions();
        if (parts == null) return;   // błąd lsblk to nie "wszystko wyjęte"
        _mountTried.IntersectWith(parts.Select(p => p.Device));
        bool mounted = false;
        foreach (var (device, mountPoint) in parts)
            if (mountPoint == null && _mountTried.Add(device))
                mounted |= Run(20, "udisksctl", "mount", "-b", device, "-o", "ro", "--no-user-interaction") != null;
        if (mounted) parts = Partitions() ?? parts;

        var packages = new List<UsbPackage>();
        foreach (var (device, mountPoint) in parts)
            if (mountPoint != null && UpdateMarkers.FindPackage(device, mountPoint) is { } package)
                packages.Add(package);
        var present = parts.Select(p => p.Device).ToList();
        Dispatcher.UIThread.Post(() =>
        {
            try { OnScan(present, packages); }
            catch (Exception ex) { Log($"Obsługa nośnika: {ex.Message}"); }
        });
    }

    // ─── stan (wątek UI) ──────────────────────────────────────────────────────

    private bool NothingShown => UpdateOffers.NothingShown(_session.ScreenBlanked, _session.Frame);

    private void OnScan(List<string> present, List<UsbPackage> packages)
    {
        if (_installing != null)
        {
            if (!present.Contains(_installing.Device)) _cts?.Cancel();
            return;
        }
        if (_staged != null) return;
        if (_offer != null && !present.Contains(_offer.Device))
        {
            Log($"Nośnik {_offer.Device} wyjęty - rezygnacja z {_offer.Version}.");
            _offer = null;
            _op?.CloseUpdateQuestion();
            if (_op == null) _canvas.SetNotice(null);
        }
        var next = _offers.Next(present, packages, _current, _markers.ReadRejected(), Log);
        bool busy = _op != null ? _op.UpdateQuestionOpen : _offer != null;
        if (next == null || busy) return;

        _offers.Handle(next.Device);
        _offer = next;
        Log($"Znaleziono paczkę {next.Version} na {next.Device}.");
        if (_op != null) _op.AskUpdate($"Jest nowa wersja {next.Version} — zainstalować?", () => Install(next));
        else if (NothingShown) Install(next);
        else _canvas.SetNotice($"Nowa wersja {next.Version} czeka — zainstaluje się po wygaszeniu ekranu");
    }

    private void OnProjectionChanged()
    {
        if (!NothingShown) return;
        // Po zdarzeniu sesji, nie w jego środku.
        Dispatcher.UIThread.Post(() =>
        {
            if (!NothingShown) return;
            if (_staged != null) Finish();
            else if (_offer != null && _installing == null) Install(_offer);
        });
    }

    private void Show(string? text)
    {
        if (_op != null) _op.SetUpdateStatus(text);
        else _canvas.SetNotice(text);
    }

    private async void Install(UsbPackage package)
    {
        if (_installing != null || _staged != null) return;
        try
        {
            _offer = null;
            _installing = package;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            var text = $"Aktualizacja do {package.Version}… nie wyjmuj pendrive'a";
            Show(text);
            var progress = new Progress<int>(p => { if (_installing == package) Show(p < 100 ? $"{text} ({p}%)" : text); });
            var result = await Task.Run(() => _markers.Prepare(package, _appDir, _current, UpdateKey.PublicKeyBase64, progress, token));
            _installing = null;
            Log($"Paczka {package.Version}: {result.Check} - {result.Message}");
            if (!result.IsOk)
            {
                var error = UpdateMarkers.UserText(result);
                Log(error);
                if (_op != null) { _op.SetUpdateStatus(error); _op.ShowInfo(error); }
                else Flash(error);
                return;
            }
            _staged = (result.Version!, package.Device);
            Finish();
        }
        catch (Exception ex)
        {
            _installing = null;
            Show(null);
            Log($"Instalacja: {ex}");
        }
    }

    /// <summary>Odmontowanie, znacznik <c>oczekuje</c>, wyjście kodem "stop". Serwer: tylko przy pustym ekranie.</summary>
    private async void Finish()
    {
        if (_staged is not var (version, device) || _exiting) return;
        if (_op == null && !NothingShown)
        {
            _canvas.SetNotice($"Nowa wersja {version} czeka — zainstaluje się po wygaszeniu ekranu");
            return;
        }
        try
        {
            _exiting = true;
            await Task.Run(() => Run(20, "udisksctl", "unmount", "-b", device, "--no-user-interaction"));
            if (_op == null && !NothingShown) { _exiting = false; Finish(); return; }
            _markers.WritePending(_current, version);
            Log($"Wyjście kodem {Startup.StopExitCode} - instalacja {version}.");
            if (_op != null) _op.Stop();
            else (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown(Startup.StopExitCode);
        }
        catch (Exception ex)
        {
            _exiting = false;
            _staged = null;
            Show(null);
            Log($"Zakończenie aktualizacji: {ex}");
        }
    }

    // ─── procesy ──────────────────────────────────────────────────────────────

    private static ProcessStartInfo Command(string file, params string[] args)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        return info;
    }

    /// <summary>Wyjście polecenia albo null (brak narzędzia, błąd, przekroczony czas) — każdy powód logowany raz.</summary>
    private static string? Run(int seconds, string file, params string[] args)
    {
        var name = $"{file} {string.Join(' ', args)}";
        try
        {
            using var process = Process.Start(Command(file, args))!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(seconds)))
            {
                process.Kill(entireProcessTree: true);
                LogOnce($"{name}: brak odpowiedzi przez {seconds} s.");
                return null;
            }
            if (process.ExitCode == 0) return output.GetAwaiter().GetResult();
            LogOnce($"{name}: kod {process.ExitCode} {error.GetAwaiter().GetResult().Trim()}");
        }
        catch (Exception ex) { LogOnce($"{name}: {ex.Message}"); }
        return null;
    }

    private static void LogOnce(string message)
    {
        lock (Logged) if (!Logged.Add(message)) return;
        Log(message);
    }
}
