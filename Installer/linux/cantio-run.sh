#!/usr/bin/env bash
# Pętla nadzorcza Cantio: uruchamia program i podnosi go po wyjściu/awarii.
set -u

BIN=${CANTIO_BIN:-$(dirname "$(readlink -f "$0")")/Cantio.Linux}   # domyślnie obok skryptu (~/cantio)
DELAY=${CANTIO_RESTART_DELAY:-2}     # przerwa przed restartem [s]
PAUSE=${CANTIO_CRASH_PAUSE:-30}      # pauza po serii awarii [s]
WINDOW=${CANTIO_CRASH_WINDOW:-60}    # okno liczenia wyjść [s, całkowite]
MAXEXITS=${CANTIO_CRASH_MAX:-5}      # próg wyjść w oknie
STOP_CODE=10                         # "stop" (Ctrl+Q) kończy pętlę

LOGDIR="${XDG_DATA_HOME:-$HOME/.local/share}/Cantio"
LOG="$LOGDIR/cantio-run.log"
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

exits=()   # znaczniki czasu wyjść (inne niż stop) w oknie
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

  [ "$stop" -eq 1 ] && break
  [ "$rc" -eq "$STOP_CODE" ] && break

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
