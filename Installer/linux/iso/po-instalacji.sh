#!/bin/sh
# Instalator Debiana (late_command): kopiuje na nowy system pakiety i Cantio z obrazu, reszta w chroot (wewnatrz.sh).
. /usr/share/debconf/confmodule
LOG=/target/var/log/cantio-instalacja.log
debconf-loadtemplate cantio /cdrom/cantio/cantio.templates
db_progress INFO cantio/postep || true
if mkdir -p /target/root/cantio-obraz \
  && cp -r /cdrom/cantio/repo /cdrom/cantio/Cantio.Linux-instalacja.tar.gz /cdrom/cantio/wewnatrz.sh \
       /cdrom/cantio/cantio-kreator /cdrom/cantio/cantio-siec /target/root/cantio-obraz/ \
  && in-target bash -c 'bash /root/cantio-obraz/wewnatrz.sh >/var/log/cantio-instalacja.log 2>&1'; then
  rm -rf /target/root/cantio-obraz /target/root/cantio-install
  exit 0
fi
db_subst cantio/blad POWOD "$(tail -n 1 "$LOG" 2>/dev/null | cut -c1-200)"
db_input critical cantio/blad || true
db_go || true
exit 1
