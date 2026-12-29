namespace Cantio.Services;

/// <summary>
/// Dopasowanie tytułu OBCHODU (np. „Św. Dominika, prezbitera") do ISTNIEJĄCEGO zestawu
/// nazwanego po swojemu (np. „Dominik", „Teresa od Jezusa", „Jana Sarkandra").
///
/// PO CO: od „Przypnij tydzień" wspomnienie obowiązkowe dostaje WŁASNY zestaw pod nazwą obchodu.
/// Bez tego kroku organista, który od lat trzyma zestaw „Dominik", dostałby drugi — „Św. Dominika,
/// prezbitera" — i jego praca rozjechałaby się na dwa rekordy.
///
/// REGUŁY (przeniesione z <c>skrypty/scal_mszal_swieci.py</c>, gdzie ta sama miara scalała
/// formularze mszalne; tu są JEDNYM źródłem prawdy dla C#):
/// <list type="number">
/// <item>porównujemy RDZENIE (pierwsze <see cref="Stem"/> znaków) — polska deklinacja psuje
///       porównanie całych słów („Dominika" vs „Dominik", „Teresy" vs „Teresa");</item>
/// <item>tolerancja JEDNEJ litery na końcu rdzenia (końcówka fleksyjna) — zob.
///       <see cref="StemsMatch"/>;</item>
/// <item>słowa funkcyjne („św.", „prezbitera", „dziewicy"…) odsiane — tytuły liturgiczne różnią
///       się nimi swobodnie;</item>
/// <item>KIERUNEK POKRYCIA: tytuł obchodu pokrywa nazwę zestawu, nie odwrotnie i nie „ile
///       procent wspólnych". Bez tego „Jan Paweł II" zlałby się ze „Św. Jana Sarkandra"
///       przez jedno wspólne imię (błąd złapany przy scalaniu mszału);</item>
/// <item>dodatkowo GŁÓWNY rdzeń obchodu (pierwsze znaczące słowo tytułu) musi być w nazwie
///       zestawu — inaczej zestaw „Jezus" przejąłby obchód „Św. Teresy od Jezusa";</item>
/// <item>składanie polskich znaków przez <see cref="DatabaseService.FoldPolish"/> —
///       <c>CompareInfo</c> z <c>IgnoreNonSpace</c> nie wystarcza, bo „ł" nie jest w Unicode
///       znakiem diakrytycznym.</item>
/// <item>zestaw należy do obchodu, który opisuje NAJDOKŁADNIEJ (<see cref="Find"/>): po odsianiu
///       słów funkcyjnych „Narodzenie NMP" to samo „narodz", które pokrywa też „Narodzenie
///       Pańskie" — a 8 IX pokrywa w całości, więc 25 XII go nie dostaje.</item>
/// </list>
///
/// PRZY NIEJEDNOZNACZNOŚCI NIE ZGADUJEMY — <see cref="Find"/> zwraca <c>null</c> i listę
/// kandydatów; wołający zakłada nowy zestaw i loguje. Cudzy zestaw podstawiony pod obchód
/// wygląda poprawnie i jest dla użytkownika niewykrywalny, więc duplikat jest mniejszym złem.
///
/// Klasa jest CZYSTA (bez bazy, bez WPF).
/// </summary>
public static class CelebrationStems
{
    /// <summary>Ile pierwszych znaków słowa tworzy rdzeń.</summary>
    public const int Stem = 6;

    /// <summary>
    /// Słowa funkcyjne tytułów liturgicznych (po złożeniu polskich znaków, małymi literami).
    /// Lista pochodzi ze skryptu scalającego mszał; człony maryjne są tu z tego samego powodu
    /// co tam: „NMP Tuchowskiej" i „NMP Kodeńskiej" to RÓŻNE obchody, a wspólny człon zrównałby je.
    /// </summary>
    private static readonly HashSet<string> Stopwords = new(StringComparer.Ordinal)
    {
        "sw", "swietego", "swietej", "swietych", "bl", "blogoslawionego", "blogoslawionej",
        "blogoslawionych", "biskup", "biskupa", "biskupow", "prezbiter", "prezbitera",
        "prezbiterow", "dziewica", "dziewicy", "dziewic", "meczennik", "meczennika",
        "meczennicy", "meczennikow", "meczennica", "meczennicy", "zakonnik", "zakonnika",
        "zakonnicy", "zakonnica", "opat", "opata", "papiez", "papieza", "doktor", "doktora",
        "kosciol", "kosciola", "wspomnienie", "dowolne", "obowiazkowe", "swieto", "uroczystosc",
        "diakon", "diakona", "wdowa", "wdowy", "krol", "krola", "krolowa", "krolowej",
        "apostol", "apostola", "apostolow", "ewangelista", "ewangelisty", "pustelnik",
        "pustelnika", "misjonarz", "misjonarza", "zakonodawca", "zakonodawcy", "prorok",
        "proroka", "matka", "matki", "towarzysze", "towarzyszy", "towarzyszow",
        "oraz", "ze", "we", "na", "od", "jego", "jej", "ich", "pierwszych", "patrona",
        "patronki", "glownego", "glownej", "rodziny", "zakonu",
        // człony maryjne — różnicuje wyłącznie przydomek
        "najswietszej", "najswietszy", "najswietsza", "najswietszego", "najsw", "nmp",
        "maryi", "maryja", "maryjnej", "panny", "panna", "bozej", "boza",
    };

    /// <summary>
    /// Rdzenie znaczących słów tytułu, w kolejności występowania, bez powtórzeń.
    /// Fallback do rdzeni WSZYSTKICH słów, gdy po odsianiu nie zostaje nic — pusty zbiór
    /// dopasowałby się do wszystkiego.
    /// </summary>
    public static List<string> Stems(string? title)
    {
        var all = new List<string>();
        var significant = new List<string>();
        foreach (var w in Words(title))
        {
            // Dopisek „głównego patrona archidiecezji…" nie mówi, KOGO się obchodzi.
            if (significant.Count > 0 && (w.StartsWith("patron") || w.StartsWith("glown"))) break;
            var s = w switch
            {
                "boze" or "bozego" => "panski",   // „Boże Narodzenie" = „Narodzenie Pańskie"
                "pawel" => "pawla",               // ruchome „e": Paweł → Pawła
                "marek" => "marka",
                "jacek" => "jacka",
                _ => w.Length <= Stem ? w : w[..Stem],
            };
            if (!all.Contains(s)) all.Add(s);
            if (!Stopwords.Contains(w) && !significant.Contains(s)) significant.Add(s);
        }
        return significant.Count > 0 ? significant : all;
    }

    /// <summary>Słowa tytułu: polskie znaki złożone, wszystko poza [a-z0-9] jako separator, 1-znakowe odrzucone.</summary>
    private static IEnumerable<string> Words(string? title)
    {
        var folded = DatabaseService.FoldPolish(title);
        var word = new System.Text.StringBuilder();
        foreach (var ch in folded + " ")
        {
            if (char.IsAsciiLetterOrDigit(ch)) { word.Append(ch); continue; }
            if (word.Length > 1) yield return word.ToString();
            word.Clear();
        }
    }

    /// <summary>
    /// Czy dwa rdzenie to ten sam wyraz. Wspólny prefiks musi mieć co najmniej 3 znaki
    /// ORAZ sięgać krótszego rdzenia z tolerancją jednej litery — tyle właśnie zmienia
    /// deklinacja („domini"≡„domini", „teresa"≡„teresy", „regina"≡„reginy", „jan"≡„jana").
    /// <para>Świadomie NIE tolerujemy dwóch liter: „maria"/„marek" mają wspólne trzy i przy
    /// luźniejszym progu zlewałyby się w jeden obchód.</para>
    /// <para>Różnica długości najwyżej 2: „jan"/„jana" to jedno imię, „pio"/„piotra" — dwa.</para>
    /// </summary>
    public static bool StemsMatch(string a, string b)
    {
        int common = 0;
        while (common < a.Length && common < b.Length && a[common] == b[common]) common++;
        int shorter = Math.Min(a.Length, b.Length);
        if (a == b) return true;   // „II" jest za krótkie na próg trzech znaków
        return common >= 3 && common >= shorter - 1 && Math.Abs(a.Length - b.Length) <= 2;
    }

    /// <summary>
    /// Czy zestaw o nazwie <paramref name="setlistName"/> jest zestawem obchodu
    /// <paramref name="celebrationTitle"/> — pełne pokrycie rdzeni nazwy zestawu przez rdzenie
    /// tytułu obchodu PLUS obecność głównego rdzenia obchodu w nazwie zestawu.
    /// </summary>
    public static bool Covers(string? celebrationTitle, string? setlistName)
    {
        var cel = Stems(celebrationTitle);
        var name = Stems(setlistName);
        if (cel.Count == 0 || name.Count == 0) return false;
        if (!name.All(n => cel.Any(c => StemsMatch(c, n)))) return false;
        return name.Any(n => StemsMatch(cel[0], n));   // główne imię obchodu musi być w nazwie
    }

    /// <summary>Zestaw widziany przez tę klasę — wyłącznie identyfikator i nazwa.</summary>
    public readonly record struct Candidate(int Id, string Name);

    /// <param name="Match">jednoznacznie dopasowany zestaw albo <c>null</c></param>
    /// <param name="Candidates">wszystko, co pasowało (do logu przy niejednoznaczności)</param>
    public readonly record struct Result(Candidate? Match, IReadOnlyList<Candidate> Candidates)
    {
        public bool Ambiguous => Match == null && Candidates.Count > 1;
    }

    /// <summary>
    /// Szuka istniejącego zestawu obchodu. Nazwa DOKŁADNIE równa tytułowi obchodu (pl-PL,
    /// ignoreCase) wygrywa i nie jest niejednoznacznością — inaczej użytkownik mający „Dominik"
    /// obok „Św. Dominika, prezbitera" dostawałby przy każdym przypinaniu trzeci zestaw.
    /// </summary>
    /// <param name="year">obchody całego roku (<see cref="DiocesanCalendarService.WithOwnSetlist"/>) — zestaw
    /// pasujący dokładniej do obchodu z innego dnia („Jan Apostoł" przy „Św. Jana Chryzostoma") odpada</param>
    public static Result Find(
        Celebration celebration, IEnumerable<Candidate> candidates, IReadOnlyCollection<Celebration> year)
    {
        var celebrationTitle = celebration.Tytul;
        var list = candidates as IList<Candidate> ?? candidates.ToList();

        var exact = list.Where(c => DatabaseService.NameEquals(c.Name, celebrationTitle)).ToList();
        if (exact.Count > 0) return new Result(exact[0], exact);

        var hits = list.Where(c => Covers(celebrationTitle, c.Name) && BelongsToDay(c.Name)).ToList();
        // „Wincenty a Paulo" obok „Wincenty": wygrywa nazwa pełniej opisująca obchód; remis = nie zgadujemy.
        var best = hits.GroupBy(c => Unnamed(celebrationTitle, c.Name)).MinBy(g => g.Key)?.ToList() ?? hits;
        return new Result(best.Count == 1 ? best[0] : null, best);

        // Porównujemy DNI, nie tytuły: ten sam obchód bywa w kalendarzu pod dłuższym tytułem diecezjalnym.
        bool BelongsToDay(string name)
        {
            var fits = year.Append(celebration).Where(x => Covers(x.Tytul, name))
                .Select(x => (x.Data, Missing: Unnamed(x.Tytul, name))).ToList();
            int fewest = fits.Min(f => f.Missing);
            return fits.Any(f => f.Data == celebration.Data && f.Missing == fewest);
        }
    }

    /// <summary>Ile rdzeni tytułu obchodu NIE występuje w nazwie zestawu (0 = nazwa opisuje go w całości).</summary>
    private static int Unnamed(string celebrationTitle, string setlistName)
    {
        var name = Stems(setlistName);
        return Stems(celebrationTitle).Count(c => !name.Any(n => StemsMatch(c, n)));
    }
}
