"""Sprawdza odtwarzanie w uruchomionym kontenerze tak, jak robią to aplikacje: docker-test-media.py ADRES KONTENER"""
import json, subprocess, sys, time, urllib.error, urllib.request

base, container = sys.argv[1:3]
token = None

def call(method, path, body=None, bearer=None):
    auth = f"Bearer {bearer}" if bearer else 'MediaBrowser Client="Kinora", Device="Test TV", DeviceId="test", Version="1"' + (f', Token="{token}"' if token else "")
    request = urllib.request.Request(base + path, method=method, data=None if body is None else json.dumps(body).encode(), headers={"Content-Type": "application/json", "Authorization": auth})
    with urllib.request.urlopen(request, timeout=60) as r:
        return r.read()

def streams(data):
    out = subprocess.run(["docker", "exec", "-i", container, "ffprobe", "-v", "error", "-count_packets", "-show_streams", "-of", "json", "-"], input=data, capture_output=True).stdout
    return {s["codec_type"]: s for s in json.loads(out)["streams"]}

def stream(item, codecs, segment, audio="aac,ac3", width=None):
    profile = {"Type": "Video", "Container": "ts", "Protocol": "hls", "VideoCodec": codecs, "AudioCodec": audio, "MaxAudioChannels": "6"}
    if width: profile["Conditions"] = [{"Condition": "LessThanEqual", "Property": "Width", "Value": str(width)}]
    answer = json.loads(call("POST", f"/Items/{item}/PlaybackInfo", {"EnableDirectPlay": False, "EnableTranscoding": True, "DeviceProfile": {"TranscodingProfiles": [profile]}}))
    url = answer["MediaSources"][0]["TranscodingUrl"]
    names = [l for l in call("GET", url).decode().split("\n") if ".ts" in l]
    assert len(names) == 8, names
    result = [streams(call("GET", url.replace(url.split("/")[-1], names[n]))) for n in (segment, segment + 1)]
    call("DELETE", "/Videos/ActiveEncodings?playSessionId=" + answer["PlaySessionId"])
    return result

token = json.loads(call("POST", "/Users/AuthenticateByName", {"Username": "tester", "Pw": "smoke-test-password"}))["AccessToken"]
if len(sys.argv) > 3: # stare filmy MPEG-4: serwer rozpoznaje nierówny zapis klatek i wyrównuje go
    for _ in range(60):
        found = {i["Name"]: i["Id"] for i in json.loads(call("GET", "/Items?recursive=true&includeItemTypes=Movie"))["Items"]}
        if {"Film Nierowny", "Film Rowny"} <= set(found): break
        time.sleep(1)
    marks = {}
    for name in ("Film Nierowny", "Film Rowny", "Film Testowy"):
        video = next(s for s in json.loads(call("GET", "/Items/" + found[name]))["MediaSources"][0]["MediaStreams"] if s["Type"] == "Video")
        marks[name] = (video["Codec"], video.get("UnevenFrames", False))
    assert marks == {"Film Nierowny": ("mpeg4", True), "Film Rowny": ("mpeg4", False), "Film Testowy": ("h264", False)}, marks
    first, _ = stream(found["Film Nierowny"], "h264", 1)
    assert first["video"]["codec_name"] == "h264" and abs(int(first["video"]["nb_read_packets"]) - 96) <= 2, first
    print("Nierówne filmy MPEG-4 rozpoznane")
    sys.exit()
films = {i["Name"]: i["Id"] for i in json.loads(call("GET", "/Items?recursive=true&includeItemTypes=Movie"))["Items"]}
film = films["Film Trudny"]

# Sam dźwięk (DTS): obraz HEVC bez zmian.
first, second = stream(film, "h264,hevc", 0)
assert first["video"]["codec_name"] == "hevc" and first["audio"]["codec_name"] in ("ac3", "aac"), first
# Cały film w H.264, HDR na SDR, od początku i po przewinięciu.
for number in (0, 5):
    first, second = stream(film, "h264", number)
    video = first["video"]
    assert video["codec_name"] == "h264" and video["pix_fmt"] == "yuv420p" and video.get("color_transfer") == "bt709", video
    for offset, part in enumerate((first, second)):
        start = float(part["video"]["start_time"]) - 1.4
        assert abs(start - (number + offset) * 4) < 0.3 and abs(int(part["video"]["nb_read_packets"]) - 96) <= 2, (number, offset, part["video"])
# Mniejszy obraz i dźwięk stereo dla Switcha.
first, _ = stream(film, "h264", 0, "aac", 320)
assert first["video"]["width"] == 320 and first["audio"]["codec_name"] == "aac", first
# Napisy zaszyte w pliku.
source = json.loads(call("GET", f"/Items/{film}"))["MediaSources"][0]
index = next(s["Index"] for s in source["MediaStreams"] if s["Type"] == "Subtitle")
# Najpierw po kawałku: tylko tekst z tego miejsca, z czasem całego filmu i bez czytania reszty pliku.
part = lambda start: call("GET", f"/Videos/{film}/{film}/Subtitles/{index}/0/Stream.vtt?from={start}&length=10").decode()
begin, later, empty = part(0), part(15), part(600)
assert begin.startswith("WEBVTT\n\nNOTE part\n\n") and "00:00:01.000 --> 00:00:04.000\nZażółć gęślą jaźń" in begin and "Drugi" not in begin, begin
assert later.startswith("WEBVTT\n\nNOTE part\n\n") and "00:00:20.000 --> 00:00:22.000\nDrugi fragment" in later and "Zażółć" not in later, later
assert "-->" not in empty, empty
assert not subprocess.run(["docker", "exec", container, "sh", "-c", "ls /var/lib/kinora/cache/subtitles"], capture_output=True).stdout, "zostały pliki po napisach"
assert "Zażółć gęślą jaźń" in call("GET", f"/Videos/{film}/{film}/Subtitles/{index}/0/Stream.vtt").decode()
# Miniatury na pasku przewijania.
bearer = json.loads(call("POST", "/api/v1/auth/login", {"username": "tester", "password": "smoke-test-password"}))["accessToken"]
number = int(film[16:], 16)
call("POST", f"/api/v1/admin/media/{number}/trickplay/generate", {}, bearer)
for _ in range(40):
    status = json.loads(call("GET", f"/api/v1/media/{number}/trickplay/status", None, bearer))
    if status["status"] in ("ready", "failed"): break
    time.sleep(1)
assert status["status"] == "ready", status
assert not subprocess.run(["docker", "exec", container, "sh", "-c", "ls /var/lib/kinora/cache/transcode 2>/dev/null"], capture_output=True).stdout, "zostały pliki po przetwarzaniu"
print("Odtwarzanie w kontenerze działa")
