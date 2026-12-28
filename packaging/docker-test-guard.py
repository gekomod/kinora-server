#!/usr/bin/env python3
"""Blokada zgadywania haseł i kopia bazy w drugim folderze: docker-test-guard.py ADRES LOGIN HASŁO FOLDER [ZŁY_FOLDER...]
Na końcu blokuje logowanie ze swojego adresu na 15 minut, więc uruchamiaj jako ostatni."""
import json, secrets, sys, urllib.error, urllib.request
from concurrent.futures import ThreadPoolExecutor

url, login, password, folder, *wrong = sys.argv[1:]


def call(method, path, body=None, auth=None):
    r = urllib.request.Request(url + path, None if body is None else json.dumps(body).encode(), method=method, headers={"Content-Type": "application/json", **({"Authorization": auth} if auth else {})})
    try:
        with urllib.request.urlopen(r, timeout=90) as a: return a.status, json.loads(a.read() or "null"), a.headers
    except urllib.error.HTTPError as e:
        raw = e.read()
        return e.code, json.loads(raw) if raw[:1] == b"{" else None, e.headers


panel = lambda name, secret: call("POST", "/api/v1/auth/login", {"username": name, "password": secret})
app = lambda name, secret: call("POST", "/Users/AuthenticateByName", {"Username": name, "Pw": secret}, 'MediaBrowser Client="Test", Device="TV", DeviceId="t", Version="1"')
token = "Bearer " + panel(login, password)[1]["accessToken"]

blocked = lambda: [e for e in call("GET", "/api/v1/admin/events?limit=100&category=auth", None, token)[1]["items"] if e["title"] == "Zablokowano zgadywanie hasła"]
before = {e["id"] for e in blocked()}

copy = "/api/v1/admin/backups/copy"
assert call("GET", copy)[0] == 401
for bad in ["kopie", "/nie/ma/takiego", *wrong]:
    code, a, _ = call("PUT", copy, {"folder": bad}, token)
    assert code == 400 and a["error"], (bad, code, a)
    print("odrzucony", bad, "-", a["error"])
code, a, _ = call("PUT", copy, {"folder": folder}, token)
assert code == 200 and a["lastUtc"] and not a["error"], (code, a)
assert call("POST", "/api/v1/admin/backups", None, token)[1]["copied"] is True
print("Druga kopia: OK")

for _ in range(4): assert panel(login, "zle-haslo")[0] == 401
assert panel(login, password)[0] == 200, "dobre hasło przed limitem działa i zeruje licznik"
for _ in range(4): assert panel(login, "zle-haslo")[0] == 401
assert app(login, password)[0] == 200
# Wiele naraz nie omija limitu, a panel i aplikacje liczą się razem.
victim = "ofiara-" + secrets.token_hex(3)
with ThreadPoolExecutor(6) as pool: codes = [c[0] for c in pool.map(lambda i: (app if i % 2 else panel)(victim, f"zle{i}"), range(12))]
assert codes.count(401) == 5 and codes.count(429) == 7, codes
code, a, head = panel(victim.upper(), "zle")
assert code == 429 and "15 min" in a["error"] and 0 < int(head["Retry-After"]) <= 900, (code, a)
assert panel(login, password)[0] == 200, "inne konto z tego adresu dalej się loguje"
tries = [panel(f"nikt-{i}", "zle")[0] for i in range(16)]
assert tries == [401] * 15 + [429], tries
assert panel(login, password)[0] == 429, "po 20 pomyłkach cały adres czeka"
assert call("GET", "/api/v1/admin/me", None, token)[0] == 200, "zalogowani działają dalej"
found = [e for e in blocked() if e["id"] not in before]
assert len(found) == 2 and all(e["level"] == "error" for e in found), found
print("Blokada logowania: OK")
