#!/bin/sh
# Instalator Debiana, przed podzialem dysku (partman/early_command): jeden dysk = bez pytania, kilka = jasne pytanie.
# Pendrive instalacyjny i dyski mniejsze niz 8 GB sa pomijane. Zgoda na skasowanie pada pozniej (partman/confirm, domyslnie "Nie").
. /usr/share/debconf/confmodule
nosnik() { # urzadzenie bloku pod /cdrom -> nazwa calego dysku
  d=$(awk '$2=="/cdrom"{print $1; exit}' /proc/mounts); d=$(readlink -f "$d"); d=${d##*/}
  [ -e "/sys/class/block/$d/partition" ] && d=$(readlink -f "/sys/class/block/$d/..") && d=${d##*/}
  echo "$d"
}
POMIN=$(nosnik); KODY=""; OPISY=""; ILE=0
for u in $(list-devices disk); do
  n=${u##*/}; s=$(cat "/sys/class/block/$n/size" 2>/dev/null || echo 0)
  [ "$n" != "$POMIN" ] && [ "$s" -ge 15625000 ] || continue
  m=$(cat "/sys/class/block/$n/device/model" 2>/dev/null | sed 's/,/ /g; s/  */ /g; s/ *$//')
  t=""; readlink -f "/sys/class/block/$n" | grep -q /usb && t=" (USB)"
  ILE=$((ILE + 1)); KODY="$KODY${KODY:+, }$u"; OPISY="$OPISY${OPISY:+, }$((s / 1953125)) GB - ${m:-dysk}$t"
done
[ "$ILE" -gt 0 ] || exit 0   # nic nie pasuje: pyta zwykly instalator Debiana
W=$KODY
if [ "$ILE" -gt 1 ]; then
  debconf-loadtemplate cantio /cdrom/cantio/cantio.templates
  db_subst cantio/dysk KODY "$KODY"; db_subst cantio/dysk OPISY "$OPISY"
  db_input critical cantio/dysk || true
  db_go || true
  db_get cantio/dysk; W=$RET
fi
db_set partman-auto/disk "$W"
db_fset partman-auto/disk seen true
exit 0
