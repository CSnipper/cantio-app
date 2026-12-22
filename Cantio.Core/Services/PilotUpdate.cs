using System.Text.Json;
using Cantio.Helpers;

namespace Cantio.Services;

/// <summary>Wynik instalacji z bieżącego uruchomienia (<c>lastResult</c>): installed | rolled_back | install_failed.</summary>
public sealed record PilotUpdateResult(string Version, string Result, string? Restored = null, string? Current = null);

/// <summary>Stan gospodarza dla <c>update_info_data</c>.</summary>
public sealed record PilotUpdateInfo(string Version, bool Supported, IReadOnlyList<Version> Rejected, bool Busy, PilotUpdateResult? LastResult);

/// <summary>
/// To, czego aktualizacja z Pilota potrzebuje od gospodarza (Linux: <c>UsbUpdater</c>). Metody mogą być wołane spoza
/// wątku UI - gospodarz przenosi się na niego sam.
/// </summary>
public interface IPilotUpdateHost
{
    PilotUpdateInfo Info();
    /// <summary>null = można, i minipc jest od teraz zajęty (do <see cref="Release"/>); inaczej powód odmowy.</summary>
    string? CanStart(Version version);
    void Release();
    /// <summary>Sprawdzenie podpisu i rozpakowanie wysłanej paczki (wątek w tle).</summary>
    UpdateResult Prepare(string packagePath, Version version);
    void ShowFailure(UpdateResult result);
    bool NothingShown { get; }
    void ShowWaiting(Version version);
    /// <summary>true = ekran pusty; false = anulowano.</summary>
    Task<bool> WaitForBlankAsync(CancellationToken ct);
    /// <summary>Znacznik <c>oczekuje</c>; false = otwarta nakładka albo ekran znowu coś pokazuje.</summary>
    Task<bool> TryWritePendingAsync(Version version);
    Task ExitAsync();
    /// <summary>Rezygnacja: przygotowana paczka, <c>oczekuje</c> i napis na ekranie znikają.</summary>
    void Discard();
}

/// <summary>
/// Aktualizacja Cantio.Linux z Pilota (6b): <c>update_info</c>, <c>update_put_begin/chunk/end</c>, <c>update_cancel</c>.
/// Bezgłowe: wysyłka prosto do <c>aktualizacja/paczka/</c>, a po złożeniu sekwencja instalacji. Niezmiennik: po
/// <c>update_put_end ok:true</c> jeden komunikat terminalny (<c>installing</c> albo <c>failed</c>), także przy wyjątku.
/// </summary>
public static class PilotUpdate
{
    public const string InfoCommand     = "update_info";
    public const string PutBeginCommand = "update_put_begin";
    public const string PutChunkCommand = "update_put_chunk";
    public const string PutEndCommand   = "update_put_end";
    public const string CancelCommand   = "update_cancel";

    public const string Platform = "linux-x64";
    public const int MaxChunkBytes = 512 * 1024;
    public const long MaxPackageBytes = 200L * 1024 * 1024;
    public const int MaxSignatureChars = 1024;
    public static readonly TimeSpan UploadTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MaxUploadTime = TimeSpan.FromMinutes(15);   // kapiące kawałki nie trzymają blokady bez końca
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(2);

    public static bool IsCommand(string? type)
        => type is InfoCommand or PutBeginCommand or PutChunkCommand or PutEndCommand or CancelCommand;

    /// <summary>Odmowa wersji już przy <c>begin</c>; o instalacji i tak decyduje manifest w paczce.</summary>
    public static string? Refusal(bool supported, bool busy, Version version, Version current, IReadOnlyCollection<Version> rejected)
        => !supported ? "old_loop"
         : busy ? "busy"
         : UpdatePackage.IsRejected(rejected, version) ? "rejected"
         : UpdatePackage.CompareVersions(version, current) <= 0 ? "not_newer"
         : null;

    public static string Reason(UpdateCheck check) => check switch
    {
        UpdateCheck.NoSignature  => "no_signature",
        UpdateCheck.BadSignature => "bad_signature",
        UpdateCheck.BadManifest  => "bad_manifest",
        UpdateCheck.NotNewer     => "not_newer",
        UpdateCheck.Rejected     => "rejected",
        UpdateCheck.UnsafePath   => "unsafe_path",
        UpdateCheck.TooLarge     => "too_large",
        UpdateCheck.NoSpace      => "no_space",
        _                        => "io_error",
    };

    public static string BuildInfoJson(PilotUpdateInfo info, Version? pending)
    {
        object? last = info.LastResult is not { } r ? null
            : r.Restored != null ? new { version = r.Version, result = r.Result, restored = r.Restored }
            : r.Current != null ? new { version = r.Version, result = r.Result, current = r.Current }
            : new { version = r.Version, result = r.Result };
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"]       = "update_info_data",
            ["platform"]   = Platform,
            ["version"]    = info.Version,
            ["supported"]  = info.Supported,
            ["reason"]     = info.Supported ? null : "old_loop",
            ["rejected"]   = info.Rejected.Select(v => v.ToString()).ToArray(),
            ["busy"]       = info.Busy,
            ["pending"]    = pending?.ToString(),
            ["lastResult"] = last,
        });
    }

    public static string BuildProgressJson(Version version, string stage, string? reason = null, string? message = null)
    {
        var payload = new Dictionary<string, object?> { ["type"] = "update_progress", ["version"] = version.ToString(), ["stage"] = stage };
        if (reason != null) payload["reason"] = reason;
        if (message != null) payload["message"] = message;
        return JsonSerializer.Serialize(payload);
    }

    /// <summary>JEDNA wysyłka naraz i stan czekania na wygaszenie; <paramref name="markers"/> wskazuje katalog na dysku.</summary>
    public sealed class UploadStore : IDisposable
    {
        private sealed class Upload
        {
            public required object Owner;
            public required IPilotUpdateHost Host;
            public required string Id, Path;
            public required Version Version;
            public required long Size;
            public required int Total;
            public required FileStream File;
            public int Received;
            public long Bytes;
            public DateTime LastTouch, Started;
        }

        private readonly UpdateMarkers _markers;
        private readonly Timer _timer;
        private readonly object _lock = new();
        private Upload? _upload;
        private CancellationTokenSource? _waiting;

        /// <summary>Zegar i kontrola miejsca do podmiany w testach.</summary>
        public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;
        public Func<string, long, bool> HasSpace { get; set; } = UpdatePackage.HasSpace;

        /// <summary>Ack dla <c>update_cancel</c> - <c>failed/cancelled</c> idzie dopiero po nim.</summary>
        internal Task CancelAck { get; set; } = Task.CompletedTask;

        /// <summary>Wersja czekająca na wygaszenie ekranu.</summary>
        public Version? Pending { get; private set; }

        /// <summary>Ostatnio uruchomiona sekwencja instalacji (dla testów).</summary>
        public Task Install { get; internal set; } = Task.CompletedTask;

        public UploadStore(UpdateMarkers markers)
        {
            _markers = markers;
            // Prawdziwy zegar: zerwane Wi-Fi bez zamknięcia TCP nie może trzymać blokady do następnej komendy.
            _timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        }

        public void Dispose() => _timer.Dispose();

        public void Tick() => Drop(u => UtcNow() - u.LastTouch >= UploadTimeout || UtcNow() - u.Started >= MaxUploadTime);

        public void DropOwner(object owner) => Drop(u => ReferenceEquals(u.Owner, owner));

        private void Drop(Func<Upload, bool> which)
        {
            IPilotUpdateHost? host = null;
            lock (_lock)
                if (_upload is { } u && which(u)) host = Kill();
            host?.Release();
        }

        /// <summary>Kasuje wysyłkę (pod lockiem); zwraca gospodarza, którego blokadę trzeba zwolnić.</summary>
        private IPilotUpdateHost Kill()
        {
            var u = _upload!;
            _upload = null;
            try { u.File.Dispose(); _markers.DiscardStaging(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { AppLog.Write("Aktualizacja", "Sprzątanie wysyłki: " + e.Message); }
            return u.Host;
        }

        /// <summary>Po udanym <c>CanStart</c>: pliki na dysku. Zwraca (uploadId, null) albo (null, powód).</summary>
        internal (string? Id, string? Reason) Open(object owner, IPilotUpdateHost host, Version version, long size, int total, string signature)
        {
            lock (_lock)
            {
                (string?, string?) Refuse(string reason)
                {
                    try { _markers.DiscardStaging(); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    { AppLog.Write("Aktualizacja", "Sprzątanie wysyłki: " + e.Message); }
                    return (null, reason);
                }
                try
                {
                    var path = _markers.CreateStaging();
                    if (!HasSpace(Path.GetDirectoryName(path)!, 3 * size)) return Refuse("no_space");
                    File.WriteAllText(path + ".sig", signature);
                    var id = Guid.NewGuid().ToString("N");
                    _upload = new Upload
                    {
                        Owner = owner, Host = host, Id = id, Path = path, Version = version, Size = size, Total = total,
                        File = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0),
                        LastTouch = UtcNow(), Started = UtcNow(),
                    };
                    return (id, null);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    AppLog.Write("Aktualizacja", "Wysyłka z Pilota: " + e.Message);
                    return Refuse("write_failed");
                }
            }
        }

        /// <summary>null = przyjęty. Każda odmowa poza <c>unknown_upload</c> kasuje wysyłkę.</summary>
        internal string? Chunk(object owner, string id, int seq, string? base64)
        {
            string reason;
            IPilotUpdateHost host;
            lock (_lock)
            {
                if (_upload is not { } u || u.Id != id || !ReferenceEquals(u.Owner, owner)) return "unknown_upload";
                byte[] data = [];
                try { data = Convert.FromBase64String(base64 ?? ""); }
                catch (FormatException) { }

                if (seq >= u.Total) reason = "too_large";
                else if (seq != u.Received) reason = "bad_seq";
                else if (data.Length == 0 || data.Length > MaxChunkBytes) reason = "bad_data";
                else if (u.Bytes + data.Length > u.Size) reason = "too_large";
                else
                {
                    try
                    {
                        u.File.Write(data);
                        u.Bytes += data.Length;
                        u.Received++;
                        u.LastTouch = UtcNow();
                        return null;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        AppLog.Write("Aktualizacja", "Zapis kawałka: " + e.Message);
                        reason = "write_failed";
                    }
                }
                host = Kill();
            }
            host.Release();
            return reason;
        }

        /// <summary>Domknięcie: komplet = plik zostaje i blokada też (zwolni ją dopiero sekwencja instalacji).</summary>
        internal (string? Reason, string Path, Version? Version, IPilotUpdateHost? Host) Close(object owner, string id)
        {
            IPilotUpdateHost host;
            lock (_lock)
            {
                if (_upload is not { } u || u.Id != id || !ReferenceEquals(u.Owner, owner)) return ("unknown_upload", "", null, null);
                if (u.Bytes == u.Size && u.Received == u.Total)
                {
                    u.File.Dispose();
                    _upload = null;
                    return (null, u.Path, u.Version, u.Host);
                }
                host = Kill();
            }
            host.Release();
            return ("incomplete", "", null, null);
        }

        internal void StartWaiting(CancellationTokenSource cts, Version version)
        {
            lock (_lock) { _waiting = cts; Pending = version; }
        }

        /// <summary>Koniec okna na <c>update_cancel</c>; false = anulowanie przyszło wcześniej.</summary>
        internal bool StopWaiting(CancellationToken ct)
        {
            lock (_lock) { _waiting = null; Pending = null; return !ct.IsCancellationRequested; }
        }

        internal CancellationTokenSource? TakeWaiting()
        {
            lock (_lock)
            {
                var cts = _waiting;
                _waiting = null;
                if (cts != null) Pending = null;
                return cts;
            }
        }
    }

    // ─── Obsługa komend ─────────────────────────────────────────────────

    /// <param name="owner">obiekt połączenia - właściciel wysyłki</param>
    /// <param name="reply">do nadawcy</param>
    /// <param name="broadcast">do wszystkich sparowanych Pilotów</param>
    public static async Task HandleAsync(string raw, object owner, UploadStore store, IPilotUpdateHost host,
        Func<string, Task> reply, Func<string, Task> broadcast)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            switch (Str(root, "type"))
            {
                case InfoCommand:
                    await reply(BuildInfoJson(host.Info(), store.Pending));
                    break;

                case PutBeginCommand:
                    await reply(Begin(root, owner, store, host));
                    break;

                case PutChunkCommand:
                {
                    var id = Str(root, "uploadId") ?? "";
                    var seq = (int?)Long(root, "seq") ?? -1;
                    var reason = store.Chunk(owner, id, seq, Str(root, "data"));
                    await reply(reason == null
                        ? PilotStatus.BuildAckJson(PutChunkCommand, true, ("uploadId", id), ("seq", seq))
                        : PilotStatus.BuildAckJson(PutChunkCommand, false, ("uploadId", id), ("seq", seq), ("reason", reason)));
                    break;
                }

                case PutEndCommand:
                {
                    var id = Str(root, "uploadId") ?? "";
                    var (reason, path, version, leased) = store.Close(owner, id);
                    if (reason != null)
                    {
                        await reply(PilotStatus.BuildAckJson(PutEndCommand, false, ("uploadId", id), ("reason", reason)));
                        break;
                    }
                    // Ack zakończony przed `verifying` (serwer nie serializuje wysyłek na gnieździe); jego utrata nie zatrzymuje instalacji.
                    await Within(() => reply(PilotStatus.BuildAckJson(PutEndCommand, true, ("uploadId", id))));
                    store.Install = RunInstallAsync(version!, path, store, leased!, broadcast);
                    break;
                }

                case CancelCommand:
                {
                    var cts = store.TakeWaiting();
                    var sent = Within(() => reply(cts != null
                        ? PilotStatus.BuildAckJson(CancelCommand)
                        : PilotStatus.BuildAckJson(CancelCommand, false, ("reason", "nothing_pending"))));
                    if (cts != null)
                    {
                        store.CancelAck = sent;
                        cts.Cancel();   // od razu, żeby wygaszenie nie zdążyło; broadcast czeka na CancelAck
                    }
                    await sent;
                    break;
                }
            }
        }
        catch (Exception e) { AppLog.Write("Aktualizacja", $"Komenda z Pilota: {e.Message}"); }
    }

    private static string Begin(JsonElement root, object owner, UploadStore store, IPilotUpdateHost host)
    {
        static string Deny(string reason) => PilotStatus.BuildAckJson(PutBeginCommand, false, ("reason", reason));

        var size = Long(root, "size") ?? 0;
        var total = Long(root, "totalChunks") ?? 0;
        var signature = Str(root, "signature")?.Trim() ?? "";
        if (!Version.TryParse(Str(root, "version"), out var version)) return Deny("not_newer");
        if (size > MaxPackageBytes) return Deny("too_large");
        if (size <= 0 || total < (size + MaxChunkBytes - 1) / MaxChunkBytes || total > size) return Deny("bad_total");
        if (signature.Length is 0 or > MaxSignatureChars || !Convert.TryFromBase64String(signature, new byte[MaxSignatureChars], out _))
            return Deny("bad_signature");
        if (host.CanStart(version) is { } refusal) return Deny(refusal);

        var (id, reason) = store.Open(owner, host, version, size, (int)total, signature);
        if (id != null) return PilotStatus.BuildAckJson(PutBeginCommand, true, ("uploadId", id));
        host.Release();
        return Deny(reason!);
    }

    private static async Task RunInstallAsync(Version version, string path, UploadStore store, IPilotUpdateHost host,
        Func<string, Task> broadcast)
    {
        using var cts = new CancellationTokenSource();
        // Zawieszony klient nie może wstrzymać instalacji ani Release.
        Task Progress(string stage, string? reason = null, string? message = null)
            => Within(() => broadcast(BuildProgressJson(version, stage, reason, message)));
        Task Failed(string reason, string message) => Progress("failed", reason, message);
        async Task GiveUp(string reason, string message)
        {
            host.Discard();
            await Failed(reason, message);
            host.Release();
        }

        try
        {
            await Progress("verifying");
            var result = await Task.Run(() => host.Prepare(path, version));
            if (!result.IsOk)
            {
                host.ShowFailure(result);
                await Failed(Reason(result.Check), UpdateMarkers.UserText(result));
                host.Release();
                return;
            }
            version = result.Version!;   // od teraz wersja z manifestu

            bool announced = false;
            while (true)
            {
                if (!host.NothingShown)
                {
                    store.StartWaiting(cts, version);
                    if (!announced)
                    {
                        announced = true;
                        await Progress("waiting_blank");
                        host.ShowWaiting(version);
                    }
                    bool blank = await host.WaitForBlankAsync(cts.Token);
                    if (!store.StopWaiting(cts.Token) || !blank)
                    {
                        await store.CancelAck;
                        await GiveUp("cancelled", "Anulowano aktualizację.");
                        return;
                    }
                    continue;
                }
                if (await host.TryWritePendingAsync(version)) break;
                if (host.NothingShown) { await GiveUp("busy", "Minipc jest zajęty — aktualizacja przerwana."); return; }
            }

            await Progress("installing");   // terminalny
            await host.ExitAsync();
        }
        catch (Exception e)
        {
            AppLog.Write("Aktualizacja", $"Instalacja z Pilota: {e}");
            store.StopWaiting(cts.Token);
            try { host.Discard(); }
            catch (Exception inner) { AppLog.Write("Aktualizacja", $"Sprzątanie: {inner.Message}"); }
            await Failed("io_error", "Błąd aktualizacji (szczegóły w logu).");
            host.Release();
        }
    }

    /// <summary>Wysłanie z limitem czasu; błąd tylko w logu.</summary>
    private static Task Within(Func<Task> send)
    {
        async Task Safe()
        {
            try { await send(); }
            catch (Exception e) { AppLog.Write("Aktualizacja", $"Wysłanie do Pilota: {e.Message}"); }
        }
        return Task.WhenAny(Safe(), Task.Delay(SendTimeout));
    }

    private static string? Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Long(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var i) ? i : null;
}
