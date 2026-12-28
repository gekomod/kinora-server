#!/usr/bin/env python3
"""Rangi kont: docker-test-ranks.py ADRES LOGIN HASŁO (konto właściciela). Zakłada i usuwa własne konta."""
import json, secrets, sys, urllib.error, urllib.request

url, login, password = sys.argv[1:4]
PASS = secrets.token_hex(12)


def call(method, path, body=None, token=None, headers=None):
    r = urllib.request.Request(url + path, None if body is None else json.dumps(body).encode(), method=method,
                               headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {}), **(headers or {})})
    try:
        with urllib.request.urlopen(r, timeout=30) as a: code, raw = a.status, a.read()
    except urllib.error.HTTPError as e: code, raw = e.code, e.read()
    try: return code, json.loads(raw)
    except ValueError: return code, raw


def check(what, got, want):
    assert got[0] == want, f"{what}: jest {got}, miało być {want}"


def sign_in(name, secret=PASS):
    a = call("POST", "/api/v1/auth/login", {"username": name, "password": secret})
    check("logowanie " + name, a, 200)
    return a[1]["accessToken"]


API = "/api/v1/admin"
owner = sign_in(login, password)
people = lambda: {u["username"]: u for u in call("GET", API + "/users", token=owner)[1]["users"]}
for name in ("ranga-ania", "ranga-ola", "ranga-jan"):
    if name in people(): call("DELETE", f"{API}/users/{people()[name]['id']}", token=owner)
made = []


def add(name, role=None, token=owner):
    a = call("POST", API + "/users", {"username": name, "displayName": name, "password": PASS, "role": role}, token)
    if a[0] == 201: made.append(a[1]["id"])
    return a


def edit(uid, token=owner, **change):
    u = next(x for x in people().values() if x["id"] == uid)
    return call("PUT", f"{API}/users/{uid}", {"username": u["username"], "displayName": u["displayName"], **change}, token)


try:
    boss = people()[login]["id"]
    assert people()[login]["owner"] is True and call("GET", API + "/me", token=owner)[1]["owner"] is True
    check("Ania", add("ranga-ania"), 201); check("Jan", add("ranga-jan"), 201); check("Ola od razu", add("ranga-ola", "admin"), 201)
    ania, jan, ola = made
    assert people()["ranga-ola"]["role"] == "admin" and people()["ranga-ania"]["role"] == "user"
    check("zła ranga", edit(ania, role="king"), 400)
    check("zła ranga nowego konta", add("ranga-zla", "king"), 400)
    check("własna ranga", edit(boss, role="user"), 400)

    # Nadanie: stare tokeny nic nie dają, nowe logowanie otwiera panel, aplikacja nigdy.
    check("ograniczenie bibliotek", call("PUT", f"{API}/users/{ania}/libraries", {"all": False, "libraries": []}, owner), 200)
    before = sign_in("ranga-ania")
    check("domownik w panelu", call("GET", API + "/users", token=before), 401)
    check("nadanie", edit(ania, role="admin"), 200)
    check("stary token po nadaniu", call("GET", API + "/users", token=before), 401)
    helper = sign_in("ranga-ania")
    me = call("GET", API + "/me", token=helper); check("panel", me, 200); assert me[1]["owner"] is False
    assert call("GET", f"{API}/users/{ania}/libraries", token=owner)[1]["all"] is True
    check("zapis bez pola ranga", edit(ania, displayName="Ania"), 200); assert people()["ranga-ania"]["role"] == "admin"
    app = call("POST", "/Users/AuthenticateByName", {"Username": "ranga-ania", "Pw": PASS}, headers={"Authorization": 'MediaBrowser Client="Test", Device="TV", DeviceId="t", Version="1"'})
    check("aplikacja", app, 200)
    check("token aplikacji w panelu", call("GET", API + "/users", token=app[1]["AccessToken"]), 401)

    # Administrator zarządza domownikami i sobą, ale nie właścicielem ani innym administratorem.
    check("nazwa domownika", edit(jan, helper, displayName="Janek"), 200)
    check("własna nazwa", edit(ania, helper, displayName="Anna"), 200)
    check("ranga od administratora", edit(jan, helper, role="admin"), 403)
    check("nowy administrator od administratora", add("ranga-zla", "admin", helper), 403)
    check("własna ranga administratora", edit(ania, helper, role="user"), 403)
    logins = call("GET", API + "/devices", token=owner)[1]["logins"]
    for uid, name in ((boss, login), (ola, "ranga-ola")):
        check("edycja " + name, edit(uid, helper, password=secrets.token_hex(12)), 403)
        check("ukośnik " + name, call("PUT", f"/API/v1/Admin/users/{uid}/", {"username": name, "displayName": "x"}, helper), 403)
        check("blokada " + name, call("PUT", f"{API}/users/{uid}/enabled", {"enabled": False}, helper), 403)
        check("usunięcie " + name, call("DELETE", f"{API}/users/{uid}", token=helper), 403)
        check("klucz API " + name, call("POST", API + "/api-keys", {"label": "test", "userId": uid}, helper), 403)
        check("kod " + name, call("POST", API + "/quick-connect/approve", {"code": "000000", "userId": uid}, helper), 403)
    check("wylogowanie właściciela", call("DELETE", f"{API}/devices/{next(x['id'] for x in logins if x['username'] == login)}", token=helper), 403)
    check("klucz właściciela", call("POST", API + "/api-keys", {"label": "ranga-test"}, owner), 200)
    key = next(k["id"] for k in call("GET", API + "/api-keys", token=owner)[1]["keys"] if k["label"] == "ranga-test" and not k["revoked"])
    check("unieważnienie klucza właściciela", call("DELETE", f"{API}/api-keys/{key}", token=helper), 403)
    check("sprzątanie klucza", call("DELETE", f"{API}/api-keys/{key}", token=owner), 200)

    # Drogi naokoło: kod z pluginu, baza z hasłami, podmieniona aktualizacja.
    for method, path in (("POST", "/plugins/install"), ("POST", "/plugins/upload?name=a.cs"), ("POST", "/plugins/examples/x"), ("POST", "/plugins/x/update"), ("PUT", "/plugins/x/enabled"), ("DELETE", "/plugins/x"), ("DELETE", "/plugins/page"),
                         ("GET", "/backups/x.db/download"), ("POST", "/backups/x.db/restore"), ("DELETE", "/backups/x.db"),
                         ("POST", "/updates/config"), ("POST", "/updates/stage"), ("POST", "/updates/install"), ("POST", "/updates/rollback/")):
        check("tylko właściciel: " + path, call(method, API + path, {} if method != "GET" else None, helper), 403)
    for path in ("/plugins", "/backups", "/updates/config", "/events", "/devices"):
        check("dla administratora: " + path, call("GET", API + path, token=helper), 200)

    # Odebranie działa na otwartą sesję, a ponowne nadanie jej nie wskrzesza.
    check("odebranie", edit(ania, role="user"), 200)
    check("po odebraniu", call("GET", API + "/users", token=helper), 401)
    check("ponowne nadanie", edit(ania, role="admin"), 200)
    check("stara sesja po ponownym nadaniu", call("GET", API + "/users", token=helper), 401)
    check("właściciel dalej w panelu", call("GET", API + "/users", token=owner), 200)
    print("Rangi kont: OK")
finally:
    for uid in made: call("DELETE", f"{API}/users/{uid}", token=owner)
