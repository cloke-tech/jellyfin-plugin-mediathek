#!/usr/bin/env python3
"""Baut aus alten Filmlisten (MediathekView, gesichert bei archive.org) das Archiv für das Jellyfin-Plugin.

Aufruf:  python3 archiv_aufbauen.py ORDNER_MIT_LISTEN ZIEL.db
Fehlende Listen werden geladen. Die heutige Liste wird mit aufgehoben: Was später aus den Mediatheken
verschwindet, findet der nächste Lauf dadurch auch."""
import datetime, json, lzma, os, re, sqlite3, sys, unicodedata, urllib.request

ALT = {
    "2020-07-07.json": "https://archive.org/download/filmliste-akt/Filmliste-akt",
    "2022-08-28.xz": "https://web.archive.org/web/20220828103329id_/https://liste.mediathekview.de/Filmliste-akt.xz",
    "2025-06-22.xz": "https://web.archive.org/web/20250622091525id_/https://liste.mediathekview.de/Filmliste-akt.xz",
    "2026-04-13.xz": "https://web.archive.org/web/20260413164057id_/https://liste.mediathekview.de/Filmliste-akt.xz",
}
JETZT = "https://liste.mediathekview.de/Filmliste-akt.xz"


def laden(url, datei):
    if not os.path.exists(datei):
        print("lade", os.path.basename(datei), flush=True)
        with urllib.request.urlopen(urllib.request.Request(url, headers={"User-Agent": "mediathek-archiv"}), timeout=120) as r, open(datei + ".teil", "wb") as f:
            while b := r.read(1 << 20):
                f.write(b)
        os.replace(datei + ".teil", datei)


def zeilen(datei):
    with (lzma.open(datei, "rt", encoding="utf-8", errors="replace") if datei.endswith("xz") else open(datei, encoding="utf-8", errors="replace")) as f:
        text = f.read()
    lesen, sender, thema = json.JSONDecoder(), "", ""
    for m in re.finditer(r'"X"\s*:\s*(?=\[)', text):
        try:
            r, _ = lesen.raw_decode(text, m.end())
        except ValueError:
            return
        sender, thema = r[0] or sender, r[1] or thema
        r[0], r[1] = sender, thema
        yield r + [""] * (18 - len(r))


def falten(t):
    """Wie Titles.Fold im Plugin."""
    o = []
    for c in unicodedata.normalize("NFD", t.lower().replace("ß", "ss")):
        if c.isalpha() or unicodedata.category(c) == "Nd":
            if not (c == "e" and o and o[-1] in "aou"):
                o.append(c)
        elif unicodedata.category(c) != "Mn" and o and o[-1] != " ":
            o.append(" ")
    return "".join(o).strip()


def adresse(basis, kurz):
    if "|" in kurz:
        n, rest = kurz.split("|", 1)
        return basis[:int(n)] + rest if n.isdigit() else ""
    return kurz if kurz.startswith("http") else ""


def main(ordner, ziel):
    os.makedirs(ordner, exist_ok=True)
    for name, url in ALT.items():
        laden(url, os.path.join(ordner, name))
    heute = datetime.date.today().isoformat() + ".xz"
    laden(JETZT, os.path.join(ordner, heute))
    listen = sorted(n for n in os.listdir(ordner) if re.fullmatch(r"\d{4}-\d\d-\d\d\.(json|xz)", n))
    neu = [n for n in listen if n[:10] == max(l[:10] for l in listen)][0]
    urls, titel = set(), set()
    for r in zeilen(os.path.join(ordner, neu)):
        urls.add(r[8])
        titel.add((r[1], r[2]))
    print(neu, len(urls), "Einträge sind noch gelistet", flush=True)
    if len(urls) < 300000:
        sys.exit("Die heutige Liste ist unvollständig, das alte Archiv bleibt.")
    if os.path.exists(ziel + ".neu"):
        os.remove(ziel + ".neu")
    db = sqlite3.connect(ziel + ".neu")
    db.executescript("""PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF;
        CREATE TABLE film(id INTEGER PRIMARY KEY, sender TEXT, thema TEXT, titel TEXT, text TEXT, zeit INTEGER, dauer INTEGER, seite TEXT, url TEXT, klein TEXT, hd TEXT);
        CREATE VIRTUAL TABLE suche USING fts5(worte, content='', tokenize='unicode61');""")
    gesehen, n = set(), 0
    for name in sorted((l for l in listen if l != neu), reverse=True):
        davor = n
        for r in zeilen(os.path.join(ordner, name)):
            h = re.fullmatch(r"(\d+):(\d\d):(\d\d)", r[5])
            dauer = int(h[1]) * 3600 + int(h[2]) * 60 + int(h[3]) if h else 0
            url = r[8]
            if dauer < 300 or not url.startswith("http") or url in urls or url in gesehen or (r[1], r[2]) in titel:
                continue
            gesehen.add(url)
            zeit = int(r[16]) if str(r[16]).isdigit() else 0
            if not zeit and (d := re.fullmatch(r"(\d\d)\.(\d\d)\.(\d{4})", r[3])):
                zeit = int(datetime.datetime(int(d[3]), int(d[2]), int(d[1]), 12).timestamp())
            n += 1
            db.execute("INSERT INTO film VALUES(?,?,?,?,?,?,?,?,?,?,?)", (n, r[0], r[1], r[2], r[7][:600], zeit, dauer, r[9], url, adresse(url, r[12]), adresse(url, r[14])))
            db.execute("INSERT INTO suche(rowid, worte) VALUES(?,?)", (n, falten(r[1] + " " + r[2])))
        print(name, n - davor, "neue Einträge", flush=True)
    db.execute("INSERT INTO suche(suche) VALUES('optimize')")
    db.commit()
    db.close()
    os.replace(ziel + ".neu", ziel)
    print("fertig:", n, "Einträge,", os.path.getsize(ziel) >> 20, "MB")


if __name__ == "__main__":
    main(*sys.argv[1:3])
