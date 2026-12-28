#!/usr/bin/env python3
"""Prośby o filmy z udawanym TMDB: docker-test-requests.py ADRES LOGIN HASŁO PORT_TMDB FOLDER_BIBLIOTEKI
Serwer musi mieć KINORA_TMDB_URL=http://…:PORT_TMDB. W folderze zostaje „Film Proszony (2023)”."""
import http.server, json, pathlib, secrets, sys, threading, time, urllib.error, urllib.parse, urllib.request
from concurrent.futures import ThreadPoolExecutor

url, login, password, port, folder = sys.argv[1:]
MOVIES = {1: ("Film Testowy", 2020), 2: ("Film Proszony", 2023), **{i: (f"Film Inny {i}", 2000 + i) for i in range(10, 24)}}


class Tmdb(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def do_GET(self):
        path, _, query = self.path.partition("?")
        word = urllib.parse.parse_qs(query).get("query", [""])[0].lower()
        film = lambda i: {"id": i, "media_type": "movie", "title": MOVIES[i][0], "release_date": f"{MOVIES[i][1]}-05-01", "overview": "Opis", "poster_path": "/abc.jpg"}
        body = None
        if path == "/search/multi": body = {"results": [{"id": 5, "media_type": "person", "name": "Film Aktor"}, {"id": 2, "media_type": "tv", "name": "Film Serial", "first_air_date": ""}, *[film(i) for i in MOVIES if word in MOVIES[i][0].lower()]]}
        elif path == "/tv/2": body = {"id": 2, "name": "Film Serial", "first_air_date": "", "poster_path": None}
        elif path.startswith("/movie/") and path[7:].isdigit() and int(path[7:]) in MOVIES: body = film(int(path[7:]))
        elif path == "/search/movie": body = {"results": []}
        data = json.dumps(body or {}).encode()
        self.send_response(200 if body else 404); self.send_header("Content-Length", str(len(data))); self.end_headers(); self.wfile.write(data)


threading.Thread(target=http.server.ThreadingHTTPServer(("0.0.0.0", int(port)), Tmdb).serve_forever, daemon=True).start()


def call(method, path, body=None, auth=None):
    r = urllib.request.Request(url + path, None if body is None else json.dumps(body).encode(), method=method, headers={"Content-Type": "application/json", **({"Authorization": auth} if auth else {})})
    try:
        with urllib.request.urlopen(r, timeout=30) as a: return a.status, json.loads(a.read() or "null")
    except urllib.error.HTTPError as e:
        raw = e.read()
        return e.code, json.loads(raw) if raw[:1] == b"{" else None


device = 'MediaBrowser Client="Test", Device="TV", DeviceId="prosby", Version="1"'
def app(name, secret): return device + ', Token="' + call("POST", "/Users/AuthenticateByName", {"Username": name, "Pw": secret}, device)[1]["AccessToken"] + '"'


admin = "Bearer " + call("POST", "/api/v1/auth/login", {"username": login, "password": password})[1]["accessToken"]
fresh = secrets.token_hex(12)
names = ["prosi-" + secrets.token_hex(3), "tez-" + secrets.token_hex(3)]
for n in names: call("POST", "/api/v1/admin/users", {"username": n, "displayName": n.title(), "password": fresh}, admin)
ann, bob = (app(n, fresh) for n in names)
mine = lambda who: call("GET", "/Kinora/Requests", None, who)[1]
ask = lambda who, i, series=False: call("POST", "/Kinora/Requests", {"TmdbId": i, "Series": series}, who)
search = lambda who, term: call("GET", "/Kinora/Requests/Search?searchTerm=" + urllib.parse.quote(term), None, who)[1]["Items"]
panel = lambda: call("GET", "/api/v1/admin/requests", None, admin)[1]

call("PUT", "/api/v1/settings", {"tmdbApiKey": ""}, admin)
assert not mine(ann)["Enabled"] and search(ann, "film") == [] and ask(ann, 2)[0] == 409, "bez klucza TMDB prośby są wyłączone"
call("PUT", "/api/v1/settings", {"tmdbApiKey": "test"}, admin)
try:
    assert call("GET", "/Kinora/Requests")[0] == call("GET", "/Kinora/Posters/abc.jpg")[0] == 401
    assert call("GET", "/api/v1/admin/requests", None, ann.split('Token="')[1].join(["Bearer ", ""])[:-1])[0] in (401, 403), "lista jest dla administratora"
    found = search(ann, "film")
    assert "Film Testowy" not in [f["Title"] for f in found] and "Film Aktor" not in [f["Title"] for f in found], found
    assert found[0] == {"TmdbId": 2, "Series": True, "Title": "Film Serial", "Year": None, "Overview": None, "Poster": None, "Status": None} and found[1]["Poster"] == "abc.jpg", found
    assert ask(ann, 1)[1]["Error"] == "Ten tytuł jest już w bibliotece."
    assert ask(ann, 999)[0] == 409 and ask(ann, -1)[0] == 409

    # Film i serial o tym samym numerze to dwa tytuły; ponowna prośba niczego nie dubluje.
    assert ask(ann, 2)[0] == ask(ann, 2)[0] == ask(ann, 2, True)[0] == ask(bob, 2)[0] == 200
    assert len(mine(ann)["Items"]) == 2 and mine(ann)["Left"] == 8 and len(mine(bob)["Items"]) == 1
    card = next(q for q in panel()["items"] if q["tmdbId"] == 2 and not q["series"])
    assert card["title"] == "Film Proszony" and len(card["users"]) == 2 and panel()["waiting"] == 2, card
    log = call("GET", "/api/v1/admin/events?limit=20&category=requests", None, admin)[1]["items"]
    assert any(e["title"] == "Prośba o film" and "Film Proszony (2023)" in e["detail"] for e in log), log

    # Limit 10 działa też przy wielu prośbach naraz, a cudzej prośby nie da się wycofać.
    with ThreadPoolExecutor(7) as pool: codes = [c[0] for c in pool.map(lambda i: ask(ann, i), range(10, 24))]
    assert codes.count(200) == 8 and mine(ann)["Left"] == 0, codes
    first = mine(ann)["Items"][0]["Id"]
    assert call("DELETE", f"/Kinora/Requests/{first}", None, bob)[0] == 404
    assert call("DELETE", f"/Kinora/Requests/{first}", None, ann)[0] == 204 and mine(ann)["Left"] == 1

    decide = lambda q, status: call("PUT", f"/api/v1/admin/requests/{q}", {"status": status}, admin)[0]
    status = lambda who, i, series=False: next(q["Status"] for q in mine(who)["Items"] if q["TmdbId"] == i and q["Series"] == series)
    serial = next(q for q in panel()["items"] if q["series"])["id"]
    assert decide(serial, "rejected") == 200 and status(ann, 2, True) == "rejected" and ask(ann, 2, True)[0] == 409
    assert decide(serial, "done") == decide(10 ** 6, "accepted") == 404
    assert decide(card["id"], "accepted") == 200 and status(ann, 2) == status(bob, 2) == "accepted", "decyzja dotyczy wszystkich, którzy prosili"

    # Film pojawia się w bibliotece i prośba zamyka się sama.
    new = pathlib.Path(folder) / "Film Proszony (2023)"
    new.mkdir(); (new / "Film Proszony (2023).mp4").write_bytes(b"0" * 5000)
    call("POST", "/api/v1/libraries/scan-all", {}, admin)
    for _ in range(40):
        if status(bob, 2) == "done": break
        time.sleep(1)
    item = next(q for q in mine(bob)["Items"] if q["TmdbId"] == 2)
    assert item["Status"] == "done" and call("GET", f"/Items/{item['ItemId']}", None, bob)[1]["Name"] == "Film Proszony", item
    assert "Film Proszony" not in [f["Title"] for f in search(bob, "film")]

    call("PUT", "/api/v1/admin/requests/settings", {"enabled": False}, admin)
    assert ask(bob, 15)[0] == 409 and search(bob, "film") == []
    call("PUT", "/api/v1/admin/requests/settings", {"enabled": True}, admin)
finally:
    call("PUT", "/api/v1/settings", {"tmdbApiKey": ""}, admin)
    users = call("GET", "/api/v1/admin/users", None, admin)[1]["users"]
    for u in users:
        if u["username"] in names: assert call("DELETE", f"/api/v1/admin/users/{u['id']}", None, admin)[0] in (200, 204)
assert panel()["items"] == [], "prośby znikają razem z kontem"
print("Prośby o filmy: OK")
