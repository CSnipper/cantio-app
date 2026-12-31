#!/usr/bin/env bash
# Obraz instalacyjny Cantio z oficjalnego netinst Debiana 13. Uruchamiac jako root w Debianie 13 (np. WSL):
#   zbuduj-iso.sh <debian-13.x-amd64-netinst.iso> <Cantio.Linux-instalacja.tar.gz> <wynik.iso>
# Wymaga: xorriso debootstrap dpkg-dev. Sume i podpis netinst sprawdza wolajacy (SHA256SUMS.sign, klucz Debian CD).
# Pakiety spoza netinst sciaga apt (z kontrola podpisow Debiana) i trafiaja na obraz: instalacja nie potrzebuje internetu.
set -euo pipefail
NETINST=$(readlink -f "$1"); PACZKA=$(readlink -f "$2"); WYNIK=$(readlink -m "$3")
TU=$(cd "$(dirname "$0")" && pwd)
R=${CANTIO_ISO_ROBOCZY:-/srv/iso/robocze}
export DEBIAN_FRONTEND=noninteractive
# to samo, co instaluje install.sh, plus grafika, siec i kreator
PAKIETY="xorg openbox lightdm network-manager wpasupplicant zenity udisks2 exfatprogs sudo procps libicu76 libssl3t64 ca-certificates \
libfontconfig1 libx11-6 libxext6 libxrandr2 libxi6 libxcursor1 libice6 libsm6 fonts-lato unclutter x11-xserver-utils plymouth plymouth-themes iw \
systemd-timesyncd dnsmasq-base nftables"

rm -rf "$R/cd"; mkdir -p "$R/cd/repo"
# --- pakiety: czysty system bazowy, w nim samo pobranie zaleznosci ---
if [ ! -f "$R/chroot/gotowy" ]; then
  rm -rf "$R/chroot"; debootstrap --variant=minbase trixie "$R/chroot" http://deb.debian.org/debian >/dev/null
  printf '%s\n' 'deb http://deb.debian.org/debian trixie main non-free-firmware' 'deb http://deb.debian.org/debian trixie-updates main non-free-firmware' \
    'deb http://security.debian.org/debian-security trixie-security main non-free-firmware' > "$R/chroot/etc/apt/sources.list"
  : > "$R/chroot/gotowy"
fi
cp /etc/resolv.conf "$R/chroot/etc/resolv.conf"
chroot "$R/chroot" apt-get update -qq
# shellcheck disable=SC2086
chroot "$R/chroot" apt-get install -y -qq --download-only $PAKIETY >/dev/null
# takze pakiety bazowe: gdy netinst jest starszy niz archiwum, zaleznosc na nowsza biblioteke musi sie dac spelnic bez internetu
# shellcheck disable=SC2046
chroot "$R/chroot" apt-get install -y -qq --reinstall --download-only $(chroot "$R/chroot" dpkg-query -W -f '${Package}\n') >/dev/null
cp "$R/chroot/var/cache/apt/archives/"*.deb "$R/cd/repo/"
echo "$PAKIETY" > "$R/cd/repo/lista.txt"
(cd "$R/cd/repo" && dpkg-scanpackages -m . /dev/null 2>/dev/null > Packages && gzip -9k Packages)
echo "pakietow: $(ls "$R/cd/repo/"*.deb | wc -l), $(du -sm "$R/cd/repo" | cut -f1) MB"

# --- pliki Cantio ---
cp "$PACZKA" "$R/cd/Cantio.Linux-instalacja.tar.gz"
for f in preseed.cfg dysk-wybor.sh cantio.templates dysk-rozruchowy.sh po-instalacji.sh wewnatrz.sh cantio-kreator cantio-siec; do tr -d '\r' < "$TU/$f" > "$R/cd/$f"; done
chmod 755 "$R/cd/"*.sh "$R/cd/cantio-"*

# --- menu (bez odliczania: nic sie nie zacznie samo) ---
mkdir -p "$R/menu"
ARG="auto=true priority=critical language=pl country=PL locale=pl_PL.UTF-8 keymap=pl file=/cdrom/cantio/preseed.cfg"
cat > "$R/menu/isolinux.cfg" <<I
path
default vesamenu.c32
prompt 0
timeout 0
menu background splash.png
menu title Cantio
menu color title * #FFFFFFFF *
menu color border * #00000000 #00000000 none
menu color sel * #ffffffff #76a1d0ff *
menu color tabmsg * #ffffffff #00000000 *
menu vshift 12
label dysk
  menu label Nie instaluj - uruchom system z dysku
  menu default
  localboot -1
label cantio
  menu label Zainstaluj Cantio - KASUJE CALY DYSK
  kernel /install.amd/vmlinuz
  append vga=788 initrd=/install.amd/gtk/initrd.gz $ARG --- quiet
label cantiotekst
  menu label Zainstaluj Cantio (tryb tekstowy) - KASUJE CALY DYSK
  kernel /install.amd/vmlinuz
  append vga=788 initrd=/install.amd/initrd.gz $ARG --- quiet
I
cat > "$R/menu/grub.cfg" <<G
if loadfont \$prefix/font.pf2 ; then
  set gfxmode=800x600
  set gfxpayload=keep
  insmod efi_gop
  insmod efi_uga
  insmod video_bochs
  insmod video_cirrus
  insmod gfxterm
  insmod png
  terminal_output gfxterm
fi
set timeout=-1
set menu_color_normal=white/black
set menu_color_highlight=black/light-gray
menuentry "Nie instaluj - wyjdz do menu startowego komputera" { exit }
menuentry "Zainstaluj Cantio - KASUJE CALY DYSK" {
  linux /install.amd/vmlinuz vga=788 $ARG --- quiet
  initrd /install.amd/gtk/initrd.gz
}
menuentry "Zainstaluj Cantio (tryb tekstowy) - KASUJE CALY DYSK" {
  linux /install.amd/vmlinuz vga=788 $ARG --- quiet
  initrd /install.amd/initrd.gz
}
G

# --- przepakowanie z zachowaniem rozruchu (BIOS, UEFI, podpisany shim, pendrive) ---
rm -f "$WYNIK"
xorriso -indev "$NETINST" -outdev "$WYNIK" -boot_image any replay \
  -map "$R/cd" /cantio -map "$R/menu/isolinux.cfg" /isolinux/isolinux.cfg -map "$R/menu/grub.cfg" /boot/grub/grub.cfg \
  -chown_r 0 /cantio -- -chgrp_r 0 /cantio -- -commit > "$R/xorriso.log" 2>&1 || { tail -20 "$R/xorriso.log"; rm -f "$WYNIK"; exit 1; }
ls -la "$WYNIK"; sha256sum "$WYNIK"; xorriso -indev "$WYNIK" -report_el_torito plain 2>/dev/null | grep -i "boot img" || true
