#!/usr/bin/env bash
# Instalacja rozpakowanej aktualizacji: ~/cantio.new -> ~/cantio (poprzednia w ~/cantio.old).
# Leży w NOWEJ paczce i stamtąd jest uruchamiany, jako zwykły użytkownik, bez sudo:
#  - przez pętlę cantio-run.sh, gdy program zostawił znacznik "oczekuje" (potem startuje nowa pętla),
#  - przez aktualizuj-minipc.ps1 z --bez-exec (pętlę zatrzymuje i uruchamia sam).
set -eu
BEZ_EXEC=0
[ "${1:-}" != --bez-exec ] || BEZ_EXEC=1
CZEKAJ=${CANTIO_STOP_WAIT:-10}       # ile czekać na zakończenie programu [s]

NEW=$(dirname "$(readlink -f "$0")")
case $NEW in *.new) ;; *) echo "BŁĄD: skrypt aktualizacji uruchamia się z katalogu *.new, a nie z $NEW" >&2; exit 1 ;; esac
APP=${NEW%.new}
OLD="$APP.old"
DATA="${XDG_DATA_HOME:-$HOME/.local/share}/Cantio"
AKT="$DATA/aktualizacja"
KOPIE="$DATA/kopie-przed-aktualizacja"

log() {
  echo "$*" >&2
  printf '%s %s\n' "$(date '+%Y-%m-%d %H:%M:%S')" "$*" >> "$DATA/cantio-run.log" 2>/dev/null || true
}
pole() { sed -n "s/^$2=//p" "$1" 2>/dev/null | head -n1 | tr -d '\r'; }
uruchom_petle() {
  export CANTIO_BIN="$APP/Cantio.Linux"
  exec bash "$APP/cantio-run.sh"
}

PRZENIESIONO=0
K=
nowa=
# błąd przed zakończeniem zamiany: wraca stara wersja
na_blad() {
  trap - EXIT
  set +e
  [ "$PRZENIESIONO" = 0 ] || mv "$OLD" "$APP"
  [ -z "$K" ] || rm -rf "$K"
  rm -f "$AKT/oczekuje" "$AKT/proba.tmp"
  # program nie instaluje sam tej wersji ponownie, dopóki nośnik nie zostanie wyjęty (inaczej restart w pętli)
  case $nowa in ''|*[!0-9.]*) ;; *) printf 'nowa=%s\n' "$nowa" > "$AKT/nieudana.tmp" && mv -f "$AKT/nieudana.tmp" "$AKT/nieudana" ;; esac
  log "BŁĄD: aktualizacja nieudana - zostaje poprzednia wersja"
  if [ "$BEZ_EXEC" = 0 ] && [ -f "$APP/cantio-run.sh" ]; then uruchom_petle; fi
  exit 1
}
trap na_blad EXIT

stara=$(pole "$AKT/oczekuje" stara)
nowa=$(pole "$AKT/oczekuje" nowa)
# wersje trafiają do nazwy katalogu: tylko cyfry i kropki
for v in "$stara" "$nowa"; do
  case $v in ''|*[!0-9.]*) log "BŁĄD: brak albo zły znacznik $AKT/oczekuje"; exit 1 ;; esac
done
[ -d "$APP" ] && [ -f "$NEW/Cantio.Linux" ] && [ -f "$NEW/cantio-run.sh" ] || { log "BŁĄD: niekompletna nowa wersja w $NEW"; exit 1; }

# (a) program musi być zatrzymany (baza i katalog programu)
command -v pgrep >/dev/null 2>&1 || { log "BŁĄD: brak pgrep"; exit 1; }
i=0
while pgrep -x Cantio.Linux >/dev/null; do
  [ "$i" -lt "$CZEKAJ" ] || { log "BŁĄD: program się nie zatrzymał"; exit 1; }
  i=$((i + 1)); sleep 1
done

# (b) kopia bazy i rotacja: zostają 3 najnowsze (po czasie modyfikacji), w tym zawsze ta robiona teraz
K="$KOPIE/$(date +%Y%m%d-%H%M%S)-v$stara-do-$nowa"
stary_umask=$(umask); umask 077
mkdir -p "$K"
for s in "" -wal -shm -journal; do
  [ ! -f "$DATA/cantio.db$s" ] || cp "$DATA/cantio.db$s" "$K/"
done
umask "$stary_umask"
n=1
ls -1dt "$KOPIE"/*/ | while IFS= read -r d; do
  d=${d%/}
  [ "$d" != "$K" ] || continue
  n=$((n + 1))
  [ "$n" -le 3 ] || rm -rf "$d"
done

# (c) znacznik próby powstaje PRZED zamianą: bez niego nie ma powrotu, więc nieudany zapis przerywa
printf 'nowa=%s\nstara=%s\nkopia=%s\nstart=%s\n' "$nowa" "$stara" "$K" "$(date +%s)" > "$AKT/proba.tmp"

# (d) zamiana
rm -rf "$OLD"
mv "$APP" "$OLD"
PRZENIESIONO=1
mv "$NEW" "$APP"
trap - EXIT
set +e   # zamienione: od teraz nic nie może przerwać przed uruchomieniem pętli
chmod +x "$APP/Cantio.Linux" "$APP/cantio-run.sh" "$APP/cantio-start" "$APP/cantio-aktualizuj.sh"
chmod -R go-w "$APP"

# próba nowej wersji
mv -f "$AKT/proba.tmp" "$AKT/proba" || log "UWAGA: nie zapisano $AKT/proba - bez powrotu do poprzedniej wersji"
rm -f "$AKT/oczekuje"
rm -rf "$AKT/paczka"
log "zainstalowano wersję $nowa (poprzednia $stara w $OLD)"

# (e)
[ "$BEZ_EXEC" = 1 ] || uruchom_petle
exit 0
