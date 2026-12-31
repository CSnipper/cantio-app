#!/bin/sh
# Instalator Debiana, po zainstalowaniu systemu bazowego: GRUB (BIOS) trafia na dysk z /target.
. /usr/share/debconf/confmodule
cz=$(awk '$2=="/target"{print $1; exit}' /proc/mounts)
cz=$(readlink -f "$cz"); n=${cz##*/}
d=$(readlink -f "/sys/class/block/$n/.."); d=/dev/${d##*/}
if [ -b "$d" ]; then
  db_set grub-installer/bootdev "$d"
  db_fset grub-installer/bootdev seen true
  log-output -t cantio echo "GRUB: $d"
fi
exit 0
