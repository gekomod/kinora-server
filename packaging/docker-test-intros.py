#!/usr/bin/env python3
"""Plugin „Pomiń czołówkę” na wymyślonym serialu: docker-test-intros.py ADRES LOGIN HASŁO FOLDER FOLDER_NA_SERWERZE FFMPEG...
Zakłada bibliotekę „Seriale testowe” i na końcu ją usuwa. Pliki sprząta wywołujący."""
import array, json, math, pathlib, random, shutil, subprocess, sys, time, urllib.error, urllib.request

url, login, password, folder, inside, *ffmpeg = sys.argv[1:]
RATE = 8000


def music(seed, seconds):
    """Losowa melodia z dwóch głosów i szumu: inne ziarno, inna melodia."""
    r, out = random.Random(seed), array.array("h")
    voice = lambda f, n: [int(5000 * math.sin(2 * math.pi * f * i / RATE) + 2500 * math.sin(4 * math.pi * f * i / RATE)) for i in range(n)]
    notes = {k: voice(200 * 2 ** (k / 12), 3000) for k in range(30)}
    while len(out) < seconds * RATE:
        n, a, b = r.choice((1000, 1500, 2000, 3000)), notes[r.randrange(30)], notes[r.randrange(30)]
        out.extend(x + y + r.randrange(-600, 600) for x, y in zip(a[:n], b[:n]))
    return out[:int(seconds * RATE)]


def episode(name, sound, codec, volume=1.0):
    path = pathlib.Path(folder) / "Serial Testowy" / f"Season {name[1:3]}" / f"Serial Testowy {name}.mkv"
    path.parent.mkdir(parents=True, exist_ok=True)
    made = subprocess.run([*ffmpeg, "-hide_banner", "-loglevel", "error", "-f", "s16le", "-ar", str(RATE), "-ac", "1", "-i", "pipe:0", "-f", "lavfi", "-i", "color=black:size=64x36:rate=5",
        "-map", "1:v", "-map", "0:a", "-af", f"volume={volume},apad=whole_dur=150", "-t", "150", "-ar", "48000", "-ac", "2", "-c:a", codec, "-b:a", "96k", "-c:v", "libx264", "-preset", "ultrafast", "-f", "matroska", "pipe:1"],
        input=sound.tobytes(), capture_output=True)
    assert made.returncode == 0, made.stderr.decode()[-500:]
    path.write_bytes(made.stdout)
    return path


def call(method, path, body=None, auth=None):
    r = urllib.request.Request(url + path, None if body is None else json.dumps(body).encode(), method=method, headers={"Content-Type": "application/json", **({"Authorization": auth} if auth else {})})
    try:
        with urllib.request.urlopen(r, timeout=60) as a: return a.status, json.loads(a.read() or "null")
    except urllib.error.HTTPError as e:
        raw = e.read()
        return e.code, json.loads(raw) if raw[:1] == b"{" else None


intro, credits, silence = music("czolowka", 25), music("napisy", 25), array.array("h", bytes(2 * 20 * RATE))
starts = {"S01E01": 0, "S01E02": 12, "S01E03": 30, "S01E04": None}
# Odcinek ma 150 s, a plugin czyta ostatnie 60. W E01 napisy trwają do końca, w E02 i E03 jest po nich cisza.
ends = {"S01E01": 125, "S01E02": 110, "S01E03": 95, "S01E04": None}
for i, (name, at) in enumerate(starts.items()):
    own = music(name, 60)
    sound = own if at is None else own[:at * RATE] + intro + own[at * RATE:]
    if ends[name]: sound = sound + array.array("h", bytes(2 * (ends[name] * RATE - len(sound)))) + credits
    episode(name, sound, ("aac", "ac3", "libmp3lame", "aac")[i], (1, 0.4, 0.7, 1)[i])
for n in ("S02E01", "S02E02", "S02E03"): episode(n, music(n, 15) + silence + music(n + "b", 25), "aac")
first = episode("S03E01", music("kopia", 60), "aac")
shutil.copy(first, first.with_name("Serial Testowy S03E02.mkv"))

admin = "Bearer " + call("POST", "/api/v1/auth/login", {"username": login, "password": password})[1]["accessToken"]
device = 'MediaBrowser Client="Test", Device="TV", DeviceId="czolowki", Version="1"'
app = device + ', Token="' + call("POST", "/Users/AuthenticateByName", {"Username": login, "Pw": password}, device)[1]["AccessToken"] + '"'
library = call("POST", "/api/v1/libraries", {"name": "Seriale testowe", "type": "series"}, admin)[1]["id"]
plugin = call("POST", "/api/v1/admin/plugins/examples/czolowki", None, admin)[1]["id"]
try:
    call("POST", f"/api/v1/libraries/{library}/paths", {"path": inside}, admin)
    call("POST", f"/api/v1/libraries/{library}/scan", {}, admin)
    shows = lambda: {f"S{e['ParentIndexNumber']:02}E{e['IndexNumber']:02}": e["Id"] for e in call("GET", "/Items?recursive=true&includeItemTypes=Episode", None, app)[1]["Items"] if e["SeriesName"] == "Serial Testowy"}
    for _ in range(40):
        ids = shows()
        if len(ids) == 9: break
        time.sleep(1)
    assert len(ids) == 9, ids
    skip = lambda name, type="Intro": [(round(x["StartTicks"] / 1e7, 1), round(x["EndTicks"] / 1e7, 1)) for x in call("GET", f"/MediaSegments/{ids[name]}?includeSegmentTypes={type}", None, app)[1]["Items"]]
    page = lambda action="": call("POST", f"/api/v1/admin/plugins/{plugin}/page", {"action": action, "values": {}}, admin)[1]["html"]
    assert call("GET", f"/MediaSegments/{ids['S01E01']}")[0] == 401 and skip("S01E01") == []

    # Praca „w nocy” za 12 godzin: teraz plugin rusza tylko na życzenie, a gdy ktoś ogląda, czeka.
    hour = int(time.strftime("%H"))
    call("PUT", f"/api/v1/admin/plugins/{plugin}/settings", {"from": str((hour + 12) % 24), "to": str((hour + 13) % 24)}, admin)
    assert call("PUT", f"/api/v1/admin/plugins/{plugin}/enabled", {"enabled": True}, admin)[1]["error"] is None
    html = page()
    assert "0 z 3" in html and "Zacznę o" in html, html
    call("POST", "/Sessions/Playing", {"ItemId": ids["S01E01"], "PositionTicks": 0}, app)
    for name in ("S01E01", "S02E01", "S03E01"): html = page("teraz-" + str(int(ids[name][-16:], 16)))
    assert html.count("W kolejce") == 3 and "Czekam, bo ktoś ogląda" in html, html
    call("POST", "/Sessions/Playing/Stopped", {"ItemId": ids["S01E01"], "PositionTicks": 0}, app)
    begin = time.time()
    while "3 z 3" not in (html := page()):
        assert time.time() - begin < 420, html
        time.sleep(2)
    print(f"Sprawdzone w {time.time() - begin:.0f} s:", {n: skip(n) for n in ids})
    for name, at in starts.items():
        got = skip(name)
        if at is None: assert got == [], (name, got)
        else: assert len(got) == 1 and abs(got[0][0] - at) <= 1.5 and abs(got[0][1] - at - 25) <= 1.5, (name, at, got)
    print("Napisy końcowe:", {n: skip(n, "Outro") for n in ids})
    for name, at in ends.items():
        got = skip(name, "Outro")
        if at is None: assert got == [], (name, got)
        else: assert len(got) == 1 and abs(got[0][0] - at) <= 1.5 and abs(got[0][1] - at - 25) <= 1.5, (name, at, got)
    assert all(skip(n) == skip(n, "Outro") == [] for n in ids if n[:3] != "S01"), "cisza i kopia odcinka to nie czołówka ani napisy"
    both = call("GET", f"/MediaSegments/{ids['S01E01']}", None, app)[1]["Items"]
    assert [x["Type"] for x in both] == ["Intro", "Outro"] and both[0]["Id"] != both[1]["Id"], both
    assert "Napisy końcowe" in html and html.count("3 z 4 odcinków") == 2, html
    call("PUT", f"/api/v1/admin/plugins/{plugin}/enabled", {"enabled": False}, admin)
    assert skip("S01E02") == skip("S01E02", "Outro") == [], "wyłączony plugin niczego nie pomija"
finally:
    call("DELETE", f"/api/v1/admin/plugins/{plugin}", None, admin)
    call("DELETE", f"/api/v1/libraries/{library}", None, admin)
print("Pomijanie czołówek: OK")
