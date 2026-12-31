#!/usr/bin/env bash
# W nowym systemie (chroot instalatora): pakiety z obrazu, install.sh, kreator pierwszego uruchomienia. Bez internetu.
set -eu
umask 022
O=/root/cantio-obraz
export DEBIAN_FRONTEND=noninteractive
echo cantio > /etc/hostname
grep -q '127.0.1.1' /etc/hosts && sed -i 's/^127\.0\.1\.1.*/127.0.1.1\tcantio/' /etc/hosts || printf '127.0.1.1\tcantio\n' >> /etc/hosts

# _apt musi czytac pakiety, a /root jest zamkniety
mkdir -p /var/cache/cantio-repo; mv "$O/repo/"* /var/cache/cantio-repo/
: > /etc/apt/sources.list
echo 'deb [trusted=yes] file:/var/cache/cantio-repo ./' > /etc/apt/sources.list.d/cantio-obraz.list
apt-get update
apt-get install -y $(cat /var/cache/cantio-repo/lista.txt)

# kreator przed petla Cantio; install.sh zostawia istniejacy wpis z cantio-run.sh bez zmian
runuser -u cantio -- mkdir -p /home/cantio/.config/openbox
runuser -u cantio -- tee /home/cantio/.config/openbox/autostart >/dev/null <<'A'
( [ ! -x /usr/local/bin/cantio-kreator ] || /usr/local/bin/cantio-kreator; CANTIO_BIN="$HOME/cantio/Cantio.Linux" "$HOME/cantio/cantio-run.sh" ) &
A
install -m 755 "$O/cantio-kreator" /usr/local/bin/cantio-kreator
install -m 755 "$O/cantio-siec" /usr/local/sbin/cantio-siec
echo 'cantio ALL=(root) NOPASSWD: /usr/local/sbin/cantio-siec' > /etc/sudoers.d/cantio-kreator
chmod 440 /etc/sudoers.d/cantio-kreator; visudo -cq
install -d -m 700 /var/lib/cantio; : > /var/lib/cantio/kreator-trwa

mkdir -p /root/cantio-install
tar --no-same-owner --no-same-permissions -xzf "$O/Cantio.Linux-instalacja.tar.gz" -C /root/cantio-install
bash /root/cantio-install/install.sh --tryb=serwer

# zrodla Debiana na przyszlosc (gdy komputer bedzie mial internet); obraz przestaje byc zrodlem
rm -rf /etc/apt/sources.list.d/cantio-obraz.list /var/cache/cantio-repo /var/lib/apt/lists/*
cat > /etc/apt/sources.list <<'A'
deb http://deb.debian.org/debian trixie main non-free-firmware
deb http://deb.debian.org/debian trixie-updates main non-free-firmware
deb http://security.debian.org/debian-security trixie-security main non-free-firmware
A
apt-get clean
echo "=== gotowe"
