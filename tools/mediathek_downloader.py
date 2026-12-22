#!/usr/bin/env python3
"""Mediathek-Downloader: suchen, Qualität wählen (bis 4K), herunterladen.

Mit Oberfläche:   python3 mediathek_downloader.py
Ohne Oberfläche:  python3 mediathek_downloader.py suche "traumschiff" --sender ZDF
                  python3 mediathek_downloader.py laden "<URL oder Suchbegriff>" --max 2160 --ziel ~/Videos

Benötigt: Python 3.9+, requests, ffmpeg/ffprobe. yt-dlp ist optional (letzter Ausweg bei fremden Seiten).
"""
from __future__ import annotations

import argparse
import json
import re
import shutil
import subprocess
import sys
import threading
import time
from dataclasses import dataclass, field
from datetime import datetime
from pathlib import Path
from urllib.parse import quote, urljoin

import requests

UA = {"User-Agent": "Mozilla/5.0"}
QUALITIES = {"Beste (bis 4K)": None, "4K / 2160p": 2160, "1440p": 1440, "1080p": 1080, "720p": 720, "540p": 540, "360p": 360}
CODEC_ORDER = {"h264": 0, "hevc": 1, "vp9": 2}
ZDF_PATH = re.compile(r"/(zdf|3sat|phoenix)[^/]*/\d\d/\d\d/([^/]+)/\d+/", re.I)
ZDF_PROFILE = {"72": 2160, "37": 1080, "61": 1080, "19": 1080, "36": 720, "15": 720, "18": 720, "35": 576, "13": 540, "17": 540, "11": 360, "9": 270, "16": 270}
SPECIAL = re.compile(r"Audiodeskription|Hörfassung|Gebärdensprache|\(DGS\)", re.I)
CSMIL = re.compile(r"^(.*?/i/)(.*?)(,\.csmil/)[^?#]*(.*)$", re.I)


class Cancelled(Exception):
    """Vom Benutzer abgebrochen."""


@dataclass
class Source:
    url: str
    height: int
    codec: str = "h264"
    container: str = "mp4"  # mp4, webm oder hls
    playlist: str | None = None  # reduzierte Master-Playlist, wenn der Ton getrennt vorliegt

    @property
    def label(self) -> str:
        res = "4K UHD" if self.height >= 2160 else f"{self.height}p" if self.height else "Unbekannte Auflösung"
        codec = {"h264": "H.264", "hevc": "HEVC", "vp9": "WebM VP9"}.get(self.codec, self.codec)
        return f"{res} {codec}" + (" (HLS)" if self.container == "hls" else "")


@dataclass
class Item:
    title: str
    topic: str = ""
    channel: str = ""
    timestamp: int = 0
    duration: int = 0
    website: str = ""
    urls: list[tuple[str, int]] = field(default_factory=list)  # (URL, vermutete Höhe)

    @property
    def date(self) -> str:
        return datetime.fromtimestamp(self.timestamp).strftime("%Y-%m-%d") if self.timestamp else ""

    @property
    def filename(self) -> str:
        return clean_name(" - ".join(p for p in (self.topic if self.topic not in self.title else "", self.title) if p) + (f" ({self.date})" if self.date else ""))


def clean_name(name: str) -> str:
    name = " ".join(re.sub(r'[<>:"/\\|?*\x00-\x1f]', " ", name).split()).strip(". ")
    return name[:180].strip(". ") or "video"


class Mediathek:
    """Suche und Qualitätsermittlung über die Schnittstellen der Sender."""

    def __init__(self, log=print, verify: bool = True, referer: str = ""):
        self.log = log
        self.http = requests.Session()
        self.http.headers.update(UA)
        self.http.verify = verify
        if referer:
            self.http.headers["Referer"] = referer
        if not verify:
            import urllib3

            urllib3.disable_warnings(urllib3.exceptions.InsecureRequestWarning)
        self._token: tuple[str, float] | None = None

    # ---- Suche ---------------------------------------------------------
    def search(self, text: str, channel: str = "", size: int = 50, offset: int = 0) -> list[Item]:
        queries = []
        if text.strip():
            queries.append({"fields": ["title", "topic"], "query": text.strip()})
        if channel:
            queries.append({"fields": ["channel"], "query": channel})
        body = {"queries": queries, "sortBy": "timestamp", "sortOrder": "desc", "future": False, "offset": offset, "size": size}
        r = self.http.post("https://mediathekviewweb.de/api/query", data=json.dumps(body).encode(), headers={"Content-Type": "text/plain"}, timeout=20)
        r.raise_for_status()
        data = r.json()
        if data.get("err"):
            raise RuntimeError(f"MediathekViewWeb: {data['err']}")
        items = []
        for row in data["result"]["results"]:
            urls = [(row.get(k) or "", h) for k, h in (("url_video_hd", 1080), ("url_video", 720), ("url_video_low", 360))]
            items.append(Item(row["title"], row["topic"], row["channel"], int(row.get("timestamp") or 0), int(row.get("duration") or 0),
                              row.get("url_website") or "", [u for u in urls if u[0].startswith("http")]))
        # Neueste zuerst; am selben Tag die normale Fassung vor Hörfassung und Gebärdensprache.
        items.sort(key=lambda i: bool(SPECIAL.search(i.title)))
        items.sort(key=lambda i: i.date, reverse=True)
        return items

    # ---- Auflösen ------------------------------------------------------
    def item_from_url(self, url: str) -> Item:
        """Macht aus einer eingefügten Adresse (Datei, Playlist oder Mediathek-Seite) einen Eintrag."""
        url = url.strip()
        if re.search(r"\.(mp4|webm|m3u8)(\?|$)", url, re.I) or ".csmil" in url.lower():
            return Item(title="", urls=[(url, guess_height(url, 0))])
        if re.search(r"/segment-\d+-f\d+-v1-a1\.ts", url, re.I):
            return Item(title="", urls=[(re.sub(r"/segment-\d+-(f\d+)-v1-a1\.ts", r"/index-\1-v1-a1.m3u8", url, flags=re.I), 0)])
        item = Item(title="", website=url)
        if re.search(r"(zdf|3sat|phoenix)\.de/", url):
            # Die Seite nennt den Dateinamen der Sendung; darüber liefert die API alle Qualitäten.
            page = self.http.get(url, timeout=20)
            page.raise_for_status()
            title = re.search(r'property="og:title" content="([^"]+)"', page.text)
            m = re.search(r"/vod/ptmd/(mediathek|3sat|phoenix)/([\w-]+)", page.text)
            if m:
                site = {"mediathek": "zdf"}.get(m[1], m[1])
                item.urls = [(f"ptmd://{site}/{m[2]}", 0)]
            if title:
                import html

                item.title = html.unescape(title[1])
        return item

    def sources(self, item: Item) -> list[Source]:
        """Alle Qualitäten, beste zuerst."""
        found: list[Source] = []
        first = item.urls[0][0] if item.urls else ""
        zdf = re.match(r"ptmd://(\w+)/(.+)", first) or ZDF_PATH.search(first)
        try:
            if zdf:
                found += self._zdf(zdf[1].lower(), zdf[2], item.title)
            elif m := re.search(r"arte\.tv/(\w\w)/videos/([\w-]+)", item.website):
                found += self._arte(m[1], m[2], first)
            elif "ardmediathek.de/" in item.website:
                found += self._ard(item)
        except (requests.RequestException, ValueError, KeyError, TypeError, IndexError) as exc:
            self.log(f"[INFO] Sender-API nicht nutzbar ({exc}); verwende die Filmliste.")
        for url, height in item.urls:
            if url.startswith("ptmd://") or any(s.url == url for s in found):
                continue
            if ".m3u8" in url.lower() or ".csmil" in url.lower():
                found += self._hls(url, height)
            else:
                webm = url.lower().split("?")[0].endswith(".webm")
                found.append(Source(url, guess_height(url, height), "vp9" if webm else "h264", "webm" if webm else "mp4"))
        # Pro Auflösung und Codec eine Quelle, direkte Dateien vor HLS. Nach Bitrate zu sortieren wäre falsch:
        # die 4K-HEVC-Datei des ZDF hat eine kleinere Bitrate als die 1080p-Datei in H.264.
        best: dict[tuple[int, str], Source] = {}
        for s in found:
            key = (s.height, s.codec)
            if key not in best or (best[key].container == "hls" and s.container != "hls"):
                best[key] = s
        return sorted(best.values(), key=lambda s: (-s.height, CODEC_ORDER.get(s.codec, 9)))

    def _json(self, url: str, **headers):
        r = self.http.get(url, headers=headers, timeout=20)
        r.raise_for_status()
        return r.json()

    def _zdf(self, site: str, base: str, title: str) -> list[Source]:
        headers = {}
        if site == "3sat":
            url = f"https://tmd.3sat.de/tmd/2/android_native_6/vod/ptmd/3sat/{base}"
        elif site == "phoenix":
            url = f"https://tmd.phoenix.de/tmd/2/android_native_6/vod/ptmd/phoenix/{base}"
        else:
            url = f"https://api.zdf.de/tmd/2/android_native_6/vod/ptmd/mediathek/{base}"
            if not self._token or self._token[1] < time.time() + 60:
                t = self._json("https://zdf-prod-futura.zdf.de/mediathekV2/token")
                self._token = (t["token"], t["expires"])
            headers["Api-Auth"] = "Bearer " + self._token[0]
        tracks = []
        for prio in self._json(url, **headers).get("priorityList", []):
            for fmt in prio.get("formitaeten", []):
                for q in fmt.get("qualities", []):
                    for t in q.get("audio", {}).get("tracks", []):
                        uri = t["uri"]
                        ext = uri.rsplit(".", 1)[-1].lower()
                        if ext not in ("mp4", "webm"):
                            continue  # HLS wiederholt nur die direkten Dateien
                        codec = "vp9" if ext == "webm" else "hevc" if "h265" in fmt.get("type", "") or str(q.get("mimeCodec")).startswith(("hvc", "hev")) else "h264"
                        tracks.append((t.get("class"), t.get("language"), Source(uri, q.get("highestVerticalResolution") or guess_height(uri, 540), codec, ext)))
        wanted = "ad" if "Audiodeskription" in title else "ot" if "Originalversion" in title else "main"
        chosen = [t for t in tracks if t[0] == wanted] or [t for t in tracks if t[0] != "ad"]
        if wanted != "ot" and any(t[1] == "deu" for t in chosen):
            chosen = [t for t in chosen if t[1] == "deu"]
        return [t[2] for t in chosen]

    def _ard(self, item: Item) -> list[Source]:
        ident = item.website.rstrip("/").split("/")[-1].split("?")[0]
        page = self._json(f"https://api.ardmediathek.de/page-gateway/pages/ard/item/{quote(ident)}?embedded=false&mcV6=true")
        item.title = item.title or page.get("title") or ""
        kind = "sign-language" if "Gebärdensprache" in item.title else "main"
        audio = "audio-description" if "Audiodeskription" in item.title else "standard"
        original = "Originalversion" in item.title or "(OV)" in item.title
        out: list[Source] = []
        for stream in page["widgets"][0]["mediaCollection"]["embedded"]["streams"]:
            if stream.get("kind") != kind:
                continue
            for m in stream["media"]:
                track = (m.get("audios") or [{}])[0]
                if track.get("kind", "standard") != audio or (track.get("languageCode", "deu") == "deu") == original:
                    continue
                url, height = urljoin("https:", m["url"]), m.get("maxVResolutionPx") or 0
                if m.get("mimeType") == "video/mp4":
                    out.append(Source(url, height, "hevc" if re.search("265|HEVC", m.get("videoCodec") or "", re.I) else "h264"))
                elif height > 1080:
                    out += self._hls(url, height)
        return out

    def _arte(self, lang: str, ident: str, listed: str) -> list[Source]:
        version = re.search(r"_[A-Z]Q_\d_([A-Z][A-Z\[\]-]+)_\d+_", listed)
        streams = self._json(f"https://api.arte.tv/api/player/v2/config/{lang}/{ident}")["data"]["attributes"]["streams"]
        for s in streams:
            if not version or s["versions"][0].get("eStat", {}).get("ml5") == version[1]:
                return self._hls(s["url"], 1080)
        return []

    def _hls(self, url: str, height: int) -> list[Source]:
        for candidate in hls_candidates(url):
            try:
                r = self.http.get(candidate, timeout=15)
            except requests.RequestException as exc:
                self.log(f"[PROBE] Fehler -> {candidate} ({exc})")
                continue
            self.log(f"[PROBE] {r.status_code} -> {candidate}")
            if r.status_code != 200 or not r.content.startswith(b"#EXTM3U"):
                continue
            text = r.content.decode("utf-8", "replace")
            if re.search(r"#EXT-X-(?:SESSION-)?KEY:METHOD=(?!NONE)", text):
                raise RuntimeError("Der Stream ist verschlüsselt und wird nicht unterstützt.")
            if "#EXT-X-STREAM-INF" in text:
                return parse_master(r.url, text)
            if "#EXTINF" in text:
                return [Source(r.url, guess_height(candidate, height), "h264", "hls")]
        return []


def guess_height(url: str, fallback: int) -> int:
    if ",.csmil" in url:
        return fallback
    if m := re.search(r"\d{3,4}x(\d{3,4})(?!\d)", url):
        return int(m[1])
    m = re.search(r"k_p(\d+)v\d+\.", url)
    return ZDF_PROFILE.get(m[1], fallback) if m else fallback


def hls_candidates(url: str) -> list[str]:
    """Akamai verpackt alle Stufen hinter einer master.m3u8; einzelne index-fN sind nur der Notnagel."""
    out = []
    if m := CSMIL.match(url):
        out.append(f"{m[1]}{m[2]}{m[3]}master.m3u8{m[4]}")
    elif ".csmil/" in url.lower():
        out.append(re.sub(r"(\.csmil/)[^?#]*", r"\1master.m3u8", url, flags=re.I))
    out.append(url)
    if ".csmil/" in url.lower():
        out += [re.sub(r"(\.csmil/)[^?#]*", rf"\1index-f{n}-v1-a1.m3u8", url, flags=re.I) for n in range(6, 0, -1)]
    return list(dict.fromkeys(out))


def parse_master(base: str, text: str) -> list[Source]:
    lines = [line.strip() for line in text.splitlines() if line.strip()]

    def attrs(line: str) -> dict[str, str]:
        return {k: v.strip('"') for k, v in re.findall(r'([A-Z0-9-]+)=("[^"]*"|[^,]*)', line.split(":", 1)[1])}

    audio = [a for a in (attrs(line) for line in lines if line.startswith("#EXT-X-MEDIA:")) if a.get("TYPE") == "AUDIO" and "URI" in a]
    out = []
    for i, line in enumerate(lines):
        if not line.startswith("#EXT-X-STREAM-INF:"):
            continue
        a = attrs(line)
        uri = next((n for n in lines[i + 1:] if not n.startswith("#")), None)
        if not uri or "RESOLUTION" not in a:
            continue
        codecs = a.get("CODECS", "avc1")
        tracks = sorted((t for t in audio if t.get("GROUP-ID") == a.get("AUDIO")), key=lambda t: t.get("DEFAULT") != "YES")
        playlist = None
        if tracks:
            # Ohne die Tonspur wäre die Datei stumm.
            playlist = ('#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="a",NAME="Audio",DEFAULT=YES,AUTOSELECT=YES,'
                        f'URI="{urljoin(base, tracks[0]["URI"])}"\n#EXT-X-STREAM-INF:BANDWIDTH={a.get("BANDWIDTH", 1)},CODECS="{codecs}",'
                        f'RESOLUTION={a["RESOLUTION"]},AUDIO="a"\n{urljoin(base, uri)}\n')
        out.append(Source(urljoin(base, uri), int(a["RESOLUTION"].split("x")[1]), "hevc" if re.search("hvc1|hev1", codecs) else "h264", "hls", playlist))
    return out


def pick(sources: list[Source], max_height: int | None, prefer: str | None = None) -> Source:
    """Beste Quelle bis zur gewünschten Höhe; gibt es nur größere, die kleinste davon."""
    fitting = [s for s in sources if not max_height or s.height <= max_height] or sources[-1:]
    top = [s for s in fitting if s.height == fitting[0].height]
    return next((s for s in top if prefer and prefer in (s.codec, s.container)), top[0])


# ---- Herunterladen und Nachbearbeiten ------------------------------------
class Downloader:
    def __init__(self, media: Mediathek, log=print, progress=lambda percent, text: None, cancel: threading.Event | None = None):
        self.media, self.log, self.progress = media, log, progress
        self.cancel = cancel or threading.Event()

    def check(self) -> None:
        if self.cancel.is_set():
            raise Cancelled("Abgebrochen.")

    def fetch(self, source: Source, target: Path, duration: float = 0, retries: int = 5) -> Path:
        target = target.with_name(target.name + (".webm" if source.container == "webm" else ".mp4"))
        if target.exists():
            raise RuntimeError(f"Die Datei gibt es schon: {target}")
        target.parent.mkdir(parents=True, exist_ok=True)
        part = target.with_name(target.name + ".part")
        self.log(f"[INFO] {source.label}: {source.url}")
        if source.container == "hls":
            self._ffmpeg_copy(source, part, duration)
        else:
            self._direct(source.url, part, retries)
        part.replace(target)
        self.log(f"[OK] Gespeichert: {target}")
        return target

    def _direct(self, url: str, part: Path, retries: int) -> None:
        """Eine einzelne Datei; setzt nach Abbruch oder Verbindungsfehler an der alten Stelle fort."""
        for attempt in range(1, retries + 1):
            try:
                have = part.stat().st_size if part.exists() else 0
                with self.media.http.get(url, headers={"Range": f"bytes={have}-"} if have else {}, stream=True, timeout=(15, 60)) as r:
                    if r.status_code == 416 and r.headers.get("Content-Range", "").endswith(f"/{have}"):
                        return  # war schon vollständig
                    if r.status_code in (403, 404, 410):
                        raise RuntimeError(f"HTTP {r.status_code}: Sendung abgelaufen oder regional gesperrt.")
                    r.raise_for_status()
                    if r.status_code != 206:
                        have = 0
                    total = have + int(r.headers.get("Content-Length") or 0)
                    if total and shutil.disk_usage(part.parent).free < total - have + (256 << 20):
                        raise RuntimeError(f"Zu wenig Speicherplatz, nötig sind {total / 1e9:.1f} GB.")
                    last = 0.0
                    with open(part, "ab" if have else "wb") as f:
                        for chunk in r.iter_content(1 << 20):
                            self.check()
                            f.write(chunk)
                            have += len(chunk)
                            if time.monotonic() - last > 0.3:
                                last = time.monotonic()
                                self.progress(have * 100 / total if total else 0, f"{have / 1e6:.0f} von {total / 1e6:.0f} MB")
                    if total and have != total:
                        raise requests.ConnectionError("Verbindung vorzeitig beendet")
                    return
            except requests.RequestException as exc:
                if attempt == retries:
                    raise
                self.log(f"[WARN] {exc} – neuer Versuch {attempt + 1}/{retries}")
                self.cancel.wait(min(15, 2 * attempt))
                self.check()

    def _ffmpeg_copy(self, source: Source, part: Path, duration: float) -> None:
        # ffmpeg versteht fMP4-Segmente, Init-Segmente und getrennten Ton; bloßes Aneinanderhängen von .ts nicht.
        playlist = None
        try:
            src = source.url
            if source.playlist:
                playlist = part.with_name(part.name + ".m3u8")
                playlist.write_text(source.playlist, encoding="utf-8")
                src = str(playlist)
            head = "".join(f"{k}: {v}\r\n" for k, v in self.media.http.headers.items() if k in ("User-Agent", "Referer"))
            # -headers gilt nur für Netzwerkadressen; bei einer lokalen Playlist würde ffmpeg es ablehnen.
            extra = [] if playlist else ["-headers", head]
            self._run([*extra, "-protocol_whitelist", "file,http,https,tcp,tls,crypto", "-i", src, "-map", "0:v:0", "-map", "0:a:0?",
                       "-c", "copy", "-movflags", "+faststart", "-f", "mp4", str(part)], duration, "Lade")
        except BaseException:
            part.unlink(missing_ok=True)
            raise
        finally:
            if playlist:
                playlist.unlink(missing_ok=True)

    def _run(self, args: list[str], duration: float, text: str) -> None:
        exe = shutil.which("ffmpeg")
        if not exe:
            raise RuntimeError("ffmpeg fehlt, ist für diesen Schritt aber nötig.")
        proc = subprocess.Popen([exe, "-hide_banner", "-loglevel", "error", "-nostdin", "-y", *args[:-1], "-progress", "pipe:1", args[-1]],
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        errors: list[str] = []
        reader = threading.Thread(target=lambda: errors.extend(proc.stderr), daemon=True)
        reader.start()
        try:
            for line in proc.stdout:
                self.check()
                if line.startswith("out_time_us=") and line[12:].strip().isdigit():
                    done = int(line[12:]) / 1e6
                    self.progress(min(99.9, done * 100 / duration) if duration else 0, f"{text}: {done / 60:.1f} Min.")
        except Cancelled:
            proc.kill()
            raise
        finally:
            proc.wait()
            reader.join(5)
        if proc.returncode:
            raise RuntimeError("ffmpeg: " + "".join(errors).strip()[-500:])

    # ---- Schwarze Balken ----
    def crop(self, path: Path, tolerance: int = 24, crf: int = 18, preset: str = "medium") -> Path:
        info = probe(path)
        video = next(s for s in info["streams"] if s["codec_type"] == "video")
        width, height = video["width"], video["height"]
        duration = float(info["format"].get("duration") or 0)
        area = self._visible_area(path, duration, width, height)
        if not area or (width - area[0] < tolerance and height - area[1] < tolerance):
            self.log("[INFO] Keine schwarzen Balken gefunden, Datei bleibt unverändert.")
            return path
        w, h, x, y = area
        ten_bit = "10" in (video.get("pix_fmt") or "") or video.get("color_transfer") in ("arib-std-b67", "smpte2084")
        self.log(f"[INFO] Schneide {width}x{height} auf {w}x{h} zu" + (" (HDR bleibt erhalten)" if ten_bit else ""))
        if ten_bit:
            colour = ":".join(f"{o}={video[k]}" for o, k in (("colorprim", "color_primaries"), ("transfer", "color_transfer"), ("colormatrix", "color_space")) if video.get(k))
            codec = ["-c:v", "libx265", "-pix_fmt", "yuv420p10le", "-tag:v", "hvc1", "-x265-params", "log-level=error" + (":" + colour if colour else "")]
        else:
            codec = ["-c:v", "libx264", "-pix_fmt", "yuv420p"]
        out, tmp = path.with_name(path.stem + " (ohne Balken).mp4"), path.with_name(path.stem + ".crop.part")
        try:
            self._run(["-i", str(path), "-map", "0:v:0", "-map", "0:a?", "-vf", f"crop={w}:{h}:{x}:{y}", *codec, "-crf", str(crf), "-preset", preset,
                       "-c:a", "copy", "-movflags", "+faststart", "-f", "mp4", str(tmp)], duration, "Schneide zu")
            tmp.replace(out)
        finally:
            tmp.unlink(missing_ok=True)
        self.log(f"[OK] Zugeschnitten: {out}")
        return out

    def _visible_area(self, path: Path, duration: float, width: int, height: int) -> tuple[int, int, int, int] | None:
        """Vereinigung aller Bildbereiche: eine einzelne dunkle Szene darf nie ins Bild schneiden."""
        boxes = []
        for n in range(1, 10):
            self.check()
            self.progress(n * 10, "Suche schwarze Balken")
            res = subprocess.run([shutil.which("ffmpeg") or "ffmpeg", "-hide_banner", "-nostdin", "-ss", f"{duration * n / 10:.1f}", "-i", str(path), "-map", "0:v:0",
                                  "-frames:v", "12", "-vf", "cropdetect=0.094:2:0", "-f", "null", "-"], capture_output=True, text=True, timeout=120)
            found = re.findall(r"crop=(\d+):(\d+):(\d+):(\d+)", res.stderr)
            if found:
                w, h, x, y = map(int, found[-1])
                if w > 0 and h > 0:
                    boxes.append((x, y, x + w, y + h))
        if not boxes:
            return None
        left, top = min(b[0] for b in boxes) // 2 * 2, min(b[1] for b in boxes) // 2 * 2
        right, bottom = min(width, max(b[2] for b in boxes)), min(height, max(b[3] for b in boxes))
        return (right - left) // 2 * 2, (bottom - top) // 2 * 2, left, top

    def ytdlp(self, url: str, target: Path, max_height: int | None) -> Path:
        exe = shutil.which("yt-dlp")
        if not exe:
            raise RuntimeError("Keine Streams gefunden, und yt-dlp ist nicht installiert.")
        self.log("[INFO] Versuche es mit yt-dlp …")
        limit = f"[height<={max_height}]" if max_height else ""
        out = target.with_name(target.name + ".mkv")
        cmd = [exe, "-f", f"bv*{limit}+ba/b{limit}/b", "--merge-output-format", "mkv", "--remux-video", "mkv", "-o", str(target.with_name(target.name.replace("%", "%%"))) + ".%(ext)s", "--", url]
        if not self.media.http.verify:
            cmd.insert(1, "--no-check-certificates")
        res = subprocess.run(cmd, capture_output=True, text=True)
        if res.returncode or not out.exists():
            raise RuntimeError("yt-dlp: " + (res.stderr.strip()[-400:] or "keine Datei erhalten") + "\n(Eine alte yt-dlp-Version hilft oft nicht weiter: yt-dlp -U)")
        return out


def probe(path: Path) -> dict:
    exe = shutil.which("ffprobe")
    if not exe:
        raise RuntimeError("ffprobe fehlt.")
    res = subprocess.run([exe, "-v", "error", "-print_format", "json", "-show_format", "-show_streams", str(path)], capture_output=True, text=True, timeout=60)
    if res.returncode:
        raise RuntimeError("ffprobe: " + res.stderr.strip()[-300:])
    return json.loads(res.stdout)


# ---- Kommandozeile -------------------------------------------------------
def cli(args: argparse.Namespace) -> int:
    media = Mediathek(log=lambda m: print(m, file=sys.stderr))
    if args.befehl == "suche":
        for i, item in enumerate(media.search(args.text, args.sender, max(args.anzahl, 20))[:args.anzahl], 1):
            print(f"{i:3}  {item.date}  {item.channel:8} {item.duration // 60:4} Min.  {item.topic}: {item.title}")
            if args.qualitaeten:
                print("     ", ", ".join(s.label for s in media.sources(item)) or "keine Streams")
        return 0
    if args.text.startswith(("http://", "https://")):
        item = media.item_from_url(args.text)
    else:
        hits = media.search(args.text, args.sender, max(args.nummer, 20))
        if len(hits) < args.nummer:
            print("Kein Treffer.", file=sys.stderr)
            return 1
        item = hits[args.nummer - 1]
    sources = media.sources(item)
    print("Verfügbar:", ", ".join(s.label for s in sources) or "nichts", file=sys.stderr)
    loader = Downloader(media, media.log, lambda p, t: print(f"\r{p:5.1f} %  {t}      ", end="", file=sys.stderr))
    target = Path(args.ziel).expanduser() / clean_name(args.name or item.filename)
    path = loader.fetch(pick(sources, args.max, args.codec), target, item.duration) if sources else loader.ytdlp(args.text, target, args.max)
    if args.crop:
        path = loader.crop(path)
    print(path)
    return 0


# ---- Oberfläche ----------------------------------------------------------
def gui() -> None:
    import tkinter as tk
    from tkinter import filedialog, messagebox, ttk

    class App:
        def __init__(self, root: tk.Tk):
            self.root, self.items, self.current, self.sources = root, [], None, []
            self.cancel, self.busy, self.lookup = threading.Event(), False, 0
            root.title("Mediathek-Downloader")
            root.geometry("1000x760")
            root.minsize(800, 620)
            self.vars = {k: tk.StringVar(value=v) for k, v in {
                "q": "", "channel": "Alle Sender", "quality": "", "dir": str(Path.home() / "Downloads"), "name": "", "referer": "", "crf": "18",
                "preset": "medium", "tolerance": "24", "status": "Bereit."}.items()}
            self.crop, self.insecure = tk.BooleanVar(value=False), tk.BooleanVar(value=False)
            v, pad = self.vars, {"padx": 12, "pady": 5}

            top = ttk.Frame(root)
            top.pack(fill="x", **pad)
            entry = ttk.Entry(top, textvariable=v["q"])
            entry.pack(side="left", fill="x", expand=True)
            entry.bind("<Return>", lambda _e: self.search())
            entry.focus()
            ttk.Combobox(top, textvariable=v["channel"], state="readonly", width=13, values=[
                "Alle Sender", "ARD", "ZDF", "ARTE.DE", "3Sat", "PHOENIX", "KiKA", "BR", "HR", "MDR", "NDR", "RBB", "SWR", "WDR", "ORF", "SRF"]).pack(side="left", padx=8)
            ttk.Button(top, text="Suchen / URL laden", command=self.search).pack(side="left")
            ttk.Label(root, text="Suchbegriff oder Adresse einer Mediathek-Seite, MP4-, WebM- oder M3U8-Datei").pack(anchor="w", padx=12)

            box = ttk.Frame(root)
            box.pack(fill="both", expand=True, **pad)
            self.tree = ttk.Treeview(box, columns=("date", "channel", "len", "topic", "title"), show="headings", selectmode="browse", height=10)
            for col, text, width in (("date", "Datum", 90), ("channel", "Sender", 80), ("len", "Min.", 50), ("topic", "Sendung", 220), ("title", "Titel", 460)):
                self.tree.heading(col, text=text)
                self.tree.column(col, width=width, stretch=col in ("topic", "title"))
            scroll = ttk.Scrollbar(box, command=self.tree.yview)
            self.tree.configure(yscrollcommand=scroll.set)
            scroll.pack(side="right", fill="y")
            self.tree.pack(fill="both", expand=True)
            self.tree.bind("<<TreeviewSelect>>", lambda _e: self.select())

            form = ttk.Frame(root)
            form.pack(fill="x", **pad)
            form.columnconfigure(1, weight=1)
            ttk.Label(form, text="Qualität").grid(row=0, column=0, sticky="w")
            self.quality = ttk.Combobox(form, textvariable=v["quality"], state="disabled")
            self.quality.grid(row=0, column=1, columnspan=2, sticky="ew", pady=2, padx=8)
            ttk.Label(form, text="Dateiname").grid(row=1, column=0, sticky="w")
            ttk.Entry(form, textvariable=v["name"]).grid(row=1, column=1, columnspan=2, sticky="ew", pady=2, padx=8)
            ttk.Label(form, text="Ordner").grid(row=2, column=0, sticky="w")
            ttk.Entry(form, textvariable=v["dir"]).grid(row=2, column=1, sticky="ew", pady=2, padx=8)
            ttk.Button(form, text="Durchsuchen …", command=lambda: v["dir"].set(filedialog.askdirectory(initialdir=v["dir"].get()) or v["dir"].get())).grid(row=2, column=2)

            opt = ttk.LabelFrame(root, text="Nachbearbeitung und Netzwerk")
            opt.pack(fill="x", **pad)
            ttk.Checkbutton(opt, text="Schwarze Balken wegschneiden (rechnet das Video neu, dauert lange)", variable=self.crop).grid(row=0, column=0, columnspan=6, sticky="w", padx=6)
            for col, (text, key, widget) in enumerate((
                    ("CRF", "crf", lambda: ttk.Spinbox(opt, from_=14, to=28, width=5, textvariable=v["crf"])),
                    ("Preset", "preset", lambda: ttk.Combobox(opt, width=10, state="readonly", textvariable=v["preset"], values=["ultrafast", "fast", "medium", "slow"])),
                    ("Toleranz (px)", "tolerance", lambda: ttk.Spinbox(opt, from_=4, to=120, width=5, textvariable=v["tolerance"])))):
                ttk.Label(opt, text=text).grid(row=1, column=col * 2, sticky="e", padx=6, pady=4)
                widget().grid(row=1, column=col * 2 + 1, sticky="w")
            ttk.Label(opt, text="Referer").grid(row=2, column=0, sticky="e", padx=6, pady=4)
            ttk.Entry(opt, textvariable=v["referer"], width=40).grid(row=2, column=1, columnspan=3, sticky="w")
            ttk.Checkbutton(opt, text="SSL-Prüfung ignorieren", variable=self.insecure).grid(row=2, column=4, columnspan=2, sticky="w")

            run = ttk.Frame(root)
            run.pack(fill="x", **pad)
            self.start_button = ttk.Button(run, text="Herunterladen", command=self.start, state="disabled")
            self.start_button.pack(side="left")
            self.cancel_button = ttk.Button(run, text="Abbrechen", command=self.cancel.set, state="disabled")
            self.cancel_button.pack(side="left", padx=8)
            ttk.Label(run, textvariable=v["status"]).pack(side="right")
            self.bar = ttk.Progressbar(root, maximum=100)
            self.bar.pack(fill="x", padx=12)
            self.text = tk.Text(root, height=7, wrap="word", state="disabled")
            self.text.pack(fill="x", **pad)
            self.messagebox = messagebox

        def ui(self, fn, *a):
            self.root.after(0, fn, *a)

        def log(self, message: str):
            def write():
                self.text.configure(state="normal")
                self.text.insert("end", message + "\n")
                self.text.see("end")
                self.text.configure(state="disabled")
            self.ui(write)

        def media(self) -> Mediathek:
            return Mediathek(self.log, not self.insecure.get(), self.vars["referer"].get().strip())

        def work(self, fn, done):
            """Führt fn im Hintergrund aus; nur done berührt die Oberfläche."""
            def run():
                try:
                    result = fn()
                except Cancelled:
                    self.log("Abgebrochen. Ein neuer Start setzt direkte Downloads fort.")
                    self.ui(self.vars["status"].set, "Abgebrochen")
                    self.ui(done, None)
                except Exception as exc:  # jede Ursache soll sichtbar werden
                    self.log(f"[FEHLER] {exc}")
                    self.ui(self.vars["status"].set, f"Fehler: {str(exc)[:80]}")
                    self.ui(done, None)
                else:
                    self.ui(done, result)
            threading.Thread(target=run, daemon=True).start()

        def search(self):
            text, channel, media = self.vars["q"].get().strip(), self.vars["channel"].get(), self.media()
            self.vars["status"].set("Suche …")
            if text.startswith(("http://", "https://")):
                self.work(lambda: [media.item_from_url(text)], lambda r: self.show(r, True))
            else:
                self.work(lambda: media.search(text, "" if channel == "Alle Sender" else channel, 100), self.show)

        def show(self, items, select=False):
            if items is None:
                return
            self.items = items
            self.tree.delete(*self.tree.get_children())
            for n, i in enumerate(items):
                self.tree.insert("", "end", iid=str(n), values=(i.date, i.channel, i.duration // 60 or "", i.topic, i.title or i.website or i.urls[0][0]))
            self.vars["status"].set(f"{len(items)} Treffer")
            if select and items:
                self.tree.selection_set("0")

        def select(self):
            if not self.tree.selection():
                return
            item, media = self.items[int(self.tree.selection()[0])], self.media()
            self.current, self.sources = item, []
            self.lookup += 1
            ticket = self.lookup
            self.start_button.configure(state="disabled")
            self.quality.configure(state="disabled")
            self.vars["quality"].set("Qualitäten werden geladen …")

            def done(sources):
                if ticket != self.lookup:
                    return  # inzwischen wurde etwas anderes gewählt
                self.sources = sources or []
                self.vars["name"].set(item.filename)
                self.quality.configure(values=[s.label for s in self.sources], state="readonly" if self.sources else "disabled")
                self.vars["quality"].set(self.sources[0].label if self.sources else "Keine Streams gefunden, versuche yt-dlp" if item.website else "Keine Streams gefunden")
                if not self.busy and (self.sources or item.website):
                    self.start_button.configure(state="normal")
            self.work(lambda: media.sources(item), done)

        def start(self):
            item, source = self.current, self.sources[self.quality.current()] if self.sources else None
            target = Path(self.vars["dir"].get()).expanduser() / clean_name(self.vars["name"].get())
            crop, settings = self.crop.get(), (int(self.vars["tolerance"].get()), int(self.vars["crf"].get()), self.vars["preset"].get())
            self.cancel.clear()
            self.busy = True
            self.start_button.configure(state="disabled")
            self.cancel_button.configure(state="normal")

            def progress(percent, text):
                self.ui(lambda: (self.bar.configure(value=percent), self.vars["status"].set(f"{percent:.0f} %  {text}")))
            loader = Downloader(self.media(), self.log, progress, self.cancel)

            def job():
                path = loader.fetch(source, target, item.duration) if source else loader.ytdlp(item.website, target, None)
                return loader.crop(path, *settings) if crop else path

            def done(path):
                self.busy = False
                self.start_button.configure(state="normal")
                self.cancel_button.configure(state="disabled")
                if path:
                    self.bar.configure(value=100)
                    self.vars["status"].set("Fertig")
                    self.messagebox.showinfo("Fertig", f"Gespeichert:\n{path}")
                else:
                    self.bar.configure(value=0)
            self.work(job, done)

    root = tk.Tk()
    App(root)
    root.mainloop()


def main() -> int:
    if len(sys.argv) == 1:
        gui()
        return 0
    parser = argparse.ArgumentParser(description="Mediathek-Downloader (ohne Argumente startet die Oberfläche)")
    sub = parser.add_subparsers(dest="befehl", required=True)
    s = sub.add_parser("suche", help="Mediatheken durchsuchen")
    s.add_argument("text")
    s.add_argument("--sender", default="")
    s.add_argument("--anzahl", type=int, default=20)
    s.add_argument("--qualitaeten", action="store_true", help="verfügbare Qualitäten mit anzeigen")
    d = sub.add_parser("laden", help="Adresse oder Suchtreffer herunterladen")
    d.add_argument("text")
    d.add_argument("--sender", default="")
    d.add_argument("--nummer", type=int, default=1, help="Nummer des Suchtreffers")
    d.add_argument("--max", type=int, help="höchste Auflösung, z. B. 1080")
    d.add_argument("--codec", choices=["h264", "hevc", "vp9", "webm"], help="bevorzugter Codec bei gleicher Auflösung")
    d.add_argument("--ziel", default=".")
    d.add_argument("--name")
    d.add_argument("--crop", action="store_true", help="schwarze Balken wegschneiden (rechnet neu)")
    try:
        return cli(parser.parse_args())
    except (Cancelled, KeyboardInterrupt):
        print("\nAbgebrochen.", file=sys.stderr)
        return 130
    except (RuntimeError, requests.RequestException) as exc:
        print(f"\nFehler: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
