#!/usr/bin/env bash
# Instalacja Cantio na minipc (Debian 13 + Openbox). Uruchom raz: sudo ./install.sh
# z rozpakowanej paczki (Cantio.Linux, cantio-run.sh, install.sh w jednym katalogu).
# Idempotentny: kolejne uruchomienia nic nie zmieniaja i nie dubluja wpisow.
#
# Zmienne (domyslnie puste = prawdziwy system; uzywane przez test-install.sh):
#   CANTIO_USER         uzytkownik kiosku (domyslnie cantio)
#   CANTIO_ROOT_PREFIX  prefiks dla /etc i /opt
#   CANTIO_HOME         katalog domowy uzytkownika
#   CANTIO_TEST=1       bez roota; polecenia systemowe tylko zapisywane do $CANTIO_CMDLOG
set -eu

USR=${CANTIO_USER:-cantio}
R=${CANTIO_ROOT_PREFIX:-}
TEST=${CANTIO_TEST:-}
CMDLOG=${CANTIO_CMDLOG:-/dev/null}
SRC=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
DEST="$R/opt/cantio"
GRUB="$R/etc/default/grub"
SYSCTL="$R/etc/sysctl.d/20-cichy-start.conf"
LIGHTDM="$R/etc/lightdm/lightdm.conf.d/50-cantio.conf"

DONE=()
MANUAL=()
need_grub=0

die() { echo "BLAD: $*" >&2; exit 1; }
note() { DONE+=("$*"); }
sys() { if [ -n "$TEST" ]; then echo "$*" >> "$CMDLOG"; else "$@"; fi; }

[ -n "$TEST" ] || [ "$(id -u)" -eq 0 ] || die "uruchom przez sudo: sudo ./install.sh"
[ -f "$SRC/Cantio.Linux" ] || die "w $SRC brak pliku Cantio.Linux (uruchom z rozpakowanej paczki)"
[ -f "$SRC/cantio-run.sh" ] || die "w $SRC brak pliku cantio-run.sh"
if [ -z "$TEST" ]; then
  id "$USR" >/dev/null 2>&1 || die "brak uzytkownika $USR (utworz go przy instalacji Debiana)"
  HOME_DIR=$(getent passwd "$USR" | cut -d: -f6)
else
  HOME_DIR=${CANTIO_HOME:?w trybie testowym podaj CANTIO_HOME}
fi

# --- 1. pakiety ---
if [ -z "$TEST" ]; then
  export DEBIAN_FRONTEND=noninteractive
  apt-get update -qq
  apt-get install -y libfontconfig1 libx11-6 libice6 libsm6 fonts-lato \
    unclutter x11-xserver-utils plymouth plymouth-themes
else
  echo "apt-get install libs unclutter x11-xserver-utils plymouth" >> "$CMDLOG"
fi
echo "pakiety apt: sprawdzone/zainstalowane"

# --- 2. program w /opt/cantio ---
mkdir -p "$DEST"
if [ "$(cd "$DEST" && pwd)" != "$SRC" ]; then
  diff -rq "$SRC" "$DEST" >/dev/null 2>&1 || note "program skopiowany do /opt/cantio"
  cp -a "$SRC"/. "$DEST"/
fi
chmod +x "$DEST/Cantio.Linux" "$DEST/cantio-run.sh"
sys chown -R "$USR": "$DEST"
# aktualizacja z Windowsa (aktualizuj-minipc.ps1) zmienia nazwy katalogow w /opt jako $USR, bez sudo
sys chgrp "$USR" "$R/opt"
sys chmod 1775 "$R/opt"

# --- 3. autostart Openbox (kazdy wpis tylko, jesli go brak) ---
AUTO="$HOME_DIR/.config/openbox/autostart"
if [ ! -d "$HOME_DIR/.config/openbox" ]; then
  mkdir -p "$HOME_DIR/.config/openbox"
  sys chown -R "$USR": "$HOME_DIR/.config"
fi
[ -f "$AUTO" ] || { : > "$AUTO"; sys chown "$USR": "$AUTO"; }
# shortcut: wzorzec dopasowuje poczatek linii; recznie zmieniona wersja wpisu jest respektowana
add_line() { # wzorzec-ERE linia
  if ! grep -Eq "$1" "$AUTO"; then
    # dopisz od nowej linii, gdy plik nie konczy sie znakiem konca linii
    [ ! -s "$AUTO" ] || [ -z "$(tail -c1 "$AUTO")" ] || echo >> "$AUTO"
    echo "$2" >> "$AUTO"
    note "autostart: $2"
  fi
}
add_line '^xset s off( |$)'     'xset s off -dpms'
add_line '^xset s noblank'      'xset s noblank'
add_line '^xsetroot '           'xsetroot -solid black'
add_line '^unclutter'           'unclutter -idle 1 &'
add_line 'cantio-run\.sh'       '/opt/cantio/cantio-run.sh &'

# --- 4. cichy start: GRUB ---
if [ -f "$GRUB" ]; then
  GTMP=$(mktemp)
  WANT="quiet splash loglevel=0 systemd.show_status=false rd.udev.log_level=0 vt.global_cursor_default=0" \
  awk '
    BEGIN { n = split(ENVIRON["WANT"], w, " ") }
    /^GRUB_TIMEOUT=/       { print "GRUB_TIMEOUT=0"; t = 1; next }
    /^GRUB_TIMEOUT_STYLE=/ { print "GRUB_TIMEOUT_STYLE=hidden"; s = 1; next }
    /^GRUB_CMDLINE_LINUX_DEFAULT=/ {
      c = 1; v = substr($0, 28)
      if (v ~ /^".*"$/ || v ~ /^\047.*\047$/) v = substr(v, 2, length(v) - 2)
      m = split(v, a, " "); add = ""
      for (i = 1; i <= n; i++) { f = 0; for (j = 1; j <= m; j++) if (a[j] == w[i]) f = 1; if (!f) add = add " " w[i] }
      if (add == "") print; else { sub(/^ /, "", add); print "GRUB_CMDLINE_LINUX_DEFAULT=\"" (v == "" ? "" : v " ") add "\"" }
      next }
    { print }
    END {
      if (!t) print "GRUB_TIMEOUT=0"
      if (!s) print "GRUB_TIMEOUT_STYLE=hidden"
      if (!c) print "GRUB_CMDLINE_LINUX_DEFAULT=\"" ENVIRON["WANT"] "\""
    }' "$GRUB" > "$GTMP"
  if ! cmp -s "$GRUB" "$GTMP"; then
    [ -e "$GRUB.cantio-backup" ] || cp -p "$GRUB" "$GRUB.cantio-backup"
    cat "$GTMP" > "$GRUB"
    need_grub=1
    note "GRUB: cichy start (kopia: /etc/default/grub.cantio-backup)"
  fi
  rm -f "$GTMP"
else
  MANUAL+=("brak /etc/default/grub - cichy start GRUB pominiety")
fi

# --- 5. cichy start: sysctl i Plymouth ---
SYSCTL_WANT='kernel.printk = 3 3 3 3'
if [ "$(cat "$SYSCTL" 2>/dev/null)" != "$SYSCTL_WANT" ]; then
  mkdir -p "$(dirname "$SYSCTL")"
  echo "$SYSCTL_WANT" > "$SYSCTL"
  sys sysctl -q -p "$SYSCTL"
  note "sysctl: kernel.printk = 3 3 3 3"
fi

if [ -n "$TEST" ]; then THEME=${CANTIO_TEST_THEME:-}; else THEME=$(plymouth-set-default-theme 2>/dev/null || true); fi
if [ "$THEME" != "bgrt" ]; then
  sys plymouth-set-default-theme -R bgrt   # -R przebudowuje tez initramfs
  note "Plymouth: motyw bgrt (initramfs przebudowany)"
fi

[ "$need_grub" -eq 0 ] || sys update-grub

# --- 6. autologin LightDM (tylko nasz plik, tylko gdy go brak) ---
if [ -d "$R/etc/lightdm" ]; then
  if [ ! -e "$LIGHTDM" ]; then
    mkdir -p "$(dirname "$LIGHTDM")"
    printf '[Seat:*]\nautologin-user=%s\nautologin-session=openbox\n' "$USR" > "$LIGHTDM"
    note "autologin LightDM: $USR (sesja openbox)"
  fi
else
  MANUAL+=("brak LightDM: zainstaluj (sudo apt install xorg openbox lightdm) i ustaw autologin, albo uruchom ponownie ten skrypt")
fi
[ -n "$TEST" ] || command -v openbox >/dev/null 2>&1 || MANUAL+=("brak Openboxa: sudo apt install xorg openbox lightdm, potem ponownie ten skrypt")

MANUAL+=("wgraj baze: ~/.local/share/Cantio/cantio.db (i katalog images) jako $USR albo przez aktualizuj-minipc.ps1 -Baza")
MANUAL+=("uruchom ponownie (sudo reboot); BIOS: opcja AC Back / Power On after Power Failure = Always On")
MANUAL+=("awaryjnie: Esc/Shift zaraz po logo pokazuje menu GRUB (tryb ratunkowy)")

echo
echo "=== Zrobione ==="
if [ "${#DONE[@]}" -eq 0 ]; then echo "(nic - wszystko bylo juz ustawione)"; else printf ' - %s\n' "${DONE[@]}"; fi
echo "=== Zostalo recznie ==="
printf ' - %s\n' "${MANUAL[@]}"
