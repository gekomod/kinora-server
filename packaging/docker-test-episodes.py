#!/usr/bin/env python3
"""Strona „Brakujące odcinki” z udawanym TMDB i Sonarrem: docker-test-episodes.py ADRES LOGIN HASŁO PORT_TMDB PORT_SONARR HOST_WIDZIANY_Z_SERWERA FOLDER FOLDER_NA_SERWERZE
Serwer musi mieć KINORA_TMDB_URL=http://…:PORT_TMDB. Zakłada bibliotekę „Seriale z brakami” i na końcu ją usuwa razem ze swoimi plikami."""
import http.server, json, pathlib, re, shutil, sys, threading, time, urllib.error, urllib.parse, urllib.request

url, login, password, tmdb_port, sonarr_port, host, folder, inside = sys.argv[1:]
# Serial 50 jest w Sonarrze: brakuje S01E02, S01E04 i całego sezonu 2. Serialu 51 Sonarr nie zna.
SHOWS = {50: ("Serial Brakowy", {1: 4, 2: 3, 3: 2}), 51: ("Serial <Nowy>", {1: 2})}
FILES = {"Serial Brakowy": ["S01E01", "S01E03", "S03E01", "S03E02"], "Serial Nowy": ["S01E01"]}
calls, series, queue, loading, state = [], {1: {"id": 1, "title": "Serial Brakowy", "tmdbId": 50, "tvdbId": 9050}}, [], {}, {"down": False}


class Fake(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def reply(self, code, body):
        data = json.dumps(body).encode()
        self.send_response(code); self.send_header("Content-Length", str(len(data))); self.end_headers(); self.wfile.write(data)


class Tmdb(Fake):
    def do_GET(self):
        path, _, query = self.path.partition("?")
        parts = path.strip("/").split("/")
        about = lambda i: {"id": i, "name": SHOWS[i][0], "first_air_date": "2015-01-01"}
        if path == "/search/tv":
            word = urllib.parse.parse_qs(query).get("query", [""])[0].lower()
            return self.reply(200, {"results": [about(i) for i in SHOWS if word.split()[-1] in SHOWS[i][0].lower()]})
        if parts[0] != "tv" or not parts[1].isdigit() or int(parts[1]) not in SHOWS: return self.reply(404, {})
        show, seasons = int(parts[1]), SHOWS[int(parts[1])][1]
        if parts[2:] == ["external_ids"]: self.reply(200, {"tvdb_id": 9000 + show})
        elif len(parts) == 2: self.reply(200, {**about(show), "seasons": [{"season_number": s, "episode_count": n} for s, n in seasons.items()], "last_episode_to_air": {"season_number": max(seasons), "episode_number": seasons[max(seasons)]}})
        elif parts[2] == "season" and int(parts[3]) in seasons: self.reply(200, {"episodes": [{"episode_number": e, "name": f"Tytuł & {e}", "air_date": "2015-02-01"} for e in range(1, seasons[int(parts[3])] + 1)]})
        else: self.reply(404, {})


def episodes(i):
    show = series[i]["tmdbId"]
    return [{"id": i * 1000 + s * 100 + e, "seriesId": i, "seasonNumber": s, "episodeNumber": e, "hasFile": False} for s, n in SHOWS[show][1].items() for e in range(1, n + 1)]


class Sonarr(Fake):
    def handle_any(self):
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length") or 0)) or "null")
        path = self.path.removeprefix("/api/v3/")
        calls.append((self.command, path, body))
        if state["down"]: return self.reply(503, {})
        if path == "rootfolder": return self.reply(200, [{"id": 1, "path": "/seriale"}])
        if path == "qualityprofile": return self.reply(200, [{"id": 4, "name": "Any"}])
        if (self.command, path) == ("POST", "series"):
            i = len(series) + 1; series[i] = {**body, "id": i, "tmdbId": body["tvdbId"] - 9000}; loading[i] = 2
            return self.reply(201, series[i])
        if path == "series": return self.reply(200, list(series.values()))
        if path.startswith("series?tvdbId="): return self.reply(200, [x for x in series.values() if x["tvdbId"] == int(path[14:])])
        if re.fullmatch(r"series/\d+", path):
            i = int(path[7:]); x = {k: v for k, v in series[i].items() if k != "addOptions"}
            if loading.get(i): loading[i] -= 1; x["addOptions"] = series[i]["addOptions"]
            return self.reply(200, x)
        if path.startswith("episode?seriesId="): return self.reply(200, [] if loading.get(int(path[17:])) else episodes(int(path[17:])))
        if path.startswith("queue/details"): return self.reply(200, queue)
        if self.command in ("PUT", "POST") and path in ("episode/monitor", "series/editor", "command"): return self.reply(202, {})
        self.reply(404, {})
    do_GET = do_POST = do_PUT = handle_any


for port, handler in (tmdb_port, Tmdb), (sonarr_port, Sonarr):
    threading.Thread(target=http.server.ThreadingHTTPServer(("0.0.0.0", int(port)), handler).serve_forever, daemon=True).start()


def call(method, path, body=None):
    r = urllib.request.Request(url + path, None if body is None else json.dumps(body).encode(), method=method, headers={"Content-Type": "application/json", **({"Authorization": admin} if admin else {})})
    try:
        with urllib.request.urlopen(r, timeout=60) as a: return a.status, json.loads(a.read() or "null")
    except urllib.error.HTTPError as e:
        raw = e.read()
        return e.code, json.loads(raw) if raw[:1] == b"{" else None


def until(check, what, seconds=30):
    for _ in range(seconds * 2):
        if got := check(): return got
        time.sleep(.5)
    raise AssertionError(f"{what}; Sonarr dostał: {calls}; strona: {page()}")


admin = None
admin = "Bearer " + call("POST", "/api/v1/auth/login", {"username": login, "password": password})[1]["accessToken"]
plugins, me = "/api/v1/admin/plugins", "brakujace-odcinki"
page = lambda action="": call("POST", f"{plugins}/{me}/page", {"action": action, "values": {}})[1]["html"]
enable = lambda i, on=True: call("PUT", f"{plugins}/{i}/enabled", {"enabled": on})[1]["error"]
sent = lambda what: [b for m, p, b in calls if m != "GET" and p == what]
row = lambda html, name: next(r for r in re.findall(r"<tr>.*?</tr>", html.split("<h3>Serial Brakowy")[1]) if f">{name}<" in r)
HINT, ADD = "wgraj i włącz plugin „Sonarr”", "Dodaj do pobrania"

for show, names in FILES.items():
    for n in names:
        path = pathlib.Path(folder) / show / f"Season {n[1:3]}" / f"{show} {n}.mkv"
        path.parent.mkdir(parents=True, exist_ok=True); path.write_bytes(b"0" * 5000)
call("PUT", "/api/v1/settings", {"tmdbApiKey": "test"})
library = call("POST", "/api/v1/libraries", {"name": "Seriale z brakami", "type": "series"})[1]["id"]
try:
    call("POST", f"/api/v1/libraries/{library}/paths", {"path": inside})
    call("POST", f"/api/v1/libraries/{library}/scan", {})
    until(lambda: [m for m in call("GET", "/api/v1/media?limit=200")[1]["items"] if "Serial Nowy" in json.dumps(m)], "seriale nie weszły do biblioteki")
    time.sleep(3)
    call("POST", f"{plugins}/examples/odcinki", {}); assert enable(me) is None

    # Bez pluginu „Sonarr” jest lista i podpowiedź, ale bez przycisków pobierania.
    html = until(lambda: "S01E02" in (h := page()) and h, "brak listy")
    assert HINT in html and ADD not in html and "pobierz|" not in html and "Sprawdź teraz" in html, html
    assert "Brakujące odcinki: 6, seriale: 2" in html and "Cały sezon 2" in html and "S01E04" in html and "S01E03" not in html, html
    assert "Serial &lt;Nowy&gt;" in html and "Tytuł &amp; 2" in html and "<Nowy>" not in html, "tekst z TMDB ma być zabezpieczony"
    page("pobierz|50"); assert not calls

    call("POST", f"{plugins}/examples/sonarr", {})
    assert HINT in page(), "sam wgrany, ale wyłączony Sonarr nie wystarcza"
    assert call("PUT", f"{plugins}/sonarr/settings", {"url": f"http://{host}:{sonarr_port}", "key": "k"})[1]["error"] is None and enable("sonarr") is None
    html = page()
    assert HINT not in html and html.count(ADD) == 4 and "Dodaj wszystkie do pobrania" in html and "Tego serialu nie ma jeszcze w Sonarrze" in html, html

    # To, co Sonarr już pobiera, nie ma przycisku.
    queue.append({"seriesId": 1, "status": "downloading", "size": 1000, "sizeleft": 580, "trackedDownloadStatus": "ok", "episode": {"seasonNumber": 1, "episodeNumber": 2}})
    html = page(); assert "Pobiera się, 42%" in row(html, "S01E02") and "<button" not in row(html, "S01E02") and "<button" in row(html, "S01E04"), html
    queue[0]["trackedDownloadStatus"] = "warning"
    assert "sprawdź w Sonarrze" in row(page(), "S01E02") and "Szukaj ponownie" in row(page(), "S01E02"); queue.clear()

    # Jeden odcinek, kliknięty dwa razy: jedno wyszukiwanie i nic poza nim.
    calls.clear(); page("pobierz|50|1|4"); page("pobierz|50|1|4")
    until(lambda: sent("command"), "nie zlecono szukania"); time.sleep(1)
    assert sent("command") == [{"name": "EpisodeSearch", "episodeIds": [1104]}] and sent("episode/monitor") == [{"episodeIds": [1104], "monitored": True}] and not sent("series"), calls
    assert "Sonarr szuka od" in row(page(), "S01E04") and "<button" not in row(page(), "S01E04")
    # „Dodaj wszystkie” bierze resztę: pojedynczy odcinek i cały sezon.
    calls.clear(); page("pobierz|50")
    until(lambda: len(sent("command")) == 2, "nie zlecono reszty")
    assert sent("command") == [{"name": "SeasonSearch", "seriesId": 1, "seasonNumber": 2}, {"name": "EpisodeSearch", "episodeIds": [1102]}], calls

    # Nowy serial: dodany bez pobierania całości, a odcinek wybrany dopiero, gdy Sonarr skończy wczytywanie.
    calls.clear(); page("pobierz|51|1|2")
    until(lambda: sent("command"), "nie zlecono odcinka nowego serialu")
    assert sent("series")[0]["addOptions"] == {"monitor": "none", "searchForMissingEpisodes": False} and sent("command") == [{"name": "EpisodeSearch", "episodeIds": [2102]}], calls
    assert [p for m, p, b in calls].count("series/2") == 3, "wybór przed końcem wczytywania zostałby skasowany"

    # Awaria Sonarra: lista zostaje, przyciski znikają, a powód jest na górze.
    state["down"] = True; html = page(); state["down"] = False
    assert "Sonarr zgłosił błąd 503" in html and "S01E02" in html and "pobierz|" not in html, html
    # Odcinek, który doszedł do biblioteki, znika z listy bez nowego sprawdzania.
    (pathlib.Path(folder) / "Serial Brakowy/Season 01/Serial Brakowy S01E02.mkv").write_bytes(b"0" * 5000)
    call("POST", f"/api/v1/libraries/{library}/scan", {})
    until(lambda: "S01E02</th><td>" not in page().split("<h3>Serial Brakowy")[1], "dodany odcinek nadal na liście")
    enable("sonarr", False); assert HINT in page()
finally:
    for p in me, "sonarr": call("DELETE", f"{plugins}/{p}")
    call("DELETE", f"/api/v1/libraries/{library}")
    call("PUT", "/api/v1/settings", {"tmdbApiKey": ""})
    for show in FILES: shutil.rmtree(pathlib.Path(folder) / show, ignore_errors=True)
print("Brakujące odcinki: OK")
