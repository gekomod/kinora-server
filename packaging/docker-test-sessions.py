#!/usr/bin/env python3
"""Sesje i historia: docker-test-sessions.py ADRES LOGIN HASŁO (administrator)."""
import json, secrets, sys, urllib.error, urllib.request
from concurrent.futures import ThreadPoolExecutor

url, login, password = sys.argv[1:4]


def call(method, path, body=None, auth=None):
    r = urllib.request.Request(url + path, None if body is None else json.dumps(body).encode(), method=method, headers={"Content-Type": "application/json", **({"Authorization": auth} if auth else {})})
    try:
        with urllib.request.urlopen(r, timeout=30) as a: return a.status, json.loads(a.read() or "null")
    except urllib.error.HTTPError as e: return e.code, None


def app(device):
    """Token aplikacji zalogowanej z urządzenia o tym identyfikatorze."""
    code, a = call("POST", "/Users/AuthenticateByName", {"Username": login, "Pw": password}, f'MediaBrowser Client="Sesje", Device="TV", DeviceId="{device}", Version="1"')
    assert code == 200, code
    return a["AccessToken"]


works = lambda token: call("GET", "/Users/Me", auth=f'MediaBrowser Token="{token}"')[0] == 200
panel = "Bearer " + call("POST", "/api/v1/auth/login", {"username": login, "password": password})[1]["accessToken"]
mine = lambda: [x for x in call("GET", "/api/v1/admin/devices", auth=panel)[1]["logins"] if "Sesje (TV)" in x["label"]]
try:
    tv, other = secrets.token_hex(8), secrets.token_hex(8)
    first, second = app(tv), app(other)
    assert works(first) and works(second) and len(mine()) == 2, "dwa telewizory to dwie sesje"
    again = app(tv)
    assert works(again) and works(second) and not works(first) and len(mine()) == 2, "ponowne logowanie zastępuje poprzednie"
    for _ in range(3):
        with ThreadPoolExecutor(4) as pool: both = list(pool.map(app, [tv] * 4))
        assert sum(map(works, both)) == 1, "z jednoczesnych logowań zostaje dokładnie jedno"
    a, b = app("tv"), app("tv")
    assert works(a) and works(b), "zbyt prosty identyfikator nie wylogowuje innych"
    assert all(x["lastUsedUtc"] for x in mine()), mine()
    h = call("GET", "/api/v1/admin/activity/history?limit=1&page=1", auth=panel)[1]
    assert h["page"] == 1 and h["totalPages"] == max(1, h["total"]) and len(h["items"]) == min(1, h["total"]), h
    last = call("GET", "/api/v1/admin/activity/history?limit=1&page=999999", auth=panel)[1]
    assert last["page"] == h["totalPages"], last
    print("Sesje i historia: OK")
finally:
    for x in mine(): call("DELETE", f"/api/v1/admin/devices/{x['id']}", auth=panel)
