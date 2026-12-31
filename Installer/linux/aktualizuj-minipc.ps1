<#
.SYNOPSIS
    Aktualizacja Cantio na minipc (Linux) z Windowsa przez SSH.
.DESCRIPTION
    dotnet publish (linux-x64, self-contained) -> tar.gz -> scp -> rozpakowanie do ~/cantio.new
    -> zatrzymanie petli i programu -> cantio-aktualizuj.sh z nowej paczki (kopia bazy, zamiana
    ~/cantio, stary w ~/cantio.old, 2 minuty proby z powrotem) -> uruchomienie petli
    -> sprawdzenie, ze program wstal z nowego katalogu.
    Wszystko na koncie uzytkownika (bez sudo, /opt nietkniete). Bez hasel: logowanie kluczem SSH
    albo haslo wpisuje czlowiek. Blad = stop; ~/cantio zostaje nietkniete, dopoki nowa wersja nie
    rozpakowala sie w calosci i suma kontrolna sie zgadza.
    PIERWSZA INSTALACJA: powstaje tez Cantio.Linux-instalacja.tar.gz (z install.sh i cantio-tryb). Rozpakuj ja
    JAKO ROOT do /root/cantio-install (tar --no-same-permissions: tar z Windows zapisuje tryby 666/777)
    i uruchom stamtad: bash ./install.sh. Paczka aktualizacyjna
    install.sh ani cantio-tryb NIE zawiera (skrypt uruchamiany jako root nie moze lezec w katalogu uzytkownika).
.PARAMETER Adres      Adres IP lub nazwa minipc.
.PARAMETER Baza       Opcjonalnie: plik cantio.db do wgrania (program zatrzymany, kopia dotychczasowej bazy w kopie-przed-aktualizacja).
.PARAMETER Uzytkownik Konto na minipc (domyslnie cantio).
.PARAMETER Wyjscie    Katalog na paczki i publish (domyslnie artifacts\linux w repo, poza gitem).
.PARAMETER Sucho      Tylko buduje paczki i WYPISUJE polecenia ssh/scp zamiast je wykonac.
.PARAMETER Podpisz    Podpisuje paczke kluczem wydan (tylko przy wydaniu; brak klucza = blad). Bez podpisu
                      paczka nie nadaje sie na pendrive; wgranie przez SSH dziala.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Adres,
    [string]$Baza,
    [string]$Uzytkownik = 'cantio',
    [string]$Wyjscie,
    [switch]$Sucho,
    [switch]$Podpisz
)
$ErrorActionPreference = 'Stop'

if ($Adres -notmatch '^[A-Za-z0-9][A-Za-z0-9._:-]*$') { throw "Nieprawidlowy adres: $Adres" }
if ($Uzytkownik -notmatch '^[a-z_][a-z0-9_-]*$') { throw "Nieprawidlowy uzytkownik: $Uzytkownik" }
if ($Baza) {
    if (-not (Test-Path -LiteralPath $Baza -PathType Leaf)) { throw "Brak pliku bazy: $Baza" }
    $Baza = (Resolve-Path -LiteralPath $Baza).Path
}

$kluczWydan = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.cantio\release-signing.key'
if ($Podpisz -and -not (Test-Path -LiteralPath $kluczWydan)) { throw "Brak klucza wydan: $kluczWydan (-Podpisz)" }

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $Wyjscie) { $Wyjscie = Join-Path $repo 'artifacts\linux' }
$pub = Join-Path $Wyjscie 'publish'
# numer wersji = numer wydania (jeden dla Windows i Linuksa); w nazwie paczki i w manifescie (aktualizacja z pendrive'a)
$wersja = if ((Get-Content -Raw (Join-Path $repo 'Cantio.Linux\Cantio.Linux.csproj')) -match '<Version>([^<]+)</Version>') { $Matches[1] } else { throw 'Brak <Version> w Cantio.Linux.csproj' }
$paczka = Join-Path $Wyjscie "Cantio.Linux-$wersja-linux-x64.tar.gz"
$paczkaInst = Join-Path $Wyjscie 'Cantio.Linux-instalacja.tar.gz'
$cel = "$Uzytkownik@$Adres"

function Uruchom([string]$Exe, [string[]]$Argumenty, [string]$Wejscie) {
    if ($Sucho) {
        $tekst = "[sucho] $Exe " + (($Argumenty | ForEach-Object { if ($_ -match '[\s"]') { '"' + $_ + '"' } else { $_ } }) -join ' ')
        if ($Wejscie) { $tekst += "   <<< skrypt zdalny (ponizej)`n$Wejscie" }
        Write-Host $tekst
        return
    }
    if ($Wejscie) { $Wejscie | & $Exe @Argumenty } else { & $Exe @Argumenty }
    if ($LASTEXITCODE -ne 0) { throw "$Exe zakonczyl sie kodem $LASTEXITCODE - przerywam (zob. komunikaty powyzej; ~/cantio zmienione tylko po komunikacie 'Zamieniono')" }
}

# 1. publish + paczki
if (Test-Path -LiteralPath $Wyjscie) {
    Remove-Item -LiteralPath $pub, $paczkaInst -Recurse -Force -ErrorAction SilentlyContinue
    Get-ChildItem -LiteralPath $Wyjscie -Filter 'Cantio.Linux-*linux-x64.tar.gz*' | Remove-Item -Force
}
New-Item -ItemType Directory -Force -Path $pub | Out-Null
Write-Host '== dotnet publish (linux-x64, self-contained) =='
& dotnet publish (Join-Path $repo 'Cantio.Linux\Cantio.Linux.csproj') -c Release -r linux-x64 --self-contained true -o $pub --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish nie powiodl sie' }
if (-not (Test-Path (Join-Path $pub 'Cantio.Linux'))) { throw 'publish nie dal pliku Cantio.Linux' }
$utf8 = New-Object Text.UTF8Encoding $false
# skrypty do paczki z koncami linii LF (git na Windowsie moze dac CRLF)
foreach ($n in 'cantio-run.sh', 'cantio-start', 'cantio-aktualizuj.sh') {
    $t = [IO.File]::ReadAllText((Join-Path $PSScriptRoot $n)) -replace "`r`n", "`n"
    [IO.File]::WriteAllText((Join-Path $pub $n), $t, $utf8)
}
[IO.File]::WriteAllText((Join-Path $pub 'wersja.txt'), "Cantio.Linux $wersja zbudowano $(Get-Date -Format 'yyyy-MM-dd HH:mm')`n", $utf8)
[IO.File]::WriteAllText((Join-Path $pub 'cantio-paczka.json'), "{`"version`":`"$wersja`",`"arch`":`"linux-x64`"}`n", $utf8)
# baza startowa jak w instalatorze Windows (cantio.iss): program kopiuje ja do katalogu danych przy braku bazy
$start = Join-Path $repo 'Cantio.db'
if (-not (Test-Path -LiteralPath $start -PathType Leaf)) { throw "Brak bazy startowej: $start" }
# base_id nadaje pierwszy start; wspolny z bazy startowej = Pilot mieszalby dane roznych parafii
if ([Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($start)).Contains('base_id')) { throw "Baza startowa ma juz nadany identyfikator parafii (base_id): $start" }
Copy-Item -LiteralPath $start -Destination (Join-Path $pub 'cantio.db') -Force
# tar z System32 (bsdtar); tar z Git Bash (GNU) bierze "H:" za nazwe hosta
$tar = Join-Path $env:SystemRoot 'System32\tar.exe'
if (-not (Test-Path $tar)) { $tar = 'tar' }
& $tar -czf $paczka -C $pub .
if ($LASTEXITCODE -ne 0) { throw 'tar nie powiodl sie' }
# paczka pierwszej instalacji = aktualizacyjna + install.sh + cantio-tryb (narzedzie hotspotu)
$instalacyjne = 'install.sh', 'cantio-tryb'
foreach ($n in $instalacyjne) {
    $t = [IO.File]::ReadAllText((Join-Path $PSScriptRoot $n)) -replace "`r`n", "`n"
    [IO.File]::WriteAllText((Join-Path $pub $n), $t, $utf8)
}
& $tar -czf $paczkaInst -C $pub .
if ($LASTEXITCODE -ne 0) { throw 'tar (instalacyjna) nie powiodl sie' }
foreach ($n in $instalacyjne) { Remove-Item -LiteralPath (Join-Path $pub $n) }
# podpis tylko na zadanie (wydanie): bez niego minipc nie przyjmie paczki z pendrive'a/Pilota
if ($Podpisz) {
    & dotnet run --project (Join-Path $repo 'tools\LicenseGen\LicenseGen.csproj') -c Release -v q -- --podpisz-paczke $paczka
    if ($LASTEXITCODE -ne 0) { throw 'podpis paczki nie powiodl sie' }
} else { Write-Host 'Paczka BEZ podpisu (brak -Podpisz): nie nadaje sie na pendrive; aktualizacja przez SSH dziala.' }
$hash = (Get-FileHash -LiteralPath $paczka -Algorithm SHA256).Hash.ToLower()
Write-Host ("Paczka aktualizacyjna: {0} ({1:N1} MB, sha256 {2})" -f $paczka, ((Get-Item $paczka).Length / 1MB), $hash)
Write-Host "Paczka 1. instalacji:  $paczkaInst  (jako root: tar --no-same-owner --no-same-permissions -xzf <paczka> -C /root/cantio-install; cd tam; bash ./install.sh)"

# 2. wgranie
Write-Host "== scp na $cel =="
Uruchom 'scp' @('-q', '--', $paczka, "${cel}:cantio-paczka.tar.gz")
if ($Baza) {
    # katalog 700 PRZED wgraniem: baza nie jest nigdy czytelna dla innych (scp zapisuje ja z trybem zrodla/644)
    Uruchom 'ssh' @($cel, 'umask 077; mkdir -p ~/.cantio-wgraj; chmod 700 ~/.cantio-wgraj')
    Uruchom 'scp' @('-q', '--', $Baza, "${cel}:.cantio-wgraj/cantio-baza.db")
}

# 3. skrypt zdalny (ASCII, przez stdin: bez problemow z cytowaniem)
$zdalny = @'
set -eu
umask 077
APP="$HOME/cantio"
BAZA=__BAZA__
cd "$HOME"
PAT="^(/usr/bin/|/bin/)?bash $APP/cantio-run\.sh"
DATA="${XDG_DATA_HOME:-$HOME/.local/share}/Cantio"
STOPPED=0; STARTED=0
start_loop() {
  [ -x "$APP/cantio-run.sh" ] || return 1
  export DISPLAY=:0 XAUTHORITY="$HOME/.Xauthority" CANTIO_BIN="$APP/Cantio.Linux"
  umask 022
  # przez menedzer uzytkownika, nie z sesji SSH: proces z sesji zdalnej nie ma prawa otworzyc pendrive'a (polkit)
  if ! systemd-run --user --collect --quiet -p UMask=0022 --setenv=DISPLAY="$DISPLAY" --setenv=XAUTHORITY="$XAUTHORITY" \
      --setenv=CANTIO_BIN="$CANTIO_BIN" ${XDG_DATA_HOME:+--setenv=XDG_DATA_HOME="$XDG_DATA_HOME"} \
      "$APP/cantio-run.sh" </dev/null; then
    echo "UWAGA: systemd-run zawiodl - do ponownego uruchomienia minipc program nie otworzy pendrive'a"
    nohup setsid "$APP/cantio-run.sh" >/dev/null 2>&1 </dev/null &
  fi
  STARTED=1
}
# na wyjsciu: sprzatanie wgranych plikow (takze przy bledzie); po bledzie, gdy zatrzymalismy petle, uruchom ja ponownie
na_wyjscie() {
  rc=$?
  rm -rf "$HOME/.cantio-wgraj" "$HOME/cantio-paczka.tar.gz"
  if [ "$rc" -ne 0 ]; then
    rm -rf "$APP.new"
    if [ "$STOPPED" = 1 ] && [ "$STARTED" = 0 ]; then
      if start_loop; then echo "Petla uruchomiona ponownie po bledzie."
      else echo "UWAGA: petla NIE uruchomiona (brak $APP/cantio-run.sh) - uruchom ponownie minipc."; fi
    fi
  fi
}
trap na_wyjscie EXIT
echo "__HASH__  cantio-paczka.tar.gz" | sha256sum -c - >/dev/null || { echo 'BLAD: suma kontrolna paczki sie nie zgadza'; exit 1; }
for p in "$APP" "$APP.new" "$APP.old" "$HOME/.local/share/Cantio"; do
  [ ! -L "$p" ] || { echo "BLAD: $p jest dowiazaniem symbolicznym"; exit 1; }
done
rm -rf "$APP.new"
mkdir "$APP.new"
if ! tar -xzf cantio-paczka.tar.gz -C "$APP.new"; then rm -rf "$APP.new"; echo 'BLAD: rozpakowanie nie powiodlo sie, ~/cantio bez zmian'; exit 1; fi
if [ ! -f "$APP.new/Cantio.Linux" ] || [ ! -f "$APP.new/cantio-run.sh" ] || [ ! -f "$APP.new/cantio-aktualizuj.sh" ]; then rm -rf "$APP.new"; echo 'BLAD: paczka niekompletna, ~/cantio bez zmian'; exit 1; fi
rm -f "$APP.new/install.sh" "$APP.new/cantio-tryb"
chmod +x "$APP.new/Cantio.Linux" "$APP.new/cantio-run.sh" "$APP.new/cantio-start" "$APP.new/cantio-aktualizuj.sh"
chmod -R go-w "$APP.new"
if [ -n "$(pgrep -f "$PAT" || true)" ]; then PETLA=1; else PETLA=0; fi
OLDPID=$(pgrep -x Cantio.Linux | head -n1 || true)
# wersje do nazwy kopii bazy i znacznikow (stara: manifest, dla starszych instalacji wersja.txt)
STARA=
[ ! -f "$APP/cantio-paczka.json" ] || STARA=$(sed -n 's/.*"version":"\([0-9.]*\)".*/\1/p' "$APP/cantio-paczka.json")
if [ -z "$STARA" ] && [ -f "$APP/wersja.txt" ]; then STARA=$(sed -n 's/^Cantio\.Linux \([0-9][0-9.]*\) .*/\1/p' "$APP/wersja.txt"); fi
NOWA=$(sed -n 's/.*"version":"\([0-9.]*\)".*/\1/p' "$APP.new/cantio-paczka.json")
# zatrzymaj petle i program, zeby nikt nie pisal do bazy ani nie dzialal z podmienianego katalogu
STOPPED=$PETLA
pkill -TERM -f "$PAT" || true
pkill -TERM -x Cantio.Linux || true
for i in 1 2 3 4 5 6 7 8 9 10; do pgrep -x Cantio.Linux >/dev/null || break; sleep 1; done
if pgrep -x Cantio.Linux >/dev/null; then echo 'BLAD: program sie nie zatrzymal, ~/cantio i baza bez zmian'; exit 1; fi
# stary nadzorca musi zniknac przed start_loop (inaczej flock nowego uzna go za dzialajacego i nowy nie wystartuje)
for i in 1 2 3 4 5 6 7 8 9 10; do [ -z "$(pgrep -f "$PAT" || true)" ] && break; sleep 1; done
if [ -n "$(pgrep -f "$PAT" || true)" ]; then echo 'BLAD: stara petla nie zakonczyla sie, ~/cantio i baza bez zmian'; exit 1; fi
mkdir -p "$DATA/aktualizacja"; chmod 700 "$DATA" "$DATA/aktualizacja"
if [ -d "$APP" ]; then
  printf 'stara=%s\nnowa=%s\n' "${STARA:-0}" "$NOWA" > "$DATA/aktualizacja/oczekuje"
  # ta sama procedura co aktualizacja z pendrive'a: kopia bazy, rotacja, zamiana, znacznik proby
  bash "$APP.new/cantio-aktualizuj.sh" --bez-exec
else
  mv "$APP.new" "$APP"
fi
echo "Zamieniono $APP (poprzednia wersja: $APP.old)"
cat "$APP/wersja.txt" 2>/dev/null || true
if [ "$BAZA" = 1 ]; then
  rm -f "$DATA/cantio.db-wal" "$DATA/cantio.db-shm" "$DATA/cantio.db-journal"
  mv -f "$HOME/.cantio-wgraj/cantio-baza.db" "$DATA/cantio.db"
  chmod 600 "$DATA/cantio.db"
fi
if [ "$PETLA" = 1 ]; then start_loop || { echo "BLAD: brak $APP/cantio-run.sh"; exit 1; }; fi
# program ma wstac z NOWEGO katalogu (proces o innym pid, exe wskazuje ~/cantio/Cantio.Linux)
for i in $(seq 1 20); do
  P=$(pgrep -x Cantio.Linux | head -n1 || true)
  if [ -n "$P" ] && [ "$P" != "$OLDPID" ]; then
    sleep 3
    if pgrep -x Cantio.Linux >/dev/null && [ "$(readlink "/proc/$P/exe" 2>/dev/null)" = "$APP/Cantio.Linux" ] \
       && [ -f "$DATA/aktualizacja/proba" ]; then
      echo "OK: Cantio.Linux dziala (pid $P) z nowej wersji"; exit 0
    fi
  fi
  sleep 1
done
echo 'UWAGA: nowy program nie wstal w 20 s z nowej wersji. Ostatnie wpisy logu:'
tail -n 5 "$DATA/cantio-run.log" 2>/dev/null || true
exit 1
'@
$zdalny = $zdalny.Replace('__HASH__', $hash).Replace('__BAZA__', [string][int][bool]$Baza)
$zdalny = ($zdalny -replace "`r", '').TrimEnd() + "`n"

Write-Host "== ssh ${cel}: rozpakowanie, zamiana, restart =="
Uruchom 'ssh' @($cel, 'bash -s') $zdalny
if ($Sucho) { Write-Host 'Tryb suchy: nic nie wyslano.' } else { Write-Host 'Gotowe.' }
