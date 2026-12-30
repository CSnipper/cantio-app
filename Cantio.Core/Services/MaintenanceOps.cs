using System.Globalization;
using System.IO;
using System.IO.Compression;
using Cantio.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Cantio.Services;

/// <summary>
/// Operacje konserwacyjne na plikach danych — JEDNA implementacja dla dwóch wywołujących:
/// przycisku w zakładce USTAWIENIA i komendy z tabletu (<see cref="PilotMaintenance"/>).
///
/// <para><b>Różnica jest wyłącznie w tym, SKĄD bierze się ścieżka docelowa:</b> okno pyta
/// oknem dialogowym, tablet dostaje folder wymiany i nazwę z datą. Sama operacja jest ta sama
/// co do bajtu — dwie niezależne kopie tej samej operacji to układ, który w tym projekcie już
/// raz zgubił dane (dwie listy pól przy zapisie zestawu, v1.6).</para>
///
/// <para>Klasa jest czysto plikowa i nie zna ani WPF, ani protokołu: postęp zgłasza przez
/// callback, błędy przez wyjątki. Decyzję „co zrobić z błędem" podejmuje wywołujący
/// (okno pokaże dialog, protokół wyśle <c>maintenance_progress</c> ze stanem niepowodzenia).</para>
/// </summary>
public static class MaintenanceOps
{
    /// <summary>Nazwa kopii zapasowej z datą i godziną. Sekundy są, bo tablet nie widzi kolizji nazw.</summary>
    public static string BackupFileName(DateTime now) =>
        "cantio_backup_" + now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".db";

    /// <summary>Nazwa archiwum eksportu z datą i godziną.</summary>
    public static string ExportFileName(DateTime now) =>
        "cantio_export_" + now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".zip";

    /// <summary>
    /// Kopia pliku bazy pod wskazaną ścieżkę. Źródło bierzemy z <see cref="AppPaths.DbPath"/>,
    /// więc harness (chodzący po kopii bazy użytkownika) kopiuje SWOJĄ bazę, nie prawdziwą.
    /// </summary>
    public static void BackupDatabase(string destPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        if (!File.Exists(AppPaths.DbPath)) throw new FileNotFoundException("Brak pliku bazy", AppPaths.DbPath);
        if (File.Exists(destPath)) File.Delete(destPath);

        // API backupu SQLite zamiast File.Copy: żywa baza ma część danych w pliku WAL i bywa
        // zapisywana w trakcie kopiowania — kopia samego .db jest wtedy niespójna albo niepełna.
        // Pooling=False, żeby żaden z plików nie został zablokowany po zakończeniu.
        using var src = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = AppPaths.DbPath, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        using var dst = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = destPath, Pooling = false }.ToString());
        try
        {
            src.Open();
            dst.Open();
            src.BackupDatabase(dst);
        }
        catch
        {
            // Pusty/częściowy plik wyglądałby jak kopia zapasowa — zostawiamy tylko brak pliku.
            dst.Close();
            try { File.Delete(destPath); } catch { /* best-effort: nie zasłaniamy oryginalnego wyjątku */ }
            throw;
        }
    }

    /// <summary>
    /// Archiwum ZIP: baza jako <c>cantio.db</c> + cały katalog <c>images</c>. Dokładnie ten sam
    /// układ wpisów, co eksport z okna — inaczej archiwum z tabletu nie dałoby się zaimportować
    /// przyciskiem w oknie (i odwrotnie).
    /// </summary>
    /// <param name="progress">
    /// Postęp 0–100. Wołany po dołożeniu bazy i po każdym obrazku; <c>null</c> = nikogo to nie
    /// interesuje (przycisk w oknie).
    /// </param>
    public static void ExportZip(string destPath, Action<int>? progress = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        if (File.Exists(destPath)) File.Delete(destPath);

        var images = Directory.Exists(AppPaths.ImagesFolder)
            ? Directory.EnumerateFiles(AppPaths.ImagesFolder).ToArray()
            : [];

        // Do archiwum idzie spójna kopia bazy, nie żywy plik. Plik pośredni leży obok archiwum
        // (nie w %TEMP%) i znika w finally.
        var snapshot = destPath + ".db-tmp";
        try
        {
            BackupDatabase(snapshot);

            using var zip = ZipFile.Open(destPath, ZipArchiveMode.Create);
            zip.CreateEntryFromFile(snapshot, "cantio.db");
            progress?.Invoke(images.Length == 0 ? 100 : 5);

            for (int i = 0; i < images.Length; i++)
            {
                zip.CreateEntryFromFile(images[i], "images/" + Path.GetFileName(images[i]));
                // 5..100 — baza to pierwsze 5%, reszta rozłożona po obrazkach.
                progress?.Invoke(5 + (int)((i + 1) * 95L / images.Length));
            }
        }
        finally
        {
            if (File.Exists(snapshot)) File.Delete(snapshot);
        }
    }

    /// <summary>
    /// Ponowny import wbudowanych psalmów responsoryjnych — ta sama metoda, którą woła przycisk
    /// „Importuj psalmy" w oknie. <c>-1</c> = w bazie nie ma kategorii „Psalmy responsoryjne"
    /// (okno pokazuje wtedy ostrzeżenie, protokół zgłasza niepowodzenie).
    /// </summary>
    public static Task<int> ImportPsalmsAsync(DatabaseService db) => db.ImportPsalmySeedAsync();

    // ─────────────────────────────────────────────────────────────────────
    //  Etap 4B — operacje NIEODWRACALNE i importy pieśni
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>Nagłówek pliku bazy SQLite: 15 znaków ASCII + bajt zerowy (pierwsze 16 bajtów pliku).</summary>
    private static readonly byte[] SqliteMagic =
        [0x53, 0x51, 0x4C, 0x69, 0x74, 0x65, 0x20, 0x66, 0x6F, 0x72, 0x6D, 0x61, 0x74, 0x20, 0x33, 0x00];

    /// <summary>
    /// Czy <paramref name="path"/> jest naprawdę bazą SQLite (nagłówek <c>SQLite format 3</c>).
    ///
    /// <para><b>Bez tego sprawdzenia zdalne przywrócenie bazy jest bronią.</b> Podmiana pliku
    /// bazy na śmieć (pomyłkowy JPEG, ucięty transfer, plik z innego programu) daje Cantio,
    /// które nie wstaje — a przy mini PC w zakrystii nie ma klawiatury, żeby to odkręcić.
    /// Dlatego sprawdzamy PRZED nadpisaniem działającej bazy parafii, a nie po.</para>
    ///
    /// <para>Sprawdzamy nagłówek, nie całą strukturę: plik z poprawnym nagłówkiem, a uszkodzoną
    /// zawartością i tak przepadnie na migracji, ale wtedy działa już zwykła kopia zapasowa.
    /// Chodzi o odsianie pomyłki, nie o walidację formatu.</para>
    /// </summary>
    public static bool LooksLikeSqliteDatabase(string path)
    {
        try
        {
            // ReadWrite: kontrolujemy też OTWARTĄ bazę programu (liczby w pytaniu przed przywróceniem).
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return HasSqliteHeader(fs);
        }
        catch { return false; }
    }

    private static bool HasSqliteHeader(Stream s)
    {
        Span<byte> head = stackalloc byte[16];
        int read = s.ReadAtLeast(head, 16, throwOnEndOfStream: false);
        return read == 16 && head.SequenceEqual(SqliteMagic);
    }

    /// <param name="Problem">null = cała, czytelna baza Cantio nie nowsza niż program; inaczej kod dla <c>maintenance_progress</c>.</param>
    /// <param name="HasDatabase">false tylko dla archiwum bez <c>cantio.db</c>.</param>
    public readonly record struct DatabaseCheck(string? Problem, int Songs = 0, int Setlists = 0, bool HasDatabase = true);

    /// <summary>
    /// Pełniejsza kontrola niż sam nagłówek, przed zastąpieniem bazy parafii: <c>quick_check</c>, tabele Cantio,
    /// historia migracji (bez niej albo z nowszą program nie wstałby po podmianie), żadnych wyzwalaczy ani widoków
    /// (Cantio ich nie ma, a obcy wyzwalacz działałby dalej w bazie parafii). Przy okazji liczy zawartość.
    /// </summary>
    public static DatabaseCheck CheckDatabase(string path)
    {
        var bad = new DatabaseCheck(PilotMaintenance.MessageNotADatabase);
        if (!LooksLikeSqliteDatabase(path)) return bad;
        try
        {
            using var con = OpenPlain(path);
            if (Query(con, "PRAGMA quick_check").FirstOrDefault() != "ok") return bad;
            var tables = Query(con, "SELECT name FROM sqlite_master WHERE type='table'");
            if (new[] { "Songs", "Settings", "__EFMigrationsHistory" }.Except(tables).Any()) return bad;
            if (Query(con, "SELECT name FROM sqlite_master WHERE type IN ('trigger','view')").Count > 0) return bad;
            var applied = Query(con, "SELECT MigrationId FROM __EFMigrationsHistory");
            if (applied.Count == 0) return bad;
            using (var ctx = new CantioDbContext())
                if (applied.Except(ctx.Database.GetMigrations()).Any()) return new DatabaseCheck(PilotMaintenance.MessageDatabaseTooNew);
            int Count(string table) => tables.Contains(table)
                ? int.Parse(Query(con, $"SELECT COUNT(*) FROM {table}")[0], CultureInfo.InvariantCulture) : 0;
            return new DatabaseCheck(null, Count("Songs"), Count("Setlists"));
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { return bad; }
    }

    /// <summary>Baza OpenLP cała i z tabelą pieśni — inaczej importer zdążyłby założyć kategorie, zanim padnie.</summary>
    private static void EnsureReadableOpenLp(string path)
    {
        using var con = OpenPlain(path, Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly);
        if (Query(con, "PRAGMA quick_check").FirstOrDefault() != "ok"
            || Query(con, "SELECT name FROM sqlite_master WHERE type='table' AND name='songs'").Count == 0)   // widok mógłby się nie skończyć
            throw new InvalidDataException(PilotMaintenance.MessageNotADatabase);
        Query(con, "SELECT title, lyrics FROM songs LIMIT 0");
    }

    private static Microsoft.Data.Sqlite.SqliteConnection OpenPlain(string path,
        Microsoft.Data.Sqlite.SqliteOpenMode mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite)
    {
        var con = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = path, Mode = mode, Pooling = false }.ToString());
        con.Open();
        return con;
    }

    private static List<string> Query(Microsoft.Data.Sqlite.SqliteConnection con, string sql)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? "");
        return rows;
    }

    /// <summary>
    /// Podmiana pliku bazy. Wywołujący MUSI wcześniej sprawdzić <see cref="LooksLikeSqliteDatabase"/>
    /// i zrobić kopię zapasową — ta metoda tylko kopiuje.
    ///
    /// <para>Pula połączeń SQLite trzyma plik bazy otwarty także po zamknięciu kontekstu; bez
    /// <c>ClearAllPools</c> nadpisanie potrafi paść na blokadzie pliku. Po podmianie i tak
    /// następuje restart, więc czyszczenie puli niczemu nie szkodzi.</para>
    /// </summary>
    public static void RestoreDatabase(string sourcePath)
    {
        if (!DeferRestore) Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        // Najpierw plik tymczasowy obok bazy i dopiero podmiana: nieudane kopiowanie nie zostawia ściętej bazy.
        // Tożsamość ustalana na tym pliku — źródło użytkownika zostaje bez zmian.
        var db = AppPaths.DbPath;
        var tmp = db + ".restore.tmp";
        try
        {
            DeleteWithJournals(tmp);   // dziennik po przerwanej próbie nie może trafić na nową kopię
            CopyDurable(sourcePath, tmp);
            BaseIdentity.Adopt(tmp, db);
            if (DeferRestore)
            {
                // Przywrócenie odroczone (Linux): ClearAllPools zamyka tylko bezczynne połączenia, a transakcja w toku
                // zostawiłaby dziennik ze stronami starej bazy obok nowej. Podmiana przy następnym starcie, przed otwarciem bazy.
                File.Move(tmp, PendingRestorePath(), overwrite: true);
                return;
            }
            DeleteJournals(db);   // PRZED podmianą: SQLite odtworzyłby dzienniki starej bazy na nowej
            File.Move(tmp, db, overwrite: true);
        }
        finally { try { DeleteWithJournals(tmp); } catch { } }
    }

    private static void DeleteJournals(string db)
    {
        foreach (var s in new[] { "-wal", "-shm", "-journal" }) File.Delete(db + s);
    }

    private static void DeleteWithJournals(string db)
    {
        File.Delete(db);
        DeleteJournals(db);
    }

    /// <summary>true = <see cref="RestoreDatabase"/> tylko zapisuje <c>cantio.db.restore-pending</c> (podmiana w <see cref="ApplyPendingRestore"/>). WPF: false.</summary>
    public static bool DeferRestore { get; set; }

    private static string PendingRestorePath() => AppPaths.DbPath + ".restore-pending";

    /// <summary>Kopia z wymuszonym zapisem na dysk, żeby nagłe wyłączenie nie zostawiło ściętego pliku pod docelową nazwą.</summary>
    private static void CopyDurable(string source, string target)
    {
        var tmp = target + ".part";
        try
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(true);
            }
            File.Move(tmp, target, overwrite: true);
        }
        catch { try { File.Delete(tmp); } catch { } throw; }
    }

    /// <summary>
    /// Start programu, PRZED pierwszym otwarciem bazy (i po kopii startowej, która zabezpiecza stan sprzed podmiany):
    /// podmienia bazę na <c>.restore-pending</c> i kasuje dzienniki starej bazy. Zwraca null (nic do roboty),
    /// "ok" albo tekst błędu (plik oczekujący nie jest bazą SQLite = usunięty, baza nietknięta).
    /// </summary>
    public static string? ApplyPendingRestore(string dbPath)
    {
        var pending = dbPath + ".restore-pending";
        if (!File.Exists(pending)) return null;
        try
        {
            if (!LooksLikeSqliteDatabase(pending)) { File.Delete(pending); return "Oczekujące przywrócenie bazy odrzucone: plik nie jest bazą SQLite."; }
            // Nieudane nie blokuje: dostęp z chwili przywracania jest już w pliku.
            try { BaseIdentity.AdoptAccess(pending, dbPath); }
            catch (Exception ex) { AppLog.Write("BaseIdentity", $"Dostęp telefonów przed podmianą: {ex.GetType().Name}"); }
            DeleteJournals(dbPath);
            File.Move(pending, dbPath, overwrite: true);
            return "ok";
        }
        catch (Exception ex) { return $"Oczekujące przywrócenie bazy nie powiodło się: {ex.Message}"; }
    }

    /// <summary>Wpis archiwum, który wychodzi poza katalog docelowy — import jest wtedy ODRZUCANY w całości.</summary>
    public class UnsafeZipEntryException(string entryName)
        : IOException("zip_entry_outside_target: " + entryName)
    {
        public string EntryName { get; } = entryName;
    }

    /// <summary>
    /// Wpis <c>cantio.db</c> w archiwum nie jest bazą SQLite. Dziedziczy po <see cref="UnsafeZipEntryException"/>,
    /// żeby istniejąca obsługa w oknie (łapie ten typ) odrzuciła import przed jakimkolwiek zapisem.
    /// </summary>
    public sealed class NotADatabaseEntryException(string entryName) : UnsafeZipEntryException(entryName)
    {
        public override string Message => "zip_entry_not_a_database: " + EntryName;
    }

    /// <summary>
    /// Ścieżka, pod którą wolno rozpakować wpis archiwum, albo <c>null</c>, gdy wpis wychodzi
    /// POZA katalog docelowy.
    ///
    /// <para><b>To jest łata na „zip slip".</b> Do v1.69 import archiwum liczył
    /// <c>Path.Combine(katalog, entry.FullName)</c> i rozpakowywał wynik bez sprawdzenia —
    /// wpis nazwany <c>..\..\cokolwiek</c> zapisywał plik POZA katalogiem danych aplikacji.
    /// Dopóki archiwum wybierał człowiek w oknie, była to dziura teoretyczna; od etapu 4B
    /// archiwum pochodzi z folderu, do którego pliki wkłada ktokolwiek.</para>
    ///
    /// <para>Porównujemy ZNORMALIZOWANE ścieżki (<c>GetFullPath</c> zjada <c>..</c> i kropki),
    /// z separatorem na końcu katalogu — inaczej <c>C:\Dane\Cantio-obce</c> przeszłoby jako
    /// „zaczyna się od <c>C:\Dane\Cantio</c>". Nazwa jest ODRZUCANA, nie okrajana do samego
    /// pliku: okrojenie zapisuje cudzą zawartość pod nazwą, której nikt nie wybierał.</para>
    /// </summary>
    public static string? SafeExtractPath(string destRoot, string entryFullName)
    {
        if (string.IsNullOrWhiteSpace(entryFullName)) return null;
        if (entryFullName.Contains(':')) return null;   // dwukropek = strumień NTFS: `cantio.db::$DATA` podmienia bazę, a nie omija kontroli

        var root = Path.GetFullPath(destRoot);
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        string full;
        try
        {
            var relative = entryFullName.Replace('/', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(relative)) return null;   // `\cokolwiek`, `C:\cokolwiek`
            full = Path.GetFullPath(Path.Combine(root, relative));
        }
        catch { return null; }

        return full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    /// <summary>Suma rozmiarów po rozpakowaniu, powyżej której archiwum jest odrzucane („bomba ZIP”).</summary>
    public static long MaxUnpackedBytes { get; set; } = 4L << 30;

    /// <summary>
    /// Archiwum odrzucone z innego powodu niż zły wpis; kod powodu w <see cref="UnsafeZipEntryException.EntryName"/>:
    /// <c>zip_too_large</c>, <c>zip_no_space</c> albo <c>database_too_new</c>.
    /// </summary>
    public sealed class ZipRefusedException(string reason) : UnsafeZipEntryException(reason);

    /// <summary>
    /// Kontrola WSZYSTKICH wpisów bez zapisywania czegokolwiek: przyjmujemy wyłącznie <c>cantio.db</c> i <c>images/**</c>
    /// (dokładnie to, co pakuje <see cref="ExportZip"/>). Jeden zły wpis odrzuca całe archiwum.
    /// </summary>
    private static List<(ZipArchiveEntry Entry, string Path)> PlanZip(ZipArchive zip, string root)
    {
        var planned = new List<(ZipArchiveEntry Entry, string Path)>();
        // Plik, który import faktycznie nadpisuje (nie AppPaths.DbPath: przy DbPathOverride to inny plik).
        var dbTarget = Path.GetFullPath(Path.Combine(root, "cantio.db"));
        var images = Path.GetFullPath(Path.Combine(root, "images")) + Path.DirectorySeparatorChar;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        // Najpierw wpisy wychodzące poza katalog, w całym archiwum: to one mają trafić do komunikatu.
        foreach (var entry in zip.Entries)
            if (SafeExtractPath(root, entry.FullName) is null) throw new UnsafeZipEntryException(entry.FullName);
        foreach (var entry in zip.Entries)
        {
            var dest = SafeExtractPath(root, entry.FullName)!;
            if (entry.Name.Length == 0) continue;           // sam katalog — nie ma czego zapisywać
            // Dwa wpisy na ten sam plik: drugi po cichu nadpisałby pierwszy (np. sprawdzony).
            if (!seen.Add(dest)) throw new UnsafeZipEntryException(entry.FullName);
            // Decyduje ZNORMALIZOWANA ścieżka docelowa, nie nazwa wpisu (`./cantio.db`, `x/../cantio.db`).
            bool isDb = string.Equals(dest, dbTarget, StringComparison.OrdinalIgnoreCase);
            if (!isDb && !dest.StartsWith(images, StringComparison.OrdinalIgnoreCase)) throw new UnsafeZipEntryException(entry.FullName);
            // Śmieć w miejscu bazy parafii = Cantio, które nie wstaje: sprawdzamy nagłówek PRZED zapisem.
            if (isDb)
            {
                using var es = entry.Open();
                if (!HasSqliteHeader(es)) throw new NotADatabaseEntryException(entry.FullName);
            }
            // Większy z rozmiarów w nagłówku: wpis bez kompresji mógłby zadeklarować mniej, niż naprawdę zajmuje.
            total += Math.Max(entry.Length, entry.CompressedLength);
            if (entry.Length < 0 || total > MaxUnpackedBytes) throw new ZipRefusedException("zip_too_large");
            planned.Add((entry, dest));
        }
        if (total > new DriveInfo(Path.GetFullPath(root)).AvailableFreeSpace - (100L << 20))
            throw new ZipRefusedException("zip_no_space");
        return planned;
    }

    private static bool IsDatabaseTarget((ZipArchiveEntry Entry, string Path) p, string root) =>
        string.Equals(p.Path, Path.GetFullPath(Path.Combine(root, "cantio.db")), StringComparison.OrdinalIgnoreCase);

    /// <summary>Kontrola archiwum z bazą w środku, zanim cokolwiek zostanie zmienione. Rzuca jak <see cref="ImportZip"/>.</summary>
    public static DatabaseCheck CheckArchive(string zipPath)
    {
        var root = AppPaths.Root;
        Directory.CreateDirectory(root);
        using var zip = ZipFile.OpenRead(zipPath);
        var db = PlanZip(zip, root).FirstOrDefault(p => IsDatabaseTarget(p, root)).Entry;
        if (db is null) return new DatabaseCheck(null, HasDatabase: false);
        var tmp = Path.Combine(root, "cantio.db.check.tmp");
        try
        {
            DeleteWithJournals(tmp);
            db.ExtractToFile(tmp);
            return CheckDatabase(tmp);
        }
        finally { try { DeleteWithJournals(tmp); } catch { } }
    }

    /// <summary>
    /// Rozpakowanie archiwum do katalogu danych aplikacji — ta sama operacja, co przycisk
    /// „Importuj archiwum" w oknie i komenda <c>maintenance_run {op:"import_zip"}</c> z tabletu.
    ///
    /// <para><b>Dwa przebiegi, nie jeden.</b> Najpierw SPRAWDZAMY wszystkie wpisy (<see cref="PlanZip"/>), dopiero potem
    /// rozpakowujemy. Baza idzie przez plik tymczasowy i podmienia się NA KOŃCU, po obrazkach; przy
    /// <see cref="DeferRestore"/> dopiero przy następnym starcie, jak przywracanie.</para>
    /// </summary>
    public static void ImportZip(string sourcePath, Action<int>? progress = null)
    {
        var root = AppPaths.Root;
        Directory.CreateDirectory(root);

        using var zip = ZipFile.OpenRead(sourcePath);
        var planned = PlanZip(zip, root);

        // Pula trzyma plik bazy otwarty także po zamknięciu kontekstu — bez tego nadpisanie pada na blokadzie.
        if (!DeferRestore) Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        // Baza z archiwum: sprawdzona i z ustaloną tożsamością, zanim cokolwiek zostanie zapisane.
        var db = planned.FirstOrDefault(p => IsDatabaseTarget(p, root));
        var dbTmp = Path.GetFullPath(Path.Combine(root, "cantio.db")) + ".import.tmp";
        try
        {
            if (db.Entry != null)
            {
                DeleteWithJournals(dbTmp);
                db.Entry.ExtractToFile(dbTmp);
                if (CheckDatabase(dbTmp).Problem is { } problem)
                    throw problem == PilotMaintenance.MessageDatabaseTooNew
                        ? new ZipRefusedException(problem) : new NotADatabaseEntryException(db.Entry.FullName);
                BaseIdentity.Adopt(dbTmp, AppPaths.DbPath);
                using var flush = new FileStream(dbTmp, FileMode.Open, FileAccess.ReadWrite);
                flush.Flush(true);   // jak CopyDurable: zanik prądu po podmianie nie zostawia ściętej bazy
            }

            // Przebieg 2 — zapis.
            for (int i = 0; i < planned.Count; i++)
            {
                var (entry, dest) = planned[i];
                if (entry != db.Entry)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    entry.ExtractToFile(dest, overwrite: true);
                }
                progress?.Invoke((int)((i + 1) * 100L / planned.Count));
            }

            if (db.Entry != null)
            {
                BaseIdentity.AdoptAccess(dbTmp, AppPaths.DbPath);   // rozpakowanie obrazków trwa, telefon mógł zostać odpięty
                if (DeferRestore) File.Move(dbTmp, PendingRestorePath(), overwrite: true);
                else
                {
                    DeleteJournals(db.Path);
                    File.Move(dbTmp, db.Path, overwrite: true);
                }
            }
        }
        finally { try { DeleteWithJournals(dbTmp); } catch { } }
        if (planned.Count == 0) progress?.Invoke(100);
    }

    /// <summary>
    /// Wyczyszczenie danych — ta sama metoda, którą woła przycisk „Wyczyść bazę" w oknie.
    /// Kopię zapasową robi WYWOŁUJĄCY (zob. <see cref="PilotMaintenance"/>), bo to on wie,
    /// dokąd ma trafić.
    /// </summary>
    public static Task ClearDatabaseAsync(DatabaseService db) => db.ClearAllDataAsync();

    // ─── Import pieśni ───────────────────────────────────────────────────

    /// <summary>Formaty importu pieśni dostępne Z TABLETU (plikowe; import KATALOGU zostaje przy oknie).</summary>
    public enum SongImportFormat { OpenLpSqlite, OpenLpXml, OpenSong, Osz }

    /// <summary>Nazwa formatu z protokołu → format. <c>null</c> = nazwa nieznana (odmowa w acku).</summary>
    public static SongImportFormat? ParseSongFormat(string? name) => name switch
    {
        "openlp_sqlite" => SongImportFormat.OpenLpSqlite,
        "openlp_xml"    => SongImportFormat.OpenLpXml,
        "opensong"      => SongImportFormat.OpenSong,
        "osz"           => SongImportFormat.Osz,
        _               => null
    };

    /// <summary>
    /// Wynik importu w JEDNYM kształcie dla wszystkich formatów. <paramref name="Setlists"/>
    /// dotyczy wyłącznie OSZ (tam jednostką importu jest ZESTAW, nie pieśń).
    /// </summary>
    public readonly record struct SongImportOutcome(int Imported, int Skipped, int Errors, int Setlists);

    /// <summary>
    /// Import pieśni z pliku — jedno wejście dla czterech formatów.
    ///
    /// <para>Importery istnieją od v1.0 i mają własne raportowanie postępu
    /// (<c>ImportAsync(db, options, progress)</c>); tu je tylko przeliczamy na procenty dla
    /// <c>maintenance_progress</c>. Drugi mechanizm postępu byłby dokładnie tym, czego etap 4A
    /// miał NIE powtarzać.</para>
    ///
    /// <para>OSZ idzie osobną ścieżką, bo <see cref="Import.OszImporter"/> importuje ZESTAWY
    /// (i przy okazji brakujące pieśni), a nie bibliotekę — ma inny interfejs i inny wynik.</para>
    /// </summary>
    public static async Task<SongImportOutcome> ImportSongsAsync(
        DatabaseService db, string path, SongImportFormat format,
        Import.ImportOptions options, Action<int>? progress = null,
        List<string>? errorMessages = null, string? oszGroup = null)
    {
        var reporter = progress is null && errorMessages is null ? null : new InlineProgress(p =>
        {
            if (p.IsError) errorMessages?.Add(p.Message);
            if (p.Total > 0) progress?.Invoke(Math.Clamp((int)(p.Current * 100L / p.Total), 0, 100));
        });

        if (format == SongImportFormat.OpenLpSqlite) EnsureReadableOpenLp(path);

        if (format == SongImportFormat.Osz)
        {
            var osz = await new Import.OszImporter(db, oszGroup).ImportFilesAsync([path], reporter);
            return new SongImportOutcome(0, 0, osz.Errors.Count, osz.ImportedSetlists);
        }

        var importer = Import.ImporterFactory.Create(format switch
        {
            SongImportFormat.OpenLpSqlite => Import.ImportFormat.OpenLPSqlite,
            SongImportFormat.OpenLpXml    => Import.ImportFormat.OpenLPXml,
            _                             => Import.ImportFormat.OpenSongXml
        }, path);

        var result = await importer.ImportAsync(db, options, reporter);
        return new SongImportOutcome(result.Imported, result.Skipped, result.Errors, 0);
    }

    /// <summary>Bez <see cref="Progress{T}"/>: tamten dostarcza z opóźnieniem i lista błędów byłaby niepełna po imporcie.</summary>
    private sealed class InlineProgress(Action<Import.ImportProgress> report) : IProgress<Import.ImportProgress>
    {
        public void Report(Import.ImportProgress value) => report(value);
    }
}
