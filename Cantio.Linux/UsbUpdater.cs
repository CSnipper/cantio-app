using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Cantio.Helpers;
using Cantio.Services;

namespace Cantio.Linux;

/// <summary>
/// Aktualizacja: z pendrive'a (6a) i z Pilota (6b, <see cref="IPilotUpdateHost"/>; sekwencję prowadzi <see cref="PilotUpdate"/>).
/// Pendrive: <c>udisksctl monitor</c> → <c>lsblk</c> → montowanie tylko do odczytu → paczka →
/// pytanie (desktop) albo czekanie na pusty ekran (serwer). Reguły i pliki: <see cref="UpdateMarkers"/> w Core.
/// Stan zmieniany tylko na wątku UI; procesy i praca na dysku poza nim. Żaden błąd nie może zatrzymać programu.
/// </summary>
internal sealed class UsbUpdater : IPilotUpdateHost
{
    private readonly ProjectionSession _session;
    private readonly OperatorWindow? _op;          // null = tryb serwer
    private readonly ProjectionCanvas _canvas;
    private readonly UpdateMarkers _markers = new(AppPaths.Root);
    private readonly UpdateOffers _offers = new();
    private readonly Version _current;
    private readonly string _appDir = AppContext.BaseDirectory;

    private UsbPackage? _offer;        // zaproponowana: pytanie (desktop) albo czeka na pusty ekran (serwer)
    private bool _askPending;          // desktop: pytanie czeka na zamknięcie otwartej nakładki
    private readonly HashSet<string> _unsignedShown = [];   // o paczce bez .sig mówimy raz na włożenie nośnika
    private bool _failureShown;        // komunikat o nieudanej instalacji (znacznik "nieudana") już pokazany
    private UsbPackage? _installing;   // trwa kopia / sprawdzanie
    private CancellationTokenSource? _cts;
    private (Version Version, string Device)? _staged;   // rozpakowana, czeka na wyjście programu
    private bool _exiting;
    private bool _pilotLease;   // trwa wysyłka/instalacja z Pilota - pendrive czeka
    private PilotUpdateResult? _lastResult;   // z bieżącego uruchomienia, dla update_info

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

    /// <returns>Gospodarz aktualizacji z Pilota (także przy starej pętli: <c>supported:false</c>); null = nie ma czego podpiąć.</returns>
    public static UsbUpdater? Start(ProjectionSession session, OperatorWindow? op, ProjectionCanvas canvas, Window owner)
    {
        UsbUpdater? updater = null;
        try
        {
            if (!OperatingSystem.IsLinux() || !Version.TryParse(PilotStatus.AppVersion(), out var current)) return null;
            updater = new UsbUpdater(session, op, canvas, current);
            updater.ShowRollback();
            updater.ShowUpdated();
            updater.ReadFailedInstall();   // przed pierwszym przeglądem nośników, który może skasować znacznik
            if (!UpdateMarkers.LoopSupportsUpdates(updater._appDir))
            {
                Log("Pętla cantio-run.sh nie obsługuje aktualizacji (brak PETLA_WERSJA) - pendrive'y pomijane.");
                return updater;
            }
            owner.Closed += (_, _) => updater.Close();
            if (op == null) session.ProjectionChanged += updater.OnProjectionChanged;
            else op.OverlayClosed += () => Dispatcher.UIThread.Post(updater.TryAsk);
            updater.StartWatching();
        }
        catch (Exception ex) { Log($"Obsługa aktualizacji nie wystartowała: {ex.Message}"); }
        return updater;
    }

    private static void Log(string message) => AppLog.Write("Aktualizacja", message);

    private void ShowRollback()
    {
        if (_markers.TakeRollback() is not var (old, next)) return;
        _lastResult = new(next.ToString(), "rolled_back", Restored: old.ToString());
        var text = $"Nowa wersja {next} nie uruchomiła się — przywrócono wersję {old}";
        Log(text);
        if (_op != null) { _op.ShowInfo(text); _op.SetUpdateStatus(text); }
        else Flash(text);
    }

    /// <summary>Świeżo zainstalowana wersja (trwa próba): raz na start powiedz, do czego zaktualizowano.</summary>
    private void ShowUpdated()
    {
        if (!UpdateMarkers.InTrial(AppPaths.Root)) return;
        var text = $"Zaktualizowano do wersji {_current}";
        _lastResult ??= new(_current.ToString(), "installed");
        Log(text);
        if (_op != null) _op.SetUpdateStatus(text);
        else Flash(text);
    }

    private void ReadFailedInstall()
    {
        if (_lastResult?.Result != "rolled_back" && _markers.ReadFailedInstall() is { } failed)
            _lastResult = new(failed.ToString(), "install_failed", Current: _current.ToString());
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
        var unsigned = new List<(string Device, string Name)>();
        foreach (var (device, mountPoint) in parts)
        {
            if (mountPoint == null) continue;
            var names = new List<string>();
            if (UpdateMarkers.FindPackage(device, mountPoint, names) is { } package) packages.Add(package);
            unsigned.AddRange(names.Select(n => (device, n)));
        }
        var present = parts.Select(p => p.Device).ToList();
        bool allMounted = parts.All(p => p.MountPoint != null);
        Dispatcher.UIThread.Post(() =>
        {
            try { OnScan(present, packages, unsigned, allMounted); }
            catch (Exception ex) { Log($"Obsługa nośnika: {ex.Message}"); }
        });
    }

    // ─── stan (wątek UI) ──────────────────────────────────────────────────────

    public bool NothingShown => Dispatcher.UIThread.Invoke(() => UpdateOffers.NothingShown(_session.ScreenBlanked, _session.Frame));

    /// <summary>Pytanie (desktop) albo oferta czekająca na pusty ekran (serwer); po „Nie" desktop nie jest zajęty.</summary>
    private bool OfferWaiting => _op != null ? _askPending || _op.UpdateQuestionOpen : _offer != null;

    private static string WaitingText(Version version) => $"Nowa wersja {version} czeka — zainstaluje się po wygaszeniu ekranu";

    private void OnScan(List<string> present, List<UsbPackage> packages, List<(string Device, string Name)> unsigned, bool allMounted)
    {
        if (_pilotLease) return;   // pendrive czeka; Release przejrzy nośniki od nowa
        _unsignedShown.IntersectWith(present);
        if (_installing != null)
        {
            if (!present.Contains(_installing.Device)) _cts?.Cancel();
            return;
        }
        if (_staged is var (version, stick))
        {
            if (_exiting || present.Contains(stick)) return;
            CancelStaged(version, stick);
        }
        foreach (var (device, name) in unsigned)
        {
            if (!_unsignedShown.Add(device)) continue;
            var message = $"Na pendrivie jest paczka {name} bez pliku podpisu (.sig) — nie można jej zainstalować";
            Log(message);
            if (_op != null) { _op.SetUpdateStatus(message); _op.ShowInfo(message); }
            else Flash(message);
        }
        if (_offer != null && !present.Contains(_offer.Device))
        {
            Log($"Nośnik {_offer.Device} wyjęty - rezygnacja z {_offer.Version}.");
            _offer = null;
            _askPending = false;
            _op?.CloseUpdateQuestion();
            if (_op == null) _canvas.SetNotice(null);
        }
        if (_markers.BlockedAfterFailure(packages, allMounted) is { } failed)
        {
            packages.RemoveAll(p => UpdatePackage.CompareVersions(p.Version, failed) == 0);
            if (!_failureShown)
            {
                _failureShown = true;
                var message = $"Poprzednia próba instalacji {failed} nie powiodła się — wyjmij pendrive, aby spróbować ponownie";
                Log(message);
                if (_op != null) _op.SetUpdateStatus(message);
                else Flash(message);
            }
        }
        else _failureShown = false;
        var next = _offers.Next(present, packages, _current, _markers.ReadRejected(), Log);
        if (next == null || OfferWaiting) return;

        _offers.Handle(next.Device);
        _offer = next;
        Log($"Znaleziono paczkę {next.Version} na {next.Device}.");
        if (_op != null) { _askPending = true; TryAsk(); }
        else if (NothingShown) Install(next);
        else _canvas.SetNotice(WaitingText(next.Version));
    }

    private void TryAsk()
    {
        if (_pilotLease || !_askPending || _op == null || _op.IsOverlayOpen || _offer is not { } offer) return;
        _askPending = false;
        _op.AskUpdate($"Jest nowa wersja {offer.Version} — zainstalować?", () => Install(offer));
    }

    /// <summary>AC4: nośnik wyjęty, zanim ruszyło wyjście do instalacji.</summary>
    private void CancelStaged(Version version, string device)
    {
        Log($"Nośnik {device} wyjęty - rezygnacja z {version}.");
        _staged = null;
        Show(null);
        try { _markers.Discard(_appDir); }
        catch (Exception ex) { Log($"Sprzątanie po rezygnacji: {ex.Message}"); }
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
        if (_installing != null || _staged != null || _pilotLease) return;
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
                ShowError(result);
                return;
            }
            if (token.IsCancellationRequested)
            {
                // AC4: nośnik wyjęty w trakcie sprawdzania/rozpakowania — rezygnacja, nie instalacja
                CancelStaged(result.Version!, package.Device);
                if (_op != null) { _op.SetUpdateStatus(UpdateMarkers.CopyAborted); _op.ShowInfo(UpdateMarkers.CopyAborted); }
                else Flash(UpdateMarkers.CopyAborted);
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

    private void ShowError(UpdateResult result)
    {
        var error = UpdateMarkers.UserText(result);
        Log(error);
        if (_op != null) { _op.SetUpdateStatus(error); _op.ShowInfo(error); }
        else Flash(error);
    }

    /// <summary>Odmontowanie, znacznik <c>oczekuje</c>, wyjście kodem "stop". Serwer: tylko przy pustym ekranie.</summary>
    private async void Finish()
    {
        if (_staged is not var (version, device) || _exiting) return;
        if (_op == null && !NothingShown)
        {
            _canvas.SetNotice($"Nowa wersja {version} czeka — zainstaluje się po wygaszeniu ekranu");
            _changed.Set();   // nośnik mógł zniknąć w trakcie przygotowania - przejrzyj jeszcze raz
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

    // ─── aktualizacja z Pilota (6b); wołane z wątku odbioru, więc każda metoda sama przechodzi na UI ──

    public PilotUpdateInfo Info() => Dispatcher.UIThread.Invoke(() => new PilotUpdateInfo(PilotStatus.AppVersion(),
        UpdateMarkers.LoopSupportsUpdates(_appDir), _markers.ReadRejected(), Busy, _lastResult));

    private bool Busy => _installing != null || _staged != null || _exiting || OfferWaiting || _pilotLease || (_op?.IsOverlayOpen ?? false);

    public string? CanStart(Version version) => Dispatcher.UIThread.Invoke(() =>
    {
        var refusal = PilotUpdate.Refusal(UpdateMarkers.LoopSupportsUpdates(_appDir), Busy, version, _current, _markers.ReadRejected());
        if (refusal == null) _pilotLease = true;
        Log($"Pilot chce wysłać {version}: {refusal ?? "przyjmuję"}.");
        return refusal;
    });

    public void Release() => Dispatcher.UIThread.Post(() =>
    {
        _pilotLease = false;
        _exiting = false;
        _changed.Set();   // pendrive włożony w tym czasie
    });

    public UpdateResult Prepare(string packagePath, Version version)
    {
        Dispatcher.UIThread.Invoke(() => Show($"Aktualizacja z Pilota do {version}…"));
        var result = _markers.PrepareStaged(packagePath, _appDir, _current, UpdateKey.PublicKeyBase64);
        Log($"Paczka z Pilota {version}: {result.Check} - {result.Message}");
        return result;
    }

    public void ShowFailure(UpdateResult result) => Dispatcher.UIThread.Invoke(() => ShowError(result));

    public void ShowWaiting(Version version) => Dispatcher.UIThread.Invoke(() => Show(WaitingText(version)));

    public Task<bool> WaitForBlankAsync(CancellationToken ct) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed() { if (NothingShown) done.TrySetResult(true); }
        _session.ProjectionChanged += Changed;
        using var cancel = ct.Register(() => done.TrySetResult(false));
        Changed();
        try { return await done.Task; }
        finally { _session.ProjectionChanged -= Changed; }
    });

    public Task<bool> TryWritePendingAsync(Version version) => Dispatcher.UIThread.InvokeAsync(() =>
    {
        if (_op is { IsOverlayOpen: true } || !NothingShown) return false;
        _exiting = true;
        _markers.WritePending(_current, version);
        return true;
    }).GetTask();

    public Task ExitAsync() => Dispatcher.UIThread.InvokeAsync(() =>
    {
        Log($"Wyjście kodem {Startup.StopExitCode} - instalacja z Pilota.");
        if (_op != null) _op.Stop();
        else (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown(Startup.StopExitCode);
    }).GetTask();

    public void Discard() => Dispatcher.UIThread.Invoke(() =>
    {
        Show(null);
        _markers.Discard(_appDir);
    });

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
