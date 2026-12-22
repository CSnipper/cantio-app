#!/usr/bin/env bash
# Pętla nadzorcza Cantio: uruchamia program i podnosi go po wyjściu/awarii.
set -u

PETLA_WERSJA=1                       # protokół aktualizacji; program czyta tę linię z pliku (bez niej nic nie proponuje)

BIN=${CANTIO_BIN:-$(dirname "$(readlink -f "$0")")/Cantio.Linux}   # domyślnie obok skryptu (~/cantio)
DELAY=${CANTIO_RESTART_DELAY:-2}     # przerwa przed restartem [s]
PAUSE=${CANTIO_CRASH_PAUSE:-30}      # pauza po serii awarii [s]
WINDOW=${CANTIO_CRASH_WINDOW:-60}    # okno liczenia wyjść [s, całkowite]
MAXEXITS=${CANTIO_CRASH_MAX:-5}      # próg wyjść w oknie
STOP_CODE=10                         # "stop" (Ctrl+Q) kończy pętlę
TRIAL=${CANTIO_TRIAL_SECONDS:-120}   # czas próby nowej wersji po aktualizacji [s]
TRIAL_MAX=${CANTIO_TRIAL_MAX:-3}     # tyle awarii w próbie = powrót do poprzedniej wersji
APP=$(dirname "$(readlink -f "$0")") # katalog programu; obok niego .new / .old / .zly

LOGDIR="${XDG_DATA_HOME:-$HOME/.local/share}/Cantio"
LOG="$LOGDIR/cantio-run.log"
AKT="$LOGDIR/aktualizacja"           # znaczniki program <-> pętla: oczekuje, proba, odrzucone, powrot
mkdir -p "$LOGDIR" 2>/dev/null
# katalog logu tylko do odczytu: program i tak ma wystartować (log idzie wtedy donikąd)
if ! : >> "$LOG" 2>/dev/null; then LOG=/dev/null; fi

log() {
  printf '%s %s\n' "$(date '+%Y-%m-%d %H:%M:%S')" "$*" >> "$LOG"
  # przycinanie logu > 1 MB do ostatnich ~1000 linii
  if [ "$(stat -c %s "$LOG" 2>/dev/null || echo 0)" -gt 1048576 ]; then
    # w miejscu (cat >), nie mv: program ma log otwarty do dopisywania, po mv pisałby do skasowanego pliku
    tail -n 1000 "$LOG" > "$LOG.tmp" && cat "$LOG.tmp" > "$LOG"; rm -f "$LOG.tmp"
  fi
}

# jeden nadzorca na użytkownika: drugi (np. autostart + ręczne uruchomienie) kończy się od razu
if command -v flock >/dev/null 2>&1; then
  # brak możliwości otwarcia pliku blokady (katalog tylko do odczytu itp.) = jedziemy bez blokady, NIE "już działa"
  if { exec 9>>"$LOGDIR/cantio-run.lock"; } 2>/dev/null; then
    flock -n 9; frc=$?
    if [ "$frc" -eq 1 ]; then log "nadzorca już działa - koniec"; exit 0
    elif [ "$frc" -ne 0 ]; then log "flock zawiódł (kod $frc) - bez blokady nadzorcy"; fi
  else
    log "nie można otworzyć pliku blokady nadzorcy - bez blokady"
  fi
else
  log "brak flock w systemie - bez blokady nadzorcy"
fi

stop=0
child=0
on_signal() {
  stop=1
  [ "$child" -ne 0 ] && kill -TERM "$child" 2>/dev/null
}
trap on_signal TERM INT HUP

# sleep przerywalny sygnałem (trap odpala się dopiero po wait); bez fd 9, żeby nie trzymał blokady nadzorcy
nap() { sleep "$1" 9>&- & wait $!; }

pole() { sed -n "s/^$2=//p" "$1" 2>/dev/null | head -n1 | tr -d '\r'; }
# zapis atomowy znacznika: treść ze stdin
zapisz() { cat > "$1.tmp" && mv -f "$1.tmp" "$1"; }

# próba kończy się po TRIAL s od zamiany; zegar cofnięty albo zepsuty znacznik też ją kończy
# (bez tego awaria po tygodniach cofnęłaby bazę)
sprawdz_probe() {
  [ -f "$AKT/proba" ] || return 0
  local t wiek
  t=$(pole "$AKT/proba" start)
  case $t in ''|*[!0-9]*) wiek=-1 ;; *) wiek=$(($(date +%s) - t)) ;; esac
  if [ "$wiek" -lt 0 ] || [ "$wiek" -ge "$TRIAL" ]; then
    rm -f "$AKT/proba"; log "próba nowej wersji zakończona"
  fi
}

# powrót do poprzedniej wersji i bazy sprzed aktualizacji; wraca (return) tylko, gdy niewykonalny (AC7b)
powrot() {
  local nowa stara kopia s db="$LOGDIR/cantio.db"
  nowa=$(pole "$AKT/proba" nowa); stara=$(pole "$AKT/proba" stara); kopia=$(pole "$AKT/proba" kopia)
  # bazę kopiujemy obok PRZED ruszeniem czegokolwiek: nieudany odczyt kopii nie może zostawić braku bazy
  if [ -f "$APP.old/Cantio.Linux" ] && [ -f "$APP.old/cantio-run.sh" ] && [ -n "$kopia" ] && [ -f "$kopia/cantio.db" ] \
     && cp "$kopia/cantio.db" "$db.powrot-tmp" && rm -rf "$APP.zly" && mv "$APP" "$APP.zly"; then
    if mv "$APP.old" "$APP"; then
      rm -f "$db-wal" "$db-shm" "$db-journal" "$db.restore-pending"
      mv -f "$db.powrot-tmp" "$db"
      for s in -wal -shm -journal; do [ ! -f "$kopia/cantio.db$s" ] || cp "$kopia/cantio.db$s" "$db$s"; done
      { cat "$AKT/odrzucone" 2>/dev/null; printf '%s\n' "$nowa"; } | zapisz "$AKT/odrzucone"
      printf 'nowa=%s\nstara=%s\n' "$nowa" "$stara" | zapisz "$AKT/powrot"
      rm -f "$AKT/proba"
      log "wersja $nowa nie uruchomiła się - przywrócono $stara (program i bazę)"
      export CANTIO_BIN="$APP/Cantio.Linux"
      exec bash "$APP/cantio-run.sh" "$@"
    fi
    mv "$APP.zly" "$APP"
  fi
  rm -f "$db.powrot-tmp" "$AKT/proba"
  log "powrót niewykonalny (brak poprzedniej wersji albo kopii bazy) - zostaje wersja $nowa"
}

exits=()   # znaczniki czasu wyjść (inne niż stop) w oknie
awarie=0   # awarie w próbie nowej wersji
log "cantio-run: start nadzorcy (pid $$, bin $BIN)"

while [ "$stop" -eq 0 ]; do
  start=$SECONDS
  # stdout/stderr programu do logu (inaczej zniknęłyby); bez fd 9 - osierocony program nie trzyma blokady nadzorcy
  "$BIN" "$@" >>"$LOG" 2>&1 9>&- &
  child=$!
  log "start programu (pid $child)"
  # sygnał, który przyszedł zanim znaliśmy pid dziecka, nie mógł go zabić
  if [ "$stop" -eq 1 ]; then kill -TERM "$child" 2>/dev/null; fi
  wait "$child"; rc=$?
  # wait przerwany sygnałem zwraca >128 przed końcem dziecka: poczekaj na prawdziwy kod
  # (127 = dziecko już odebrane pierwszym wait - zostaje kod z pierwszego)
  if [ "$stop" -eq 1 ]; then wait "$child" 2>/dev/null; rc2=$?; [ "$rc2" -ne 127 ] && rc=$rc2; fi
  child=0
  log "wyjście programu z kodem $rc po $((SECONDS - start)) s"

  sprawdz_probe
  [ "$stop" -eq 1 ] && break
  if [ "$rc" -eq "$STOP_CODE" ]; then
    # program zostawił rozpakowaną nową wersję: zamiast końca pętli instaluje ją skrypt Z NOWEJ paczki.
    # fd 9 zostaje otwarte - blokada nadzorcy trzyma przez całą zamianę; nowa pętla otwiera je od nowa
    if [ -f "$AKT/oczekuje" ]; then
      if [ -r "$APP.new/cantio-aktualizuj.sh" ]; then
        log "aktualizacja oczekuje - uruchamiam $APP.new/cantio-aktualizuj.sh"
        exec bash "$APP.new/cantio-aktualizuj.sh"
      fi
      rm -f "$AKT/oczekuje"; log "oczekuje bez nowej wersji w $APP.new - pomijam"
    fi
    break
  fi

  # próba nowej wersji: restart z Pilota (3) to nie awaria
  if [ -f "$AKT/proba" ] && [ "$rc" -ne 3 ]; then
    awarie=$((awarie + 1)); log "awaria $awarie/$TRIAL_MAX nowej wersji w próbie"
    [ "$awarie" -ge "$TRIAL_MAX" ] && powrot "$@"
  fi

  # ochrona przed pętlą awarii
  now=$SECONDS
  recent=()
  for t in "${exits[@]+"${exits[@]}"}"; do
    [ $((now - t)) -lt "$WINDOW" ] && recent+=("$t")
  done
  recent+=("$now")
  exits=("${recent[@]}")
  if [ "${#exits[@]}" -ge "$MAXEXITS" ]; then
    log "${#exits[@]} wyjść w ${WINDOW} s - pauza ${PAUSE} s"
    exits=()
    nap "$PAUSE"
  else
    nap "$DELAY"
  fi
done

log "cantio-run: koniec pętli"
exit 0
