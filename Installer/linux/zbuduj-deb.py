"""Paczka .deb z WYDANEJ paczki Linuksa (te same bajty programu). Działa na Windowsie, bez dpkg; wymaga Pillow (ikona).

  python Installer/linux/zbuduj-deb.py <Cantio.Linux-X.Y-linux-x64.tar.gz> <katalog wyjściowy>

Program trafia do /opt/cantio (root), pętla bez linii PETLA_WERSJA: program widzi, że nie może aktualizować się sam
(pendrive, Pilot), bo /opt aktualizuje dpkg. Dane użytkownika w ~/.local/share/Cantio nie należą do paczki.
"""
import hashlib, io, json, re, sys, tarfile, time
from pathlib import Path
from PIL import Image

TU = Path(__file__).resolve().parent
REPO = TU.parent.parent
POMIN = {"cantio-aktualizuj.sh", "cantio-start"}          # aktualizacja i menu kiosku (~/cantio)
WYKONYWALNE = {"Cantio.Linux", "cantio-run.sh", "createdump"}
ZALEZNOSCI = ("libc6 (>= 2.35), libgcc-s1, libstdc++6, zlib1g, libssl3t64 | libssl3, "
              "libicu76 | libicu74 | libicu72 | libicu78 | libicu77 | libicu70, "
              "libfontconfig1, libx11-6, libxext6, libxrandr2, libxi6, libxcursor1, libice6, libsm6, zenity")
LICENCJA = "Cantio, https://github.com/CSnipper/cantio-app\nCopyright (c) CSnipper\nLicense: MIT\n"


def zbuduj(paczka: Path, wyjscie: Path) -> Path:
    pliki: dict[str, tuple[bytes, int]] = {}
    with tarfile.open(paczka) as t:
        for w in t:
            nazwa = w.name.removeprefix("./")
            if w.isdir() or nazwa in POMIN:
                continue
            if not w.isfile() or ".." in Path(nazwa).parts:
                sys.exit(f"Nieoczekiwany wpis w paczce: {w.name}")
            pliki["opt/cantio/" + nazwa] = (t.extractfile(w).read(), 0o755 if nazwa in WYKONYWALNE else 0o644)

    wersja = json.loads(pliki["opt/cantio/cantio-paczka.json"][0])["version"]
    if not re.fullmatch(r"\d+(\.\d+)+", wersja):
        sys.exit(f"Zła wersja w manifeście: {wersja}")
    petla, prawa = pliki["opt/cantio/cantio-run.sh"]
    petla, ile = re.subn(rb"(?m)^PETLA_WERSJA=.*\n", b"", petla)
    if ile != 1:
        sys.exit("cantio-run.sh: oczekiwano dokładnie jednej linii PETLA_WERSJA")
    pliki["opt/cantio/cantio-run.sh"] = (petla, prawa)

    def tekst(sciezka):   # checkout na Windowsie może mieć CRLF
        return sciezka.read_bytes().replace(b"\r\n", b"\n")
    pliki["usr/bin/cantio"] = (tekst(TU / "deb/cantio"), 0o755)
    pliki["usr/share/applications/cantio.desktop"] = (tekst(TU / "deb/cantio.desktop"), 0o644)
    pliki["usr/share/doc/cantio/copyright"] = (LICENCJA.encode(), 0o644)
    ikona = Image.open(REPO / "Cantio/cantio.ico")
    for r in (32, 48, 64, 128, 256):
        ikona.size = (r, r)
        png = io.BytesIO()
        ikona.convert("RGBA").save(png, "PNG")
        pliki[f"usr/share/icons/hicolor/{r}x{r}/apps/cantio.png"] = (png.getvalue(), 0o644)

    kontrolny = (f"Package: cantio\nVersion: {wersja}\nArchitecture: amd64\nSection: misc\nPriority: optional\n"
                 f"Maintainer: CSnipper <csnipper@users.noreply.github.com>\nHomepage: https://cantio.app\n"
                 f"Installed-Size: {sum(len(d) for d, _ in pliki.values()) // 1024}\n"
                 f"Depends: {ZALEZNOSCI}\nRecommends: udisks2\n"
                 "Description: Wyświetlanie pieśni w kościele\n"
                 " Teksty pieśni na projektorze lub telewizorze, sterowanie z okna programu\n"
                 " albo z telefonu (CantioPilot).\n")
    sumy = "".join(f"{hashlib.md5(d).hexdigest()}  {n}\n" for n, (d, _) in sorted(pliki.items()))
    czlony = [("debian-binary", b"2.0\n"),
              ("control.tar.xz", archiwum({"control": (kontrolny.encode(), 0o644), "md5sums": (sumy.encode(), 0o644)})),
              ("data.tar.xz", archiwum(pliki))]
    wynik = wyjscie / f"cantio_{wersja}_amd64.deb"
    wyjscie.mkdir(parents=True, exist_ok=True)
    with open(wynik, "wb") as f:
        f.write(b"!<arch>\n")
        for nazwa, dane in czlony:
            f.write(f"{nazwa:<16}{int(time.time()):<12}{0:<6}{0:<6}{'100644':<8}{len(dane):<10}`\n".encode())
            f.write(dane + b"\n" * (len(dane) % 2))
    return wynik


def archiwum(pliki):
    bufor = io.BytesIO()
    with tarfile.open(fileobj=bufor, mode="w:xz", format=tarfile.GNU_FORMAT) as t:
        def wpis(nazwa, typ, prawa, dane=b""):
            i = tarfile.TarInfo("./" + nazwa)
            i.type, i.mode, i.size, i.mtime, i.uname, i.gname = typ, prawa, len(dane), int(time.time()), "root", "root"
            t.addfile(i, io.BytesIO(dane))
        wpis("", tarfile.DIRTYPE, 0o755)
        for k in sorted({str(p.as_posix()) for n in pliki for p in Path(n).parents} - {"."}):
            wpis(k, tarfile.DIRTYPE, 0o755)
        for n, (dane, prawa) in sorted(pliki.items()):
            wpis(n, tarfile.REGTYPE, prawa, dane)
    return bufor.getvalue()


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    print(zbuduj(Path(sys.argv[1]), Path(sys.argv[2])))
