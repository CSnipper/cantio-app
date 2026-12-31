#!/bin/sh
# Instalator Debiana, przed podzialem dysku (partman/early_command): jeden dysk wewnetrzny = bez pytania, kilka albo sam USB = jasne pytanie.
# Pendrive instalacyjny i dyski mniejsze niz 8 GB sa pomijane. Zgoda na skasowanie: domyslnie "Nie", a "Nie" wylacza komputer.
. /usr/share/debconf/confmodule
nosnik() { # urzadzenie bloku pod /cdrom -> nazwa calego dysku
  d=$(awk '$2=="/cdrom"{print $1; exit}' /proc/mounts); d=$(readlink -f "$d"); d=${d##*/}
  [ -e "/sys/class/block/$d/partition" ] && d=$(readlink -f "/sys/class/block/$d/..") && d=${d##*/}
  echo "$d"
}
POMIN=$(nosnik); KODY=""; OPISY=""; ILE=0; USB=0; LISTA=/tmp/cantio-dyski; : > $LISTA
for u in $(list-devices disk); do
  n=${u##*/}; s=$(cat "/sys/class/block/$n/size" 2>/dev/null || echo 0)
  [ "$n" != "$POMIN" ] && [ "$s" -ge 15625000 ] || continue
  m=$(cat "/sys/class/block/$n/device/model" 2>/dev/null | sed 's/,/ /g; s/  */ /g; s/ *$//')
  t=""; readlink -f "/sys/class/block/$n" | grep -q /usb && t=" (USB)" && USB=1
  o="$((s / 1953125)) GB - ${m:-dysk}$t"; echo "$u $o" >> $LISTA
  ILE=$((ILE + 1)); KODY="$KODY${KODY:+, }$u"; OPISY="$OPISY${OPISY:+, }$o"
done
[ "$ILE" -gt 0 ] || exit 0   # nic nie pasuje: pyta zwykly instalator Debiana
W=$KODY
debconf-loadtemplate cantio /cdrom/cantio/cantio.templates
# przy powtorce kroku pytania maja pasc od nowa, bez starej zgody
for q in cantio/dysk cantio/kasuj cantio/przerwano; do db_fset $q seen false || true; done
db_set cantio/kasuj false || true
db_set partman/confirm false && db_fset partman/confirm seen false || true
przerwij() {
  db_input critical cantio/przerwano || true
  db_go || true
  poweroff; sleep 60; exit 1
}
if [ "$ILE" -gt 1 ] || [ "$USB" = 1 ]; then
  db_subst cantio/dysk KODY "$KODY"; db_subst cantio/dysk OPISY "$OPISY"
  db_input critical cantio/dysk || true
  db_go || true
  db_get cantio/dysk; W=$RET
fi
[ -n "$W" ] && grep -q "^$W " $LISTA || przerwij   # tylko dysk z pokazanej listy
db_subst cantio/kasuj DYSK "$(sed -n "s|^$W ||p" $LISTA)"
db_input critical cantio/kasuj || true
db_go || true
db_get cantio/kasuj
[ "$RET" = true ] || przerwij
# zgoda juz padla, z nazwa dysku: Debian nie pyta drugi raz
# shortcut: zgoda obowiazuje do konca instalatora, takze gdy ktos po bledzie wejdzie w reczny podzial dyskow
for p in partman/confirm partman/confirm_nooverwrite; do db_set $p true && db_fset $p seen true || true; done
db_set partman-auto/disk "$W"
db_fset partman-auto/disk seen true
exit 0
