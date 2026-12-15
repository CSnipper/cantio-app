#!/usr/bin/env bash
# Pętla nadzorcza Cantio: uruchamia program i podnosi go po wyjściu/awarii.
set -u

BIN=${CANTIO_BIN:-/opt/cantio/Cantio.Linux}
DELAY=${CANTIO_RESTART_DELAY:-2}     # przerwa przed restartem [s]
PAUSE=${CANTIO_CRASH_PAUSE:-30}      # pauza po serii awarii [s]
WINDOW=${CANTIO_CRASH_WINDOW:-60}    # okno liczenia wyjść [s, całkowite]
MAXEXITS=${CANTIO_CRASH_MAX:-5}      # próg wyjść w oknie
STOP_CODE=10                         # "stop" (Ctrl+Q) kończy pętlę

LOGDIR="${XDG_DATA_HOME:-$HOME/.local/share}/Cantio"
LOG="$LOGDIR/cantio-run.log"
mkdir -p "$LOGDIR"

log() {
  printf '%s %s\n' "$(date '+%Y-%m-%d %H:%M:%S')" "$*" >> "$LOG"
  # przycinanie logu > 1 MB do ostatnich ~1000 linii
  if [ "$(stat -c %s "$LOG" 2>/dev/null || echo 0)" -gt 1048576 ]; then
    tail -n 1000 "$LOG" > "$LOG.tmp" && mv "$LOG.tmp" "$LOG"
  fi
}

stop=0
child=0
on_signal() {
  stop=1
  [ "$child" -ne 0 ] && kill -TERM "$child" 2>/dev/null
}
trap on_signal TERM INT

# sleep przerywalny sygnałem (trap odpala się dopiero po wait)
nap() { sleep "$1" & wait $!; }

exits=()   # znaczniki czasu wyjść (inne niż stop) w oknie
log "cantio-run: start nadzorcy (pid $$, bin $BIN)"

while [ "$stop" -eq 0 ]; do
  start=$SECONDS
  "$BIN" "$@" &
  child=$!
  log "start programu (pid $child)"
  wait "$child"; rc=$?
  # wait przerwany sygnałem zwraca >128 przed końcem dziecka: poczekaj na prawdziwy kod
  if [ "$stop" -eq 1 ]; then wait "$child" 2>/dev/null; rc=$?; fi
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
