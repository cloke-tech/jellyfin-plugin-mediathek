# Mediathek für Jellyfin

Jellyfin-Plugin für die öffentlich-rechtlichen Mediatheken: ARD, ZDF, ARTE, 3sat, KiKA, die dritten Programme, ORF und SRF durchsuchen, direkt streamen und speichern. Alles in der normalen Jellyfin-Oberfläche.

*English: Jellyfin plugin to search, stream and save programmes from the German-language public broadcasters. The interface is in German.*

## Was es kann

- **Suchen** im Kanal „Mediathek“ und in der normalen Jellyfin-Suche, mit Korrektur von Tippfehlern und fehlenden Umlauten
- **Stöbern** nach Themen, Sendern und Sendungen von A bis Z
- **Filtern** nach Sender, Genre, Länge, Fassung, HD/4K und Untertiteln
- **Eine Sendung, ein Eintrag:** Audiodeskription, Gebärdensprache, klare Sprache und alle Qualitäten stehen unter „Version“
- **Speichern** in die Bibliothek oder auf das eigene Gerät, in der besten Qualität des Senders (bei einzelnen ZDF-Titeln 4K)
- **Aufbereiten** (freiwillig, beim Speichern): eingeblendetes Senderlogo und schwarze Balken entfernen

## Voraussetzungen

- Jellyfin **12.4**
- Für das Aufbereiten hilft eine NVIDIA-Karte, ohne rechnet der Prozessor

## Installieren

### Über den Plugin-Katalog

1. Dashboard → Plugins → Repositories (je nach Version „Quellen“) → hinzufügen:

   ```
   https://raw.githubusercontent.com/cloke-tech/jellyfin-plugin-mediathek/main/manifest.json
   ```
2. Im Katalog **Mediathek** installieren
3. Jellyfin neu starten

### Von Hand

Zip aus den [Releases](https://github.com/cloke-tech/jellyfin-plugin-mediathek/releases) in einen eigenen Ordner im Plugin-Verzeichnis entpacken und Jellyfin neu starten. Beispiel für Debian/Ubuntu:

```bash
sudo mkdir -p /var/lib/jellyfin/plugins/Mediathek_1.3.0.0
sudo unzip Mediathek_1.3.0.0.zip -d /var/lib/jellyfin/plugins/Mediathek_1.3.0.0
sudo chown -R jellyfin:jellyfin /var/lib/jellyfin/plugins/Mediathek_1.3.0.0
sudo systemctl restart jellyfin
```

## Benutzen

| Wo | Was |
|---|---|
| Kanal **Mediathek** | Ordner für Themen, Sender und Sendungen von A bis Z |
| Suche im Kanal | nur aus den Mediatheken, ohne Begrenzung der Treffer |
| Normale Jellyfin-Suche | Mediathek-Treffer stehen bei den Videos (abschaltbar) |
| Sendereihen | stehen als Ordner mit allen Folgen in der Suche, nicht als einzelne Episoden. „Alle Treffer“ öffnet die ganze Liste |
| Lange Listen | 100 Einträge pro Seite wie bei Filmen (einstellbar im Jellyfin-Profil unter Anzeige) |
| Bestimmte Folge | Suche mit Staffel und Folge, z. B. „Doctor Who S01E05“, zeigt die Folge selbst |
| Filter-Symbol in einem Ordner | wirkt beim Schließen des Dialogs |
| Detailseite → **Speichern** | Fassung und Qualität wählen, Logo und Balken entfernen |
| Detailseite → ⋮ → **Herunterladen** | Originaldatei auf das Gerät |
| Dashboard → Plugins → Mediathek | Einstellungen und Liste der Downloads |

Zum Speichern in die Bibliothek in den Einstellungen einen Ordner angeben, in den Jellyfin schreiben darf. Standardmäßig dürfen das nur Administratoren.

Beim Aufbereiten wird das Video neu berechnet, der Ton bleibt unverändert. Halbdurchsichtige Logos werden aus dem Bild herausgerechnet, deckende aus der Umgebung ergänzt. Auf glatten, dunklen Flächen kann ein schwacher Rest bleiben.

## Archiv (optional)

Das Plugin kann auch Sendungen finden, die nicht mehr gelistet sind, deren Datei beim Sender aber noch öffentlich abrufbar ist. Dafür braucht es eine Datenbank aus alten Filmlisten, die nicht mitgeliefert wird:

```bash
python3 tools/archiv_aufbauen.py filmlisten archiv.db
```

Die Datei gehört nach `<Jellyfin-Datenordner>/data/mediathek/archiv.db`. Ohne sie funktioniert alles andere normal.

## Grenzen

- Getestet mit der Weboberfläche in Chromium. Handy- und TV-Apps sind nicht getestet. Der Knopf „Speichern“ erscheint nur in der Weboberfläche.
- Ländersperren werden nicht umgangen.
- Titel verschwinden, wenn der Sender sie herausnimmt.
- Ändern Sender ihre Schnittstellen, muss das Plugin angepasst werden. Für neue Jellyfin-Hauptversionen muss es eventuell neu gebaut werden.

## Ohne Jellyfin

`tools/mediathek_downloader.py` sucht und lädt mit eigener Oberfläche oder im Terminal. Benötigt Python 3.9+, `requests` und `ffmpeg`.

```bash
python3 tools/mediathek_downloader.py suche "traumschiff" --sender ZDF --qualitaeten
```

## Selbst bauen

Mit dem .NET-10-SDK:

```bash
dotnet build -c Release Jellyfin.Plugin.Mediathek
```

## Rechtliches

Inoffizielles Projekt, nicht verbunden mit Jellyfin, MediathekView oder einem Sender. Namen und Logos gehören ihren Inhabern. Das Plugin enthält keine Sendungen, es greift auf öffentlich abrufbare Angebote zu. Die Inhalte sind urheberrechtlich geschützt: Gespeichertes ist nur für den privaten Gebrauch gedacht und darf nicht weiterverbreitet werden. Bitte die Nutzungsbedingungen der Sender beachten.

Die Suche nutzt [MediathekViewWeb](https://mediathekviewweb.de) und die Filmlisten von [MediathekView](https://mediathekview.de). Danke dafür!

Lizenz: [GPL-3.0](LICENSE)
