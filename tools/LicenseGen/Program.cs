using System.Security.Cryptography;
using System.Text;
using Cantio.Services;

// Narzędzie AUTORA — wystawia klucze licencyjne pulpitu organisty niewidomego.
//
// Klucz PRYWATNY nigdy nie leży w repozytorium (które jest publiczne). Mieszka
// w %USERPROFILE%\.cantio\license-signing.key i tylko stamtąd jest czytany. Gdyby wyciekł,
// każdy mógłby wystawiać klucze na dowolne nazwisko — czyli cała bariera („program mówi,
// czyj to klucz") przestałaby cokolwiek znaczyć.
//
// Użycie:
//   LicenseGen                       — pokazuje stan (i przy pierwszym uruchomieniu tworzy parę)
//   LicenseGen "Jan Kowalski"        — wypisuje gotowy klucz do wysłania mailem
//   LicenseGen --klucz-publiczny     — sam klucz publiczny (do wklejenia w LicenseKey.cs)
//   LicenseGen --sprawdz "KLUCZ"     — weryfikuje klucz kluczem publicznym z pliku
//   LicenseGen --klucz-wydan         — klucz WYDAŃ (podpis paczek Linux): tworzy przy pierwszym razie, pokazuje publiczny
//   LicenseGen --podpisz-paczke PLIK — zapisuje PLIK.sig (podpis kluczem wydań) i od razu go sprawdza
// Klucz wydań to OSOBNA para (%USERPROFILE%\.cantio\release-signing.key): wyciek jednego klucza nie psuje drugiego.

Console.OutputEncoding = Encoding.UTF8;

var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
var keyDir = Path.Combine(home, ".cantio");
var keyPath = Path.Combine(keyDir, "license-signing.key");
var releaseKeyPath = Path.Combine(keyDir, "release-signing.key");

try
{
    return Run(args);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"BŁĄD: {ex.Message}");
    return 2;
}

int Run(string[] argv)
{
    var command = argv.Length > 0 ? argv[0] : string.Empty;

    switch (command)
    {
        case "--pomoc" or "-h" or "--help":
            PrintUsage();
            return 0;

        case "--klucz-publiczny":
            if (!RequireKey(out var pubOnly)) return 1;
            PrintPublicKey(pubOnly);
            return 0;

        case "--sprawdz":
            if (argv.Length < 2) { Console.Error.WriteLine("Podaj klucz do sprawdzenia."); return 1; }
            if (!RequireKey(out var verifier)) return 1;
            return Verify(argv[1], ExportPublicKey(verifier)) ? 0 : 1;

        case "--klucz-wydan":
            return ReleaseKey();

        case "--podpisz-paczke":
            if (argv.Length < 2) { Console.Error.WriteLine("Podaj plik paczki."); return 1; }
            return SignPackage(argv[1]);

        case "":
            return Status();

        default:
            if (command.StartsWith("--"))
            {
                Console.Error.WriteLine($"Nieznane polecenie: {command}");
                PrintUsage();
                return 1;
            }
            return Issue(command);
    }
}

// ── Klucz prywatny ───────────────────────────────────────────────────────────

/// <summary>Wczytuje klucz autora; przy pierwszym uruchomieniu tworzy parę. NIGDY nie nadpisuje.</summary>
bool RequireKey(out ECDsa key)
{
    if (File.Exists(keyPath))
    {
        key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(File.ReadAllText(keyPath).Trim()), out _);
        return true;
    }

    Console.WriteLine("Nie ma jeszcze klucza podpisującego — tworzę nową parę.");
    key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    Directory.CreateDirectory(keyDir);
    File.WriteAllText(keyPath, Convert.ToBase64String(key.ExportPkcs8PrivateKey()));

    Console.WriteLine($"Klucz PRYWATNY zapisany: {keyPath}");
    Console.WriteLine("Zrób jego kopię w bezpiecznym miejscu (menedżer haseł, pendrive w szufladzie).");
    Console.WriteLine("Bez niego nie wystawisz ANI JEDNEGO nowego klucza dla już wydanej wersji programu,");
    Console.WriteLine("bo klucz publiczny jest wkompilowany w Cantio.");
    Console.WriteLine();
    PrintPublicKey(key);
    return true;
}

string ExportPublicKey(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

void PrintPublicKey(ECDsa key)
{
    Console.WriteLine("Klucz PUBLICZNY — wklej do Cantio.Core/Services/LicenseKey.cs, stała PublicKeyBase64:");
    Console.WriteLine();
    Console.WriteLine($"        \"{ExportPublicKey(key)}\";");
    Console.WriteLine();
}

// ── Polecenia ────────────────────────────────────────────────────────────────

int Status()
{
    if (File.Exists(keyPath))
    {
        Console.WriteLine($"Klucz podpisujący JEST: {keyPath}");
        Console.WriteLine("UWAGA: nowej pary nie tworzę — nadpisanie unieważniłoby wszystkie");
        Console.WriteLine("dotąd wystawione klucze licencyjne. Aby zrobić nową parę, usuń plik ręcznie.");
        Console.WriteLine();
        if (!RequireKey(out var key)) return 1;
        PrintPublicKey(key);
        PrintUsage();
        return 0;
    }

    if (!RequireKey(out _)) return 1;
    PrintUsage();
    return 0;
}

int Issue(string name)
{
    if (!RequireKey(out var key)) return 1;

    var issued = DateOnly.FromDateTime(DateTime.Now);
    var body = LicenseKey.BuildBody(name, issued, LicenseKey.ProductAccessibleDesk);
    var signature = key.SignData(body, HashAlgorithmName.SHA256);
    var licence = LicenseKey.Compose(body, signature);

    // Kontrola natychmiastowa: klucz, którego nie da się odczytać własnym kluczem publicznym,
    // nie ma prawa wyjść do użytkownika (a odesłanie go = telefon od niewidomego w niedzielę).
    if (!LicenseKey.TryParse(licence, ExportPublicKey(key), out var check) || check.Name != name.Trim())
    {
        Console.Error.WriteLine("BŁĄD: wystawiony klucz nie przechodzi własnej weryfikacji. Nic nie wysyłaj.");
        return 2;
    }

    Console.WriteLine($"Licencja dla: {check.Name}");
    Console.WriteLine($"Produkt:      {check.Product}");
    Console.WriteLine($"Wystawiono:   {check.IssuedAt:yyyy-MM-dd}");
    Console.WriteLine();
    Console.WriteLine("Klucz licencyjny (wklej do maila — w programie F9 w pulpicie niewidomego):");
    Console.WriteLine();
    Console.WriteLine(licence);
    Console.WriteLine();
    Console.WriteLine("Przy przepisywaniu ze słuchu myślniki i wielkość liter nie mają znaczenia,");
    Console.WriteLine("a litery I, L, O są równoważne cyfrom 1, 1 i 0.");
    return 0;
}

// ── Klucz wydań i podpis paczek Linux (etap 6a) ─────────────────────────────

/// <summary>Tworzy parę wydań tylko, gdy jej nie ma (NIGDY nie nadpisuje); pokazuje klucz publiczny do UpdateKey.cs.</summary>
int ReleaseKey()
{
    ECDsa key;
    if (File.Exists(releaseKeyPath)) { key = LoadReleaseKey(); Console.WriteLine($"Klucz wydań JEST: {releaseKeyPath} (nowej pary nie tworzę)."); }
    else
    {
        key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Directory.CreateDirectory(keyDir);
        File.WriteAllText(releaseKeyPath, Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
        Console.WriteLine($"Klucz PRYWATNY wydań zapisany: {releaseKeyPath}");
        Console.WriteLine("Zrób kopię na pendrive trzymany poza komputerem. Bez tego klucza minipc nie przyjmą");
        Console.WriteLine("już żadnej aktualizacji z pendrive'a ani z Pilota (zostanie tylko aktualizacja przez SSH).");
    }
    Console.WriteLine();
    Console.WriteLine("Klucz PUBLICZNY wydań — do Cantio.Core/Services/UpdateKey.cs, stała PublicKeyBase64:");
    Console.WriteLine();
    Console.WriteLine($"        \"{ExportPublicKey(key)}\";");
    return 0;
}

ECDsa LoadReleaseKey()
{
    var key = ECDsa.Create();
    key.ImportPkcs8PrivateKey(Convert.FromBase64String(File.ReadAllText(releaseKeyPath).Trim()), out _);
    return key;
}

int SignPackage(string package)
{
    if (!File.Exists(releaseKeyPath)) { Console.Error.WriteLine($"Brak klucza wydań ({releaseKeyPath}) — najpierw: LicenseGen --klucz-wydan"); return 1; }
    if (!File.Exists(package)) { Console.Error.WriteLine($"Brak pliku: {package}"); return 1; }
    using var key = LoadReleaseKey();
    byte[] hash;
    using (var fs = File.OpenRead(package)) hash = SHA256.HashData(fs);
    var sigPath = package + ".sig";
    File.WriteAllText(sigPath, Convert.ToBase64String(key.SignHash(hash)) + "\n"); // surowe r‖s (IEEE P1363), jak UpdatePackage
    // kontrola tym samym kodem, którym sprawdza minipc: podpis, który nie przechodzi, nie może wyjść
    var check = UpdatePackage.VerifySignature(package, sigPath, ExportPublicKey(key));
    if (check.Check != UpdateCheck.Ok) { File.Delete(sigPath); Console.Error.WriteLine($"BŁĄD: podpis nie przechodzi weryfikacji ({check.Message})."); return 2; }
    if (UpdateKey.PublicKeyBase64 != ExportPublicKey(key))
        Console.WriteLine("UWAGA: klucz publiczny w UpdateKey.cs jest inny niż ten klucz wydań — minipc tej paczki NIE przyjmie.");
    Console.WriteLine($"Podpis zapisany: {sigPath}");
    return 0;
}

bool Verify(string licence, string publicKeyBase64)
{
    if (LicenseKey.TryParse(licence, publicKeyBase64, out var info))
    {
        Console.WriteLine($"WAŻNY — {info.Name}, {info.Product}, {info.IssuedAt:yyyy-MM-dd}");
        return true;
    }
    Console.WriteLine("ODRZUCONY (zły podpis, uszkodzona treść albo klucz z innej pary).");
    return false;
}

void PrintUsage()
{
    Console.WriteLine("Użycie:");
    Console.WriteLine("  LicenseGen \"Jan Kowalski\"     — wystaw klucz licencyjny");
    Console.WriteLine("  LicenseGen --klucz-publiczny   — pokaż klucz publiczny do wklejenia w kod");
    Console.WriteLine("  LicenseGen --sprawdz \"KLUCZ\"   — sprawdź istniejący klucz");
    Console.WriteLine("  LicenseGen --klucz-wydan       — klucz wydań (podpis paczek Linux): utwórz/pokaż publiczny");
    Console.WriteLine("  LicenseGen --podpisz-paczke P  — podpisz paczkę Linux (zapisze P.sig)");
}
