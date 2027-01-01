#!/usr/bin/env python3
"""Plugin „Sonarr” z udawanym Sonarrem i TMDB: docker-test-sonarr.py ADRES LOGIN HASŁO PORT_TMDB PORT_SONARR HOST_WIDZIANY_Z_SERWERA
Serwer musi mieć KINORA_TMDB_URL=http://…:PORT_TMDB."""
import http.server, json, pathlib, secrets, sys, threading, time, urllib.error, urllib.request

url, login, password, tmdb_port, sonarr_port, host = sys.argv[1:]
KEY = secrets.token_hex(16)
calls, shows, state = [], {}, {"down": False, "hang": False}


class Fake(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def reply(self, code, body):
        data = json.dumps(body).encode()
        self.send_response(code); self.send_header("Content-Length", str(len(data))); self.end_headers(); self.wfile.write(data)


class Tmdb(Fake):
    def do_GET(self):
        kind, _, number = self.path.partition("?")[0].strip("/").partition("/")
        if number.endswith("/external_ids"): self.reply(200, {"tvdb_id": None if number.startswith("107/") else 9000 + int(number.split("/")[0])})
        elif kind in ("movie", "tv") and number.isdigit(): self.reply(200, {"id": int(number), "title": f"Film {number}", "name": f"Do pobrania {number}", "release_date": "2024-05-01", "first_air_date": "2024-05-01", "overview": "Opis"})
        else: self.reply(404, {})


class Sonarr(Fake):
    def handle_any(self):
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length") or 0)) or "null")
        path = self.path.removeprefix("/api/v3/")
        calls.append((self.command, path, body))
        if state["hang"]: time.sleep(15)
        if state["down"]: return self.reply(503, {})
        if self.headers.get("X-Api-Key") != KEY: return self.reply(401, {})
        if path == "rootfolder": return self.reply(200, [{"id": 1, "path": "/seriale/"}, {"id": 2, "path": "/bajki"}])
        if path == "qualityprofile": return self.reply(200, [{"id": 1, "name": "Any"}, {"id": 6, "name": "HD-1080p"}])
        if path.startswith("series?tvdbId="): return self.reply(200, [m for m in shows.values() if m["tvdbId"] == int(path[14:])])
        if (self.command, path) == ("POST", "series"):
            if body["tvdbId"] == 9104: return self.reply(400, [{"propertyName": "TvdbId", "errorMessage": "Nie znam takiego serialu."}])
            shows[body["tvdbId"]] = {**body, "id": len(shows) + 1}
            return self.reply(201, shows[body["tvdbId"]])
        if (self.command, path) in (("PUT", "series/editor"), ("POST", "command")): return self.reply(202, {})
        self.reply(404, {})
    do_GET = do_POST = do_PUT = handle_any


for port, handler in (tmdb_port, Tmdb), (sonarr_port, Sonarr):
    threading.Thread(target=http.server.ThreadingHTTPServer(("0.0.0.0", int(port)), handler).serve_forever, daemon=True).start()


def call(method, path, body=None, auth=None):
    data = body if isinstance(body, bytes) else None if body is None else json.dumps(body).encode()
    r = urllib.request.Request(url + path, data, method=method, headers={"Content-Type": "application/json", **({"Authorization": auth} if auth else {})})
    try:
        with urllib.request.urlopen(r, timeout=60) as a: return a.status, json.loads(a.read() or "null")
    except urllib.error.HTTPError as e:
        raw = e.read()
        return e.code, json.loads(raw) if raw[:1] == b"{" else None


def until(check, what, seconds=20):
    for _ in range(seconds * 5):
        if check(): return
        time.sleep(.2)
    raise AssertionError(f"{what}; Sonarr dostał: {calls}; dziennik: {log()}")


admin = "Bearer " + call("POST", "/api/v1/auth/login", {"username": login, "password": password})[1]["accessToken"]
fresh, names = secrets.token_hex(12), ["sonarr-" + secrets.token_hex(3) for _ in range(2)]
device = 'MediaBrowser Client="Test", Device="TV", DeviceId="sonarr", Version="1"'
def person(name):
    call("POST", "/api/v1/admin/users", {"username": name, "displayName": name, "password": fresh}, admin)
    return device + ', Token="' + call("POST", "/Users/AuthenticateByName", {"Username": name, "Pw": fresh}, device)[1]["AccessToken"] + '"'

plugins = "/api/v1/admin/plugins"
log = lambda: [f"{e['title']}: {e['detail']}" for e in call("GET", "/api/v1/admin/events?limit=50&category=plugins", None, admin)[1]["items"]]
lists = lambda **s: call("POST", f"{plugins}/sonarr/choices", s, admin)[1]
save = lambda **s: call("PUT", f"{plugins}/sonarr/settings", s, admin)[1]["error"]
added = lambda: [b for m, p, b in calls if (m, p) == ("POST", "series")]
searched = lambda: [b for m, p, b in calls if (m, p) == ("POST", "command")]
ask = lambda who, i, series=True: call("POST", "/Kinora/Requests", {"TmdbId": i, "Series": series}, who)
card = lambda i: next(q["id"] for q in call("GET", "/api/v1/admin/requests", None, admin)[1]["items"] if q["tmdbId"] == i)
def decide(i, status): assert call("PUT", f"/api/v1/admin/requests/{card(i)}", {"status": status}, admin)[0] == 200

call("PUT", "/api/v1/settings", {"tmdbApiKey": "test"}, admin)
try:
    ann, bob = map(person, names)
    assert call("POST", f"{plugins}/examples/sonarr", {}, admin)[1]["id"] == "sonarr"
    assert "Włącz plugin" in lists()["error"], "wyłączony plugin nie ma prawa działać"
    assert "Wpisz adres" in call("PUT", f"{plugins}/sonarr/enabled", {"enabled": True}, admin)[1]["error"]
    # Złe ustawienia widać od razu przy zapisie.
    good = f"http://{host}:{sonarr_port}/"
    # Listy folderów i profili działają przed zapisem: z tym, co wpisano w formularzu.
    assert "Wpisz adres" in lists()["error"] and "klucz" in lists(url=good, key="zly")["error"]
    assert lists(url=good, key=KEY) == {"lists": {"folder": ["/seriale/", "/bajki"], "profile": ["Any", "HD-1080p"]}}, lists(url=good, key=KEY)
    assert "Wpisz adres" in lists()["error"], "samo pytanie o listy niczego nie zapisuje"
    assert "postać" in save(url="sonarr", key=KEY)
    assert "Brak połączenia" in save(url=f"http://{host}:1")
    state["hang"] = True
    assert "nie odpowiada" in save(url=good), "brak odpowiedzi ma być opisany słowami"
    state["hang"] = False
    assert "klucz" in save(url=good, key="zly")
    assert "/seriale/, /bajki" in save(key=KEY, folder="/nie-ma")
    assert "HD-1080p" in save(folder="/bajki/", profile="4K")
    assert save(profile="hd-1080P") is None, log()
    assert "lists" in lists(url=good, key=""), "pusty klucz oznacza zapisany"

    assert "klucz" in save(key="zly") and save(key=KEY) is None, "zły klucz ma być widoczny także po udanym połączeniu"
    state["hang"] = True
    assert save(key=KEY) is None, "znany adres bez odpowiedzi: plugin ma czekać na Sonarra"
    state["hang"] = False

    # Jedno „Dodam” to jeden serial w Sonarrze, choć prosiły dwie osoby, a przycisk kliknięto dwa razy.
    for who in ann, bob: assert ask(who, 101)[0] == 200
    time.sleep(1); assert not added(), "sama prośba niczego nie pobiera"
    calls.clear(); decide(101, "accepted"); decide(101, "accepted")
    until(added, "serial nie trafił do Sonarra")
    assert added()[0] == {"title": "Do pobrania 101", "year": 2024, "tvdbId": 9101, "qualityProfileId": 6, "rootFolderPath": "/bajki", "seriesType": "standard", "seasonFolder": True, "monitored": True, "addOptions": {"monitor": "all", "searchForMissingEpisodes": True}}, added()
    quiet = len(calls); time.sleep(12)
    assert len(calls) == quiet == 4, f"bez kliknięcia plugin ma milczeć: {calls}"

    # Film i odrzucony serial nie idą do Sonarra. Serial, który już tam jest, jest szukany ponownie.
    ask(ann, 102, False); decide(102, "accepted"); ask(ann, 103); decide(103, "rejected")
    decide(101, "rejected"); decide(101, "new"); decide(101, "accepted")
    until(searched, "brak ponownego szukania")
    assert len(added()) == 1 and searched() == [{"name": "SeriesSearch", "seriesId": 1}], calls
    ask(ann, 104); decide(104, "accepted")
    until(lambda: any("Nie znam takiego serialu." in x for x in log()), "brak powodu odmowy w dzienniku")
    ask(ann, 107); decide(107, "accepted")
    until(lambda: any("numeru TVDB" in x for x in log()), "brak wpisu o numerze TVDB")

    # Sonarr nie działa: serial czeka, a odrzucony w tym czasie już nie. Ta kopia pluginu ponawia co 10 sekund zamiast co 5 minut.
    source = (pathlib.Path(__file__).parent.parent / "examples/plugins/sonarr/Plugin.cs").read_text(encoding="utf-8")
    assert source.count("FromMinutes(5)") == 1
    assert call("POST", f"{plugins}/upload?name=Sonarr.cs", source.replace("FromMinutes(5)", "FromSeconds(10)").encode(), admin)[1]["id"] == "sonarr"
    state["down"] = True
    save(folder="") # wgrana kopia jest wyłączona, dopóki ktoś jej nie włączy
    assert call("PUT", f"{plugins}/sonarr/enabled", {"enabled": True}, admin)[1]["error"] is None, "znany adres: plugin ma czekać na Sonarra"
    for i in 105, 106: ask(ann, i); decide(i, "accepted")
    until(lambda: sum("Serial czeka na Sonarra" in x for x in log()) == 2, "brak wpisu o czekaniu")
    decide(105, "rejected"); time.sleep(1); calls.clear(); state["down"] = False
    until(added, "plugin nie ponowił próby")
    time.sleep(1); assert [(b["tvdbId"], b["rootFolderPath"]) for b in added()] == [(9106, "/seriale/")], added()
    assert not any(KEY in x for x in log()), "klucz w dzienniku"
finally:
    call("DELETE", f"{plugins}/sonarr", None, admin)
    call("PUT", "/api/v1/settings", {"tmdbApiKey": ""}, admin)
    for u in call("GET", "/api/v1/admin/users", None, admin)[1]["users"]:
        if u["username"] in names: call("DELETE", f"/api/v1/admin/users/{u['id']}", None, admin)
print("Plugin Sonarr: OK")
