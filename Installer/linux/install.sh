#!/usr/bin/env bash
# Instalacja Cantio na minipc (Debian 13 + Openbox). Uruchom raz jako root:
# rozpakuj paczke instalacyjna jako root do /root/cantio-install i uruchom stamtad:
#   cd /root/cantio-install && sudo ./install.sh
# Skrypt odmawia startu, gdy jego katalog lezy w katalogu uzytkownika kiosku albo jest zapisywalny
# przez kogos innego niz root (konto cantio nie moze podmienic skryptu uruchamianego jako root).
# Program trafia do ~cantio/cantio (aktualizacje z Windowsa dzialaja bez sudo); wszystko w katalogu
# domowym uzytkownika tworzone jest jako on sam (runuser), nie przez root.
# Idempotentny: kolejne uruchomienia nic nie zmieniaja i nie dubluja wpisow.
#
# Tryb pracy Cantio (jak na Windowsie): --tryb=serwer (sam ekran projekcji, sterowanie z Pilota) albo
# --tryb=desktop (okno operatora + projekcja). Bez parametru skrypt pyta (Enter = obecny tryb albo serwer);
# wybor trafia do ~/.local/share/Cantio/initial_mode.cfg (server/dual) i jest zapisywany tylko przy zmianie.
# Inny argument = blad (bez zmian w systemie).
#
# Zmienne (domyslnie puste = prawdziwy system; uzywane przez test-install.sh):
#   CANTIO_USER         uzytkownik kiosku (domyslnie cantio)
#   CANTIO_ROOT_PREFIX  prefiks dla /etc i /opt
#   CANTIO_HOME         katalog domowy uzytkownika (tylko tryb testowy)
#   CANTIO_TEST=1       bez roota i runuser; polecenia systemowe tylko zapisywane do $CANTIO_CMDLOG
#   CANTIO_FAIL         (test) nazwa polecenia systemowego, ktore ma zwrocic blad
#   CANTIO_WIFI_IFACES  (test) lista kart Wi-Fi zamiast `iw dev`; CANTIO_WIFI_PS (on/off) i CANTIO_NTP (yes/no) - udawany stan
set -eu

# tryb testowy dziala tylko poza rootem: jako root ignorujemy zmienne z otoczenia (podstawienie sciezek/uzytkownika)
if [ "$(id -u)" -eq 0 ]; then
  unset CANTIO_TEST CANTIO_ROOT_PREFIX CANTIO_USER CANTIO_HOME CANTIO_FAIL CANTIO_CMDLOG CANTIO_USERLOG CANTIO_TEST_THEME CANTIO_WIFI_IFACES CANTIO_WIFI_PS CANTIO_NTP BASH_ENV ENV
fi

USR=${CANTIO_USER:-cantio}
R=${CANTIO_ROOT_PREFIX:-}
TEST=${CANTIO_TEST:-}
CMDLOG=${CANTIO_CMDLOG:-/dev/null}
SRC=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)
GRUB="$R/etc/default/grub"
SYSCTL="$R/etc/sysctl.d/20-cichy-start.conf"
LIGHTDM="$R/etc/lightdm/lightdm.conf.d/50-cantio.conf"

DONE=()
MANUAL=()

die() { echo "BLAD: $*" >&2; exit 1; }
note() { DONE+=("$*"); }
# polecenia systemowe (w tescie tylko zapis do logu; CANTIO_FAIL=nazwa wymusza blad)
sys() {
  if [ -z "$TEST" ]; then "$@"; return; fi
  echo "$*" >> "$CMDLOG"
  if [ "${CANTIO_FAIL:-}" = "$1" ]; then return 1; fi
  return 0
}
# polecenie jako uzytkownik kiosku
# WSZYSTKIE odczyty i zapisy w katalogu uzytkownika ida przez as_user (root nie czyta jego plikow:
# dowiazanie symboliczne podstawione przez uzytkownika nie ujawni plikow roota)
as_user() {
  if [ -n "$TEST" ]; then echo "$*" >> "${CANTIO_USERLOG:-/dev/null}"; "$@"; else runuser -u "$USR" -- "$@"; fi
}

TRYB_ARG=""
for a in "$@"; do
  case "$a" in
    --tryb=serwer) TRYB_ARG=server ;;
    --tryb=desktop) TRYB_ARG=dual ;;
    *) die "nieznany argument: $a (dozwolone: --tryb=serwer albo --tryb=desktop)" ;;
  esac
done

[ -n "$TEST" ] || [ "$(id -u)" -eq 0 ] || die "uruchom jako root: sudo ./install.sh"
[ -f "$SRC/Cantio.Linux" ] || die "w $SRC brak pliku Cantio.Linux (uruchom z rozpakowanej paczki)"
[ -f "$SRC/cantio-run.sh" ] || die "w $SRC brak pliku cantio-run.sh"
[ -f "$SRC/cantio-start" ] || die "w $SRC brak pliku cantio-start"
[ -f "$SRC/cantio-tryb" ] || die "w $SRC brak pliku cantio-tryb (uruchom z rozpakowanej paczki instalacyjnej)"
# katalog z paczka musi lezec pod /root (domyslnie nieosiagalny dla innych kont, wiec nadrzedne katalogi sa zaufane)
if [ -z "$TEST" ]; then
  [ "${SRC#/root/}" != "$SRC" ] || die "install.sh musi lezec pod /root ($SRC). Rozpakuj paczke jako root do /root/cantio-install i uruchom stamtad."
  RS=$(stat -c '%u %a' /root) || die "nie mozna odczytac /root"
  [ "${RS%% *}" = 0 ] && [ $(( 0${RS#* } & 022 )) -eq 0 ] || die "/root nie nalezy do roota albo jest zapisywalny przez grupe/innych ($RS)."
fi
if [ -z "$TEST" ]; then
  id "$USR" >/dev/null 2>&1 || die "brak uzytkownika $USR (utworz go przy instalacji Debiana)"
  HOME_DIR=$(getent passwd "$USR" | cut -d: -f6)
else
  HOME_DIR=${CANTIO_HOME:?w trybie testowym podaj CANTIO_HOME}
fi
[ -n "$HOME_DIR" ] && [ -d "$HOME_DIR" ] || die "brak katalogu domowego uzytkownika $USR"
HOME_DIR=$(cd "$HOME_DIR" && pwd -P)

# --- 0. zaufanie do wlasnego katalogu (konto $USR nie moze podmienic skryptu uruchamianego jako root) ---
case "$SRC/" in "$HOME_DIR"/*) die "install.sh lezy w katalogu uzytkownika $USR ($SRC). Rozpakuj paczke jako root do /root/cantio-install i uruchom stamtad." ;; esac
if [ -z "$TEST" ]; then
  for p in "$SRC" "$SRC/install.sh"; do
    [ "$(stat -c %u "$p")" = 0 ] && [ -z "$(find "$p" -maxdepth 0 -perm /022)" ] \
      || die "$p nie nalezy do roota albo jest zapisywalny przez innych. Rozpakuj paczke jako root do /root/cantio-install i uruchom stamtad."
  done
fi

DEST="$HOME_DIR/cantio"
DATA="$HOME_DIR/.local/share/Cantio"
AUTO="$HOME_DIR/.config/openbox/autostart"
MENU="$HOME_DIR/.config/openbox/menu.xml"
check_links() {
  for p in "$HOME_DIR/.config" "$HOME_DIR/.config/openbox" "$AUTO" "$MENU" "$DEST" "$HOME_DIR/.local" "$HOME_DIR/.local/share" "$DATA"; do
    [ ! -L "$p" ] || die "$p jest dowiazaniem symbolicznym - przerywam bez zmian"
  done
}
check_links

# --- tryb pracy: pytanie przed jakakolwiek zmiana w systemie (zla odpowiedz = die) ---
CUR=$(as_user cat "$DATA/initial_mode.cfg" 2>/dev/null | tr -d '[:space:]' | tr '[:upper:]' '[:lower:]' || true)
case "$CUR" in dual|server) ;; *) CUR="" ;; esac
if [ -n "$TRYB_ARG" ]; then
  WANT=$TRYB_ARG
else
  DEF=${CUR:-server}
  printf 'Tryb pracy Cantio:\n  1) serwer  - sam ekran projekcji, sterowanie z Pilota (minipc bez klawiatury)\n  2) desktop - okno operatora (klawiatura i mysz) + projekcja na drugim ekranie\n'
  printf 'Tryb zmienisz pozniej w programie (USTAWIENIA -> Tryb serwerowy), w Pilocie albo ponownym uruchomieniem:\n  sudo ./install.sh --tryb=serwer  albo  sudo ./install.sh --tryb=desktop\n'
  printf 'Wybierz 1 lub 2 [Enter = %s]: ' "$([ "$DEF" = dual ] && echo desktop || echo serwer)"
  read -r ANS || true  # EOF bez konca linii: ANS zawiera to, co przeczytano
  echo
  case "$ANS" in
    1) WANT=server ;;
    2) WANT=dual ;;
    "") WANT=$DEF ;;
    *) die "nieprawidlowy wybor: $ANS (wpisz 1, 2 albo Enter) - przerywam bez zmian" ;;
  esac
fi

# --- 1. pakiety ---
if [ -z "$TEST" ]; then
  export DEBIAN_FRONTEND=noninteractive
  apt-get update -qq
  apt-get install -y libfontconfig1 libx11-6 libice6 libsm6 fonts-lato \
    unclutter x11-xserver-utils plymouth plymouth-themes iw systemd-timesyncd dnsmasq-base nftables
else
  echo "apt-get install libs unclutter x11-xserver-utils plymouth iw systemd-timesyncd dnsmasq-base nftables" >> "$CMDLOG"
fi
echo "pakiety apt: sprawdzone/zainstalowane"

# --- 2. program w ~cantio/cantio (bez install.sh; kopia tylko przy roznicy) ---
as_user mkdir -p "$DEST"
# porownanie sum kontrolnych: katalog uzytkownika czytany jako uzytkownik
SUMS='cd "$1" && find . -type f ! -path ./install.sh ! -path ./cantio-tryb -print0 | sort -z | xargs -0 -r sha256sum'
if [ "$(bash -c "$SUMS" _ "$SRC")" != "$(as_user bash -c "$SUMS" _ "$DEST" 2>/dev/null)" ]; then
  # tar kasuje plik przed zapisem, wiec dziala takze przy uruchomionym programie ("Text file busy")
  tar -C "$SRC" --exclude=./install.sh --exclude=./cantio-tryb -cf - . | as_user tar -C "$DEST" -xf -
  note "program skopiowany do $DEST"
fi
as_user chmod +x "$DEST/Cantio.Linux" "$DEST/cantio-run.sh" "$DEST/cantio-start"
as_user chmod -R go-w "$DEST"

# --- 2b. tryb pracy w katalogu danych (zapis tylko przy roznicy) ---
check_links
as_user mkdir -p -m 700 "$DATA"   # -m tylko dla nowego katalogu (D1a); istniejącego nie ruszamy
if [ "$CUR" != "$WANT" ]; then
  printf '%s\n' "$WANT" | as_user tee "$DATA/initial_mode.cfg" >/dev/null
  note "tryb pracy: $([ "$WANT" = dual ] && echo desktop || echo serwer)"
fi

# --- 3. autostart Openbox (kazdy wpis tylko, jesli go brak) ---
check_links   # powtornie tuz przed dotknieciem autostartu (od pierwszego sprawdzenia minelo apt-get)
as_user mkdir -p "$HOME_DIR/.config/openbox"
[ -f "$AUTO" ] || as_user touch "$AUTO"
# migracja: stary wpis ze sciezka /opt/cantio (instalacja reczna z etapu 2) zastepujemy nowym
if as_user grep -Eq '^[^#]*/opt/cantio' "$AUTO"; then
  KEEP=$(as_user grep -Ev '^[^#]*/opt/cantio' "$AUTO" || true)
  printf '%s' "$KEEP${KEEP:+$'\n'}" | as_user tee "$AUTO" >/dev/null
  note "autostart: usunieto stary wpis z /opt/cantio"
fi
# shortcut: wzorzec dopasowuje obecnosc wpisu; recznie zmieniona wersja jest respektowana
add_line() { # wzorzec-ERE linia
  if ! as_user grep -Eq "$1" "$AUTO"; then
    ! as_user test -s "$AUTO" || [ -z "$(as_user tail -c1 "$AUTO")" ] || echo | as_user tee -a "$AUTO" >/dev/null
    printf '%s\n' "$2" | as_user tee -a "$AUTO" >/dev/null
    note "autostart: $2"
  fi
}
add_line '^xset s off( |$)'          'xset s off -dpms'
add_line '^xset s noblank'           'xset s noblank'
add_line '^xsetroot '                'xsetroot -solid black'
add_line '^unclutter'                'unclutter -idle 1 &'
add_line '^[^#]*cantio-run\.sh'      'CANTIO_BIN="$HOME/cantio/Cantio.Linux" "$HOME/cantio/cantio-run.sh" &'
# menu pulpitu (prawy klik): "Uruchom Cantio" po Ctrl+Q. Wlasny menu.xml zastepuje domyslne menu Openboxa,
# wiec pozycje dopisujemy na gorze KOPII domyslnego (terminal i reszta zostaja); istniejacy menu.xml uzytkownika
# dostaje tylko te pozycje (gdy jej brak). Bez domyslnego menu (brak Openboxa): male menu z terminalem.
check_links
if ! as_user grep -q 'cantio-start' "$MENU" 2>/dev/null; then
  ITEM='<item label="Uruchom Cantio"><action name="Execute"><command>'"$DEST/cantio-start"'</command></action></item><separator/>'
  if as_user test -f "$MENU"; then BASE=$(as_user cat "$MENU")
  elif [ -f "$R/etc/xdg/openbox/menu.xml" ]; then BASE=$(cat "$R/etc/xdg/openbox/menu.xml")
  else BASE=$'<openbox_menu>\n<menu id="root-menu" label="Openbox">\n<item label="Terminal"><action name="Execute"><command>x-terminal-emulator</command></action></item>\n</menu>\n</openbox_menu>'; fi
  NEW=$(printf '%s\n' "$BASE" | sed -E "0,/<menu id=\"root-menu\"[^>]*>/s||&\n$ITEM|")
  if [ "$NEW" != "$BASE" ]; then
    printf '%s\n' "$NEW" | as_user tee "$MENU" >/dev/null
    note "menu pulpitu Openbox: pozycja Uruchom Cantio (prawy klik)"
  else MANUAL+=("$MENU nie ma menu root-menu - dopisz recznie pozycje: exec $DEST/cantio-start"); fi
fi
[ ! -e "$R/opt/cantio" ] || dpkg -S /opt/cantio >/dev/null 2>&1 || MANUAL+=("mozna usunac stara instalacje: sudo rm -rf /opt/cantio (po restarcie minipc; dziala juz kopia w ~$USR/cantio)")

# --- 4. cichy start: GRUB (zapis atomowy, walidacja skladni) ---
if [ -f "$GRUB" ]; then
  GTMP=$(mktemp "$GRUB.XXXXXX")
  WANT="quiet splash loglevel=0 systemd.show_status=false rd.udev.log_level=0 vt.global_cursor_default=0" \
  awk '
    BEGIN { n = split(ENVIRON["WANT"], w, " ") }
    /^GRUB_TIMEOUT=/       { print "GRUB_TIMEOUT=0"; t = 1; next }
    /^GRUB_TIMEOUT_STYLE=/ { print "GRUB_TIMEOUT_STYLE=hidden"; s = 1; next }
    /^GRUB_CMDLINE_LINUX_DEFAULT=/ {
      c = 1; v = substr($0, 28); q = ""; rest = ""
      if (match(v, /^"[^"]*"/) || match(v, /^\047[^\047]*\047/)) { q = substr(v, 2, RLENGTH - 2); rest = substr(v, RLENGTH + 1) }
      else { match(v, /^[^ \t#]*/); q = substr(v, 1, RLENGTH); rest = substr(v, RLENGTH + 1) }
      m = split(q, a, " "); add = ""
      for (i = 1; i <= n; i++) { f = 0; for (j = 1; j <= m; j++) if (a[j] == w[i]) f = 1; if (!f) add = add " " w[i] }
      if (add == "") print; else { sub(/^ /, "", add); print "GRUB_CMDLINE_LINUX_DEFAULT=\"" (q == "" ? "" : q " ") add "\"" rest }
      next }
    { print }
    END {
      if (!t) print "GRUB_TIMEOUT=0"
      if (!s) print "GRUB_TIMEOUT_STYLE=hidden"
      if (!c) print "GRUB_CMDLINE_LINUX_DEFAULT=\"" ENVIRON["WANT"] "\""
    }' "$GRUB" > "$GTMP"
  if ! cmp -s "$GRUB" "$GTMP"; then
    sh -n "$GTMP" || { rm -f "$GTMP"; die "zmieniony plik GRUB nie przeszedl kontroli skladni - /etc/default/grub bez zmian"; }
    [ -e "$GRUB.cantio-backup" ] || cp -p "$GRUB" "$GRUB.cantio-backup"
    chmod --reference="$GRUB" "$GTMP"
    mv -f "$GTMP" "$GRUB"
    note "GRUB: cichy start (kopia: /etc/default/grub.cantio-backup)"
    sys update-grub || MANUAL+=("update-grub nie powiodl sie - uruchom recznie: sudo update-grub")
  else
    rm -f "$GTMP"
  fi
else
  MANUAL+=("brak /etc/default/grub - cichy start GRUB pominiety")
fi

# --- 5. cichy start: sysctl i Plymouth (blad = wpis w MANUAL, nie przerwanie) ---
SYSCTL_WANT='kernel.printk = 3 3 3 3'
if [ "$(cat "$SYSCTL" 2>/dev/null)" != "$SYSCTL_WANT" ]; then
  mkdir -p "$(dirname "$SYSCTL")"
  echo "$SYSCTL_WANT" > "$SYSCTL"
  note "sysctl: kernel.printk = 3 3 3 3"
  sys sysctl -q -p "$SYSCTL" || MANUAL+=("sysctl nie zastosowal $SYSCTL od razu - zadziala po restarcie")
fi

if [ -n "$TEST" ]; then THEME=${CANTIO_TEST_THEME:-}; else THEME=$(plymouth-set-default-theme 2>/dev/null || true); fi
if [ "$THEME" != "bgrt" ]; then
  # -R przebudowuje tez initramfs
  if sys plymouth-set-default-theme -R bgrt; then note "Plymouth: motyw bgrt (initramfs przebudowany)"
  else MANUAL+=("Plymouth: sudo plymouth-set-default-theme -R bgrt nie powiodlo sie - powtorz recznie"); fi
fi

# --- 6. Wi-Fi bez oszczednosci energii (ping 80 ms i Pilot nie widzial komputera) i zegar przez NTP ---
# Regula udev: ENV{DEVTYPE}=="wlan" - jadro oznacza tak karty bezprzewodowe niezaleznie od nazwy (wlan0, wlp3s0, wlx...).
put_file() { # sciezka tresc opis - zapis tylko przy roznicy
  if [ "$(cat "$1" 2>/dev/null)" != "$2" ]; then
    mkdir -p "$(dirname "$1")"; printf '%s\n' "$2" > "$1"; note "$3"
  fi
}
put_file "$R/etc/udev/rules.d/70-cantio-wifi-powersave.rules" \
  'ACTION=="add", SUBSYSTEM=="net", ENV{DEVTYPE}=="wlan", RUN+="/usr/sbin/iw dev $name set power_save off"' \
  "Wi-Fi: regula udev wylaczajaca oszczedzanie energii"
# NetworkManager: wifi.powersave 2 = wylaczone
if [ -d "$R/etc/NetworkManager/conf.d" ]; then
  put_file "$R/etc/NetworkManager/conf.d/70-cantio-wifi-powersave.conf" $'[connection]\nwifi.powersave = 2' \
    "Wi-Fi: NetworkManager wifi.powersave = 2"
fi
# od razu na obecnych kartach (tylko gdy oszczedzanie wlaczone, wiec drugi przebieg nic nie zmienia)
if [ -n "$TEST" ]; then WIFI=${CANTIO_WIFI_IFACES:-}; else WIFI=$(iw dev 2>/dev/null | awk '$1=="Interface"{print $2}' || true); fi
while read -r w; do
  # p2p-dev-* (wirtualny interfejs P2P wpa_supplicant) jest w `iw dev`, ale nie ma power_save - get zawodzi
  case "$w" in ""|p2p-dev-*) continue ;; esac
  if [ -n "$TEST" ]; then PS=${CANTIO_WIFI_PS:-on}; else PS=$(iw dev "$w" get power_save 2>/dev/null | awk '{print $NF}' || true); fi
  [ "$PS" != off ] || continue
  if sys /usr/sbin/iw dev "$w" set power_save off; then note "Wi-Fi $w: oszczedzanie energii wylaczone teraz; po restarcie wylacza je regula udev"
  else MANUAL+=("Wi-Fi $w: sudo iw dev $w set power_save off nie powiodlo sie - powtorz recznie"); fi
done <<< "$(echo "$WIFI" | tr ' ' '\n')"
if [ -n "$TEST" ]; then NTP=${CANTIO_NTP:-no}; else NTP=$(timedatectl show -p NTP --value 2>/dev/null || true); fi
if [ "$NTP" != yes ]; then
  if sys timedatectl set-ntp true; then note "zegar: NTP wlaczone (timedatectl set-ntp true)"
  else MANUAL+=("NTP: sudo timedatectl set-ntp true nie powiodlo sie - sprawdz timedatectl i pakiet systemd-timesyncd"); fi
fi

# --- 6b. hotspot (etap 4): narzedzie cantio-tryb (tylko przy zmianie tresci/trybu) i domena regulacyjna PL ---
# Trybu sieci NIE przelaczamy: w domu zostaje siec domowa, w kosciele: sudo cantio-tryb kosciol.
TRYB="$R/usr/local/sbin/cantio-tryb"
if ! cmp -s "$SRC/cantio-tryb" "$TRYB" 2>/dev/null || [ "$(stat -c %a "$TRYB")" != 755 ]; then
  mkdir -p "$(dirname "$TRYB")"
  install -m 755 "$SRC/cantio-tryb" "$TRYB.new" && mv -f "$TRYB.new" "$TRYB"
  note "narzedzie: $TRYB (sudo cantio-tryb kosciol|dom|haslo|nazwa)"
fi
# bez kraju (00) pasmo 2,4 GHz bywa z flaga no-IR i AP nie nadaje; zadziala po restarcie (modul cfg80211)
REGDOM="$R/etc/modprobe.d/cantio-regdom.conf"; REGWANT='options cfg80211 ieee80211_regdom=PL'
if [ "$(cat "$REGDOM" 2>/dev/null)" != "$REGWANT" ]; then
  put_file "$REGDOM" "$REGWANT" "Wi-Fi: domena regulacyjna PL ($REGDOM)"
  MANUAL+=("domena regulacyjna PL zadziala po restarcie (sudo reboot); sprawdz: iw reg get")
fi

# --- 7. autologin LightDM (tylko nasz plik, tylko gdy go brak) ---
if [ -d "$R/etc/lightdm" ]; then
  if [ ! -e "$LIGHTDM" ]; then
    mkdir -p "$(dirname "$LIGHTDM")"
    printf '[Seat:*]\nautologin-user=%s\nautologin-session=openbox\n' "$USR" > "$LIGHTDM"
    note "autologin LightDM: $USR (sesja openbox)"
  fi
  if grep -Eqs '^[[:space:]]*autologin-user=' "$R/etc/lightdm/lightdm.conf"; then
    MANUAL+=("/etc/lightdm/lightdm.conf ma wlasne autologin-user - sprawdz, czy to $USR (ma pierwszenstwo przed naszym plikiem)")
  fi
else
  MANUAL+=("brak LightDM: sudo apt install xorg openbox lightdm, potem uruchom ten skrypt ponownie")
fi
[ -n "$TEST" ] || command -v openbox >/dev/null 2>&1 || MANUAL+=("brak Openboxa: sudo apt install xorg openbox lightdm, potem ponownie ten skrypt")

MANUAL+=("baza startowa jest w paczce - program skopiuje ja przy pierwszym starcie; wlasna baze mozna wgrac przez aktualizuj-minipc.ps1 -Baza")
MANUAL+=("uruchom ponownie (sudo reboot); BIOS: opcja AC Back / Power On after Power Failure = Always On")
MANUAL+=("awaryjnie: GRUB jest ukryty (czas 0). Esc/Shift zaraz po logo bywa zawodny na UEFI - miej pod reka pendrive ratunkowy (live Debian) albo przy sprawnym systemie zmien GRUB_TIMEOUT w /etc/default/grub")
MANUAL+=("w kosciele (hotspot dla Pilota): sudo cantio-tryb kosciol; powrot: sudo cantio-tryb dom; stan: sudo cantio-tryb")

echo
echo "=== Zrobione ==="
if [ "${#DONE[@]}" -eq 0 ]; then echo "(nic - wszystko bylo juz ustawione)"; else printf ' - %s\n' "${DONE[@]}"; fi
echo "Tryb pracy: $([ "$WANT" = dual ] && echo desktop || echo serwer) - zmiana: USTAWIENIA w programie, Pilot albo install.sh --tryb=serwer|desktop"
echo "=== Zostalo recznie ==="
printf ' - %s\n' "${MANUAL[@]}"
