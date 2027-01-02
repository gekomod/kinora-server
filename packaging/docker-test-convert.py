#!/usr/bin/env python3
"""Przerabianie 4K na 1080p: docker-test-convert.py ADRES LOGIN HASŁO FOLDER FOLDER_NA_SERWERZE FFMPEG...
Serwer musi mieć prawo zapisu w folderze. Zakłada bibliotekę „Filmy 4K” i na końcu ją usuwa. Pliki sprząta wywołujący."""
import json, os, pathlib, subprocess, sys, time, urllib.error, urllib.request

url, login, password, folder, inside, *ffmpeg = sys.argv[1:]
folder = pathlib.Path(folder)
ffprobe = [*ffmpeg[:-1], "ffprobe".join(ffmpeg[-1].rsplit("ffmpeg", 1))]
SRT = "1\n00:00:01,000 --> 00:00:04,000\nZażółć gęślą jaźń\n\n"


def film(name, seconds=30, hdr=False, size="3840x2160"):
    path = folder / name.split(".")[0] / (name + ".mkv")
    path.parent.mkdir(parents=True)
    os.chmod(path.parent, 0o777)
    color = ["-vf", "format=yuv420p10le,setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc:range=tv", "-c:v", "libx265", "-preset", "ultrafast", "-x265-params", "log-level=none"] if hdr else ["-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p"]
    made = subprocess.run([*ffmpeg, "-hide_banner", "-loglevel", "error", "-f", "srt", "-i", "pipe:0", "-f", "lavfi", "-i", f"testsrc2=size={size}:rate=5", "-f", "lavfi", "-i", "sine=300", "-map", "1:v", "-map", "2:a", "-map", "2:a", "-map", "0:s",
        "-t", str(seconds), *color, "-g", "10", "-ar", "48000", "-ac", "2", "-c:a:0", "dca", "-strict", "-2", "-c:a:1", "aac", "-c:s", "srt", "-f", "matroska", "pipe:1"], input=SRT.encode(), capture_output=True)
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


def until(what, check, seconds=90):
    end = time.time() + seconds
    while time.time() < end:
        if (found := check()): return found
        time.sleep(0.5)
    raise AssertionError(f"Nie doczekano się: {what}; {call('GET', API, None, admin)}")


API = "/api/v1/admin/conversions"
big = film("Film Duzy (2021).2160p.HDR.x265", hdr=True)
(big.parent / "Film Duzy (2021).2160p.HDR.x265.pl.srt").write_text(SRT, encoding="utf-8")
both = film("Film Oba (2022)", 6)
broken = film("Film Zepsuty (2023).2160p", 10)
data = bytearray(broken.read_bytes())
for at in range(len(data) // 3, len(data) // 2, 5000): data[at:at + 400] = bytes(400)
broken.write_bytes(data)
film("Film Maly (2024)", 2, size="1920x1080")
long = film("Film Dlugi (2025).4K", 60)

assert call("GET", API)[0] == 401
admin = "Bearer " + call("POST", "/api/v1/auth/login", {"username": login, "password": password})[1]["accessToken"]
device = 'MediaBrowser Client="Test", Device="TV", DeviceId="przerabianie", Version="1"'
app = device + ', Token="' + call("POST", "/Users/AuthenticateByName", {"Username": login, "Pw": password}, device)[1]["AccessToken"] + '"'
library = call("POST", "/api/v1/libraries", {"name": "Filmy 4K", "type": "movies"}, admin)[1]["id"]
state = lambda: call("GET", API, None, admin)[1]
job = lambda name: next((j for j in state()["jobs"] if j["title"].startswith(name)), None)
settle = lambda name: until(name, lambda: (j := job(name)) and j["status"] in ("done", "failed") and j)
start = lambda name: call("POST", API, {"mediaId": items[name]}, admin)
entries = lambda name: [i for i in call("GET", "/Items?recursive=true&includeItemTypes=Movie&fields=Path,MediaSources", None, app)[1]["Items"] if i["Name"] == name]
try:
    call("POST", f"/api/v1/libraries/{library}/paths", {"path": inside}, admin)
    call("POST", f"/api/v1/libraries/{library}/scan", {}, admin)
    until("cztery filmy 4K", lambda: state()["total"] == 4)
    items = {i["title"].split(" (")[0]: i["file"]["id"] for i in state()["items"]}
    assert set(items) == {"Film Duzy", "Film Oba", "Film Zepsuty", "Film Dlugi"}, items
    assert state()["trash"] is False
    small = int(entries("Film Maly")[0]["Id"][16:], 16)
    assert call("POST", API, {"mediaId": small}, admin)[0] == 409

    # Bez kosza: obie wersje zostają.
    answers = [start("Film Oba"), start("Film Oba")]
    assert [code for code, _ in answers] == [200, 409], answers
    assert settle("Film Oba")["status"] == "done", job("Film Oba")
    assert both.exists() and (both.parent / "Film Oba (2022).1080p.mkv").exists()
    assert len(entries("Film Oba")) == 2

    # Z koszem: 4K znika, a nowy plik ma wszystko, co stary.
    assert call("PUT", API + "/settings", {"trash": True}, admin)[0] == 200
    old = entries("Film Duzy")[0]["Id"]
    play = {"ItemId": old, "MediaSourceId": old, "PositionTicks": 150_000_000, "IsPaused": False, "PlayMethod": "DirectPlay"}
    rest = {**play, "IsPaused": True}
    call("POST", "/Sessions/Playing", play, app); call("POST", "/Sessions/Playing/Progress", play, app)
    start("Film Duzy")
    # Gdy film leci, praca stoi; na pauzie idzie dalej, ale oryginał zostaje do końca oglądania.
    until("wstrzymanie na czas oglądania", lambda: (j := job("Film Duzy")) and j["paused"], 30)
    call("POST", "/Sessions/Playing/Progress", rest, app)
    until("czekanie na koniec oglądania", lambda: (j := job("Film Duzy")) and "skończy oglądać" in (j["note"] or ""))
    assert big.exists()
    call("POST", "/Sessions/Playing/Stopped", play, app)
    assert settle("Film Duzy")["status"] == "done", job("Film Duzy")
    new = big.parent / "Film Duzy (2021).1080p.x264.mkv"
    assert not big.exists() and sorted(p.name for p in big.parent.iterdir()) == [new.name, new.stem + ".pl.srt"], list(big.parent.iterdir())
    made = json.loads(subprocess.run([*ffprobe, "-v", "error", "-show_streams", "-of", "json", "-"], input=new.read_bytes(), capture_output=True).stdout)["streams"]
    video = made[0]
    assert (video["codec_name"], video["width"], video["height"], video["pix_fmt"], video.get("color_transfer")) == ("h264", 1920, 1080, "yuv420p", "bt709"), video
    assert [s["codec_name"] for s in made[1:]] == ["dts", "aac", "subrip"], made
    film_now, = entries("Film Duzy")
    assert film_now["Id"] != old and film_now["UserData"]["PlaybackPositionTicks"] == 150_000_000, film_now
    bin_ = next(t for t in call("GET", "/api/v1/admin/media/trash", None, admin)[1]["items"] if t["title"].startswith("Film Duzy"))
    assert call("POST", f"/api/v1/admin/media/trash/{bin_['id']}/restore", {}, admin)[0] == 200 and big.exists()

    # Uszkodzony oryginał nigdy nie trafia do kosza.
    start("Film Zepsuty"); result = settle("Film Zepsuty")
    assert broken.exists() and (result["status"] == "failed" or "4K zostało" in (result["note"] or "")), result

    # Anulowanie nie zostawia śmieci.
    start("Film Dlugi"); until("początek pracy", lambda: list(long.parent.glob(".kinora-*.part")))
    assert call("DELETE", f"{API}/{job('Film Dlugi')['id']}", None, admin)[0] == 200
    until("sprzątanie", lambda: [p.name for p in long.parent.iterdir()] == [long.name], 15)
    assert job("Film Dlugi") is None
finally:
    for j in state()["jobs"]: call("DELETE", f"{API}/{j['id']}", None, admin)
    call("PUT", API + "/settings", {"trash": False}, admin)
    call("DELETE", f"/api/v1/libraries/{library}", None, admin)
print("Przerabianie 4K działa")
