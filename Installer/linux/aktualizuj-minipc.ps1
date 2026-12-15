<#
.SYNOPSIS
    Aktualizacja Cantio na minipc (Linux) z Windowsa przez SSH.
.DESCRIPTION
    dotnet publish (linux-x64, self-contained) -> tar.gz -> scp -> rozpakowanie do /opt/cantio.new
    -> zamiana /opt/cantio (stary w /opt/cantio.old) -> zamkniecie programu (petla cantio-run.sh
    sama uruchomi nowa wersje) -> sprawdzenie, ze program wstal.
    Bez hasel: logowanie kluczem SSH albo haslo wpisuje czlowiek. Blad = stop; /opt/cantio zostaje
    nietkniete, dopoki nowa wersja nie rozpakowala sie w calosci i nie zgadza sie suma kontrolna.
.PARAMETER Adres      Adres IP lub nazwa minipc.
.PARAMETER Baza       Opcjonalnie: plik cantio.db do wgrania (program zatrzymany, kopia dotychczasowej bazy obok).
.PARAMETER Uzytkownik Konto na minipc (domyslnie cantio).
.PARAMETER Wyjscie    Katalog na paczke i publish (domyslnie artifacts\linux w repo, poza gitem).
.PARAMETER Sucho      Tylko buduje paczke i WYPISUJE polecenia ssh/scp zamiast je wykonac.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Adres,
    [string]$Baza,
    [string]$Uzytkownik = 'cantio',
    [string]$Wyjscie,
    [switch]$Sucho
)
$ErrorActionPreference = 'Stop'

if ($Adres -notmatch '^[A-Za-z0-9][A-Za-z0-9._:-]*$') { throw "Nieprawidlowy adres: $Adres" }
if ($Uzytkownik -notmatch '^[a-z_][a-z0-9_-]*$') { throw "Nieprawidlowy uzytkownik: $Uzytkownik" }
if ($Baza -and -not (Test-Path -LiteralPath $Baza -PathType Leaf)) { throw "Brak pliku bazy: $Baza" }

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $Wyjscie) { $Wyjscie = Join-Path $repo 'artifacts\linux' }
$pub = Join-Path $Wyjscie 'publish'
$paczka = Join-Path $Wyjscie 'Cantio.Linux-linux-x64.tar.gz'
$cel = "$Uzytkownik@$Adres"

function Uruchom([string]$Exe, [string[]]$Argumenty, [string]$Wejscie) {
    if ($Sucho) {
        $tekst = "[sucho] $Exe " + (($Argumenty | ForEach-Object { if ($_ -match '[\s"]') { '"' + $_ + '"' } else { $_ } }) -join ' ')
        if ($Wejscie) { $tekst += "   <<< skrypt zdalny (ponizej)`n$Wejscie" }
        Write-Host $tekst
        return
    }
    if ($Wejscie) { $Wejscie | & $Exe @Argumenty } else { & $Exe @Argumenty }
    if ($LASTEXITCODE -ne 0) { throw "$Exe zakonczyl sie kodem $LASTEXITCODE - przerywam, /opt/cantio bez zmian (o ile nie zaszla zamiana)" }
}

# 1. publish + paczka
if (Test-Path -LiteralPath $Wyjscie) { Remove-Item -LiteralPath $pub, $paczka -Recurse -Force -ErrorAction SilentlyContinue }
New-Item -ItemType Directory -Force -Path $pub | Out-Null
Write-Host '== dotnet publish (linux-x64, self-contained) =='
& dotnet publish (Join-Path $repo 'Cantio.Linux\Cantio.Linux.csproj') -c Release -r linux-x64 --self-contained true -o $pub --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish nie powiodl sie' }
if (-not (Test-Path (Join-Path $pub 'Cantio.Linux'))) { throw 'publish nie dal pliku Cantio.Linux' }
# skrypty do paczki z koncami linii LF (git na Windowsie moze dac CRLF)
foreach ($s in 'cantio-run.sh', 'install.sh') {
    $t = [IO.File]::ReadAllText((Join-Path $PSScriptRoot $s)) -replace "`r`n", "`n"
    [IO.File]::WriteAllText((Join-Path $pub $s), $t, (New-Object Text.UTF8Encoding $false))
}
# tar z System32 (bsdtar); tar z Git Bash (GNU) bierze "H:" za nazwe hosta
$tar = Join-Path $env:SystemRoot 'System32\tar.exe'
if (-not (Test-Path $tar)) { $tar = 'tar' }
& $tar -czf $paczka -C $pub .
if ($LASTEXITCODE -ne 0) { throw 'tar nie powiodl sie' }
$hash = (Get-FileHash -LiteralPath $paczka -Algorithm SHA256).Hash.ToLower()
Write-Host ("Paczka: {0} ({1:N1} MB, sha256 {2})" -f $paczka, ((Get-Item $paczka).Length / 1MB), $hash)

# 2. wgranie
Write-Host "== scp na $cel =="
Uruchom 'scp' @('-q', $paczka, "${cel}:cantio-paczka.tar.gz")
if ($Baza) { Uruchom 'scp' @('-q', $Baza, "${cel}:cantio-baza.db") }

# 3. skrypt zdalny (ASCII, przez stdin: bez problemow z cytowaniem)
$zdalny = @"
set -eu
HASH='$hash'
BAZA='$([int][bool]$Baza)'
cd ~
echo "$hash  cantio-paczka.tar.gz" | sha256sum -c - >/dev/null || { echo 'BLAD: suma kontrolna paczki sie nie zgadza'; exit 1; }
[ -w /opt ] || { echo 'BLAD: brak prawa zapisu w /opt (uruchom raz sudo ./install.sh)'; exit 1; }
rm -rf /opt/cantio.new
mkdir /opt/cantio.new
if ! tar -xzf cantio-paczka.tar.gz -C /opt/cantio.new; then rm -rf /opt/cantio.new; echo 'BLAD: rozpakowanie nie powiodlo sie, /opt/cantio bez zmian'; exit 1; fi
if [ ! -f /opt/cantio.new/Cantio.Linux ] || [ ! -f /opt/cantio.new/cantio-run.sh ]; then rm -rf /opt/cantio.new; echo 'BLAD: paczka niekompletna, /opt/cantio bez zmian'; exit 1; fi
chmod +x /opt/cantio.new/Cantio.Linux /opt/cantio.new/cantio-run.sh /opt/cantio.new/install.sh
if [ -n "`$(pgrep -f 'cantio-run\.sh' || true)" ]; then PETLA=1; else PETLA=0; fi
OLDPID=`$(pgrep -x Cantio.Linux | head -n1 || true)
DATA="`${XDG_DATA_HOME:-`$HOME/.local/share}/Cantio"
if [ "`$BAZA" = 1 ]; then
  # zatrzymaj petle i program, zeby nikt nie pisal do bazy podczas podmiany
  pkill -TERM -f 'cantio-run\.sh' || true
  pkill -TERM -x Cantio.Linux || true
  for i in 1 2 3 4 5 6 7 8 9 10; do pgrep -x Cantio.Linux >/dev/null || break; sleep 1; done
  if pgrep -x Cantio.Linux >/dev/null; then echo 'BLAD: program sie nie zatrzymal, baza nie wgrana'; exit 1; fi
  mkdir -p "`$DATA"
  [ ! -f "`$DATA/cantio.db" ] || cp -p "`$DATA/cantio.db" "`$DATA/cantio.db.przed-aktualizacja-`$(date +%Y%m%d-%H%M%S)"
  rm -f "`$DATA/cantio.db-wal" "`$DATA/cantio.db-shm"
  mv -f cantio-baza.db "`$DATA/cantio.db"
fi
rm -rf /opt/cantio.old
[ ! -d /opt/cantio ] || mv /opt/cantio /opt/cantio.old
mv /opt/cantio.new /opt/cantio || { [ ! -d /opt/cantio.old ] || mv /opt/cantio.old /opt/cantio; echo 'BLAD: zamiana nie powiodla sie, przywrocono poprzednia wersje'; exit 1; }
rm -f cantio-paczka.tar.gz
echo 'Zamieniono /opt/cantio (poprzednia wersja: /opt/cantio.old)'
if [ "`$BAZA" = 1 ]; then
  if [ "`$PETLA" = 1 ]; then
    export DISPLAY="`${DISPLAY:-:0}" XAUTHORITY="`${XAUTHORITY:-`$HOME/.Xauthority}"
    nohup setsid /opt/cantio/cantio-run.sh >/dev/null 2>&1 </dev/null &
  fi
else
  pkill -TERM -x Cantio.Linux || true
fi
# program ma wstac (po bazie: nowy proces; bez bazy: proces o innym pid niz przed aktualizacja)
for i in `$(seq 1 20); do
  P=`$(pgrep -x Cantio.Linux | head -n1 || true)
  if [ -n "`$P" ] && [ "`$P" != "`$OLDPID" ]; then sleep 3; pgrep -x Cantio.Linux >/dev/null && { echo "OK: Cantio.Linux dziala (pid `$P)"; exit 0; }; fi
  sleep 1
done
echo 'UWAGA: nowy program nie wstal w 20 s. Ostatnie wpisy logu:'
tail -n 5 "`$DATA/cantio-run.log" 2>/dev/null || true
exit 1
"@
$zdalny = $zdalny -replace "`r", ''

Write-Host "== ssh ${cel}: rozpakowanie, zamiana, restart =="
Uruchom 'ssh' @($cel, 'bash -s') $zdalny
if ($Sucho) { Write-Host 'Tryb suchy: nic nie wyslano.' } else { Write-Host 'Gotowe.' }
