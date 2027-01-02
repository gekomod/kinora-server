#!/usr/bin/env bash
# Sprawdza gotowy obraz: docker-test.sh OBRAZ WERSJA
set -euo pipefail
image="$1"; version="$2"; name=kinora-smoke; url=http://127.0.0.1:18787
trap 'docker logs $name 2>&1 | tail -30; docker rm -fv $name >/dev/null; docker volume rm kinora-smoke >/dev/null 2>&1 || true' EXIT
media="$(mktemp -d)"; chmod 755 "$media"; mkdir "$media/Film Testowy (2020)"; mkdir -m 755 "$media.seriale"
mkdir -m 777 "$media.4k"; chmod 777 "$media.4k"
docker run -d --init --name $name -p 127.0.0.1:18787:8787 -v "$media:/media/filmy:ro" "$image" >/dev/null
docker run --rm --entrypoint ffmpeg "$image" -nostdin -loglevel error -f lavfi -i testsrc2=size=320x180:rate=24 -t 30 \
  -c:v libx264 -preset ultrafast -pix_fmt yuv420p -movflags frag_keyframe+empty_moov -f mp4 - > "$media/Film Testowy (2020)/Film Testowy (2020).mp4"
# Trudny film: HEVC 10 bitów z HDR, dźwięk DTS i napisy w środku.
mkdir "$media/Film Trudny (2021)"; printf '1\n00:00:01,000 --> 00:00:04,000\nZażółć gęślą jaźń\n\n2\n00:00:20,000 --> 00:00:22,000\nDrugi fragment\n\n' > "$media/n.srt"; chmod 644 "$media/n.srt"
docker run --rm -v "$media:/m:ro" --entrypoint ffmpeg "$image" -nostdin -loglevel error -f lavfi -i testsrc2=size=640x360:rate=24 -f lavfi -i sine=300 -i /m/n.srt -t 30 -map 0 -map 1 -map 2 \
  -vf format=yuv420p10le,setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc:range=tv -c:v libx265 -preset ultrafast -x265-params log-level=none:keyint=48:open-gop=0 -pix_fmt yuv420p10le -color_primaries bt2020 -color_trc smpte2084 -colorspace bt2020nc -c:a dca -strict -2 -ar 48000 -ac 2 -c:s srt -f matroska - > "$media/Film Trudny (2021)/Film Trudny (2021).mkv"
rm "$media/n.srt"
wait_up(){ for _ in $(seq 30); do curl -fsS -m2 $url/health 2>/dev/null && { echo; return; }; sleep 1; done; echo "Serwer nie wstał"; exit 1; }
wait_up
curl -fsS $url/health | grep -q "\"version\":\"$version\""
curl -fsS $url/api/v1/server/status | grep -q '"container":true'
curl -fsS $url/System/Info/Public | grep -q '"ProductName"'
curl -fsS $url/ | grep -qi '<title>'
test "$(docker exec $name id -u)" = 1000
docker exec $name ffprobe -version | head -1
docker exec $name test -s /var/lib/kinora/kinora.db

# Konto, biblioteka i skanowanie prawdziwego pliku z folderu tylko do odczytu.
docker rm -f $name >/dev/null
docker volume create kinora-smoke >/dev/null
docker run -d --init --name $name -p 127.0.0.1:18787:8787 -v kinora-smoke:/var/lib/kinora -v "$media:/media/filmy:ro" -v "$media.seriale:/media/seriale:ro" -v "$media.4k:/media/4k" --tmpfs /kopie:uid=1000,gid=1000 --add-host tmdb.test:host-gateway -e KINORA_TMDB_URL=http://tmdb.test:18799 -e KINORA_BOOTSTRAP_KEY=smoke-test-key "$image" >/dev/null
wait_up
json(){ python3 -c "import json,sys;print(json.load(sys.stdin)$1)"; }
post(){ curl -sS -X POST -H 'Content-Type: application/json' -H "Authorization: Bearer ${token:-}" -d "$2" "$url$1"; }
token="$(post /api/v1/auth/bootstrap '{"bootstrapKey":"smoke-test-key","username":"tester","password":"smoke-test-password","displayName":"Tester"}' | json "['accessToken']")"
id="$(post /api/v1/libraries '{"name":"Filmy","type":"movies"}' | json "['id']")"
post "/api/v1/libraries/$id/paths" '{"path":"/media/filmy"}'; echo
post "/api/v1/libraries/$id/scan" '{}'; echo
count=0; for _ in $(seq 20); do count="$(curl -fsS $url/api/v1/server/status | json "['mediaItems']")"; [ "$count" = 2 ] && break; sleep 1; done
[ "$count" = 2 ] || { echo "Skan nie znalazł filmu"; exit 1; }
# Kodeki: plik MP4 z H.264 ma zagrać wszędzie, a FFmpeg z obrazu ma mieć popularne dekodery.
codecs(){ curl -fsS -H "Authorization: Bearer $token" "$url/api/v1/admin/codecs$1"; }
[ "$(curl -s -o /dev/null -w '%{http_code}' $url/api/v1/admin/codecs)" = 401 ]
for _ in $(seq 40); do [ "$(codecs '' | json "['read']")" = 2 ] && break; sleep 1; done
codecs '' | python3 -c "import json,sys; d=json.load(sys.stdin); assert d['read']==2 and {'name':'H.264','files':1,'server':True} in d['video'], d; tv=d['devices'][0]; assert tv['ok']==1 and tv['server']==1, d"
codecs /server | python3 -c "import json,sys; d=json.load(sys.stdin); m={'h264','hevc','av1','vp9','mpeg4','vc1','dts','truehd','eac3','opus'}-set(d['video']+d['audio']); assert not m, m; print('FFmpeg', d['version'])"
python3 "$(dirname "$0")/docker-test-media.py" $url $name
python3 "$(dirname "$0")/docker-test-ranks.py" $url tester smoke-test-password
python3 "$(dirname "$0")/docker-test-sessions.py" $url tester smoke-test-password
# Nowy film trafia do biblioteki bez klikania, a usunięty z niej znika. Pusty folder (odłączony dysk) niczego nie kasuje.
items(){ curl -fsS $url/api/v1/server/status | json "['mediaItems']"; }
until_items(){ for _ in $(seq 80); do [ "$(items)" = "$1" ] && return; sleep 1; done; echo "Automatyczne sprawdzanie: jest $(items), miało być $1"; exit 1; }
mkdir "$media/Film Nowy (2022)"; cp "$media/Film Testowy (2020)/Film Testowy (2020).mp4" "$media/Film Nowy (2022)/Film Nowy (2022).mp4"
post /api/v1/admin/library-watch '{"seconds":10}'; echo; until_items 3
rm -r "$media/Film Nowy (2022)"; post /api/v1/admin/library-watch '{"seconds":10}'; echo; until_items 2
python3 "$(dirname "$0")/docker-test-requests.py" $url tester smoke-test-password 18799 "$media"
python3 "$(dirname "$0")/docker-test-radarr.py" $url tester smoke-test-password 18799 18798 tmdb.test
python3 "$(dirname "$0")/docker-test-sonarr.py" $url tester smoke-test-password 18799 18798 tmdb.test
python3 "$(dirname "$0")/docker-test-episodes.py" $url tester smoke-test-password 18799 18798 tmdb.test "$media.seriale" /media/seriale
rm -r "$media/Film Proszony (2023)"; post /api/v1/admin/library-watch '{"seconds":10}'; echo; until_items 2
mkdir "$media.schowek"; mv "$media"/* "$media.schowek/"; post /api/v1/admin/library-watch '{"seconds":10}' >/dev/null; post "/api/v1/libraries/$id/scan" '{}' >/dev/null; sleep 25
[ "$(items)" = 2 ] || { echo "Odłączony dysk skasował bibliotekę"; exit 1; }
mv "$media.schowek"/* "$media/"; rmdir "$media.schowek"
# Folder „:ro”: usunięcie z dysku ma się nie udać i niczego nie zmienić.
film="$(curl -fsS -H "Authorization: Bearer $token" "$url/api/v1/media" | json "['items'][0]['id']")"
remove(){ curl -s -o /dev/null -w '%{http_code}' -X DELETE -H "Authorization: Bearer ${2-$token}" "$url/api/v1/admin/media/$film?disk=true"; }
[ "$(remove x '')" = 401 ]; [ "$(remove x)" = 409 ]; [ "$(items)" = 2 ]
# Dostęp do bibliotek: ograniczone konto nie widzi filmów, a stare API jest dla niego zamknięte. Kosz jest tylko dla administratora.
[ "$(curl -s -o /dev/null -w '%{http_code}' $url/api/v1/media)" = 401 ]
kid="$(post /api/v1/admin/users '{"username":"dziecko","displayName":"Dziecko","password":"haslo-dziecka-123"}' >/dev/null; curl -fsS -H "Authorization: Bearer $token" $url/api/v1/admin/users | python3 -c "import json,sys;print(next(u['id'] for u in json.load(sys.stdin)['users'] if u['username']=='dziecko'))")"
kt="$(curl -fsS -X POST -H 'Content-Type: application/json' -H 'Authorization: MediaBrowser Client="Kinora", Device="TV", DeviceId="2", Version="1"' -d '{"Username":"dziecko","Pw":"haslo-dziecka-123"}' $url/Users/AuthenticateByName | json "['AccessToken']")"
seen(){ curl -fsS -H "X-Emby-Token: $kt" "$url/Items?recursive=true&includeItemTypes=Movie" | json "['TotalRecordCount']"; }
[ "$(seen)" = 2 ]
curl -fsS -X PUT -H 'Content-Type: application/json' -H "Authorization: Bearer $token" -d '{"all":false,"libraries":[]}' "$url/api/v1/admin/users/$kid/libraries"; echo
[ "$(seen)" = 0 ]
[ "$(curl -s -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $kt" $url/api/v1/media)" = 403 ]
[ "$(curl -s -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $kt" $url/api/v1/admin/media/trash)" = 401 ]
curl -fsS -H "Authorization: Bearer $token" $url/api/v1/admin/media/trash | grep -q '"days":7'
# Zwykłe konto samo wpuszcza swoje urządzenie po wpisaniu kodu z ekranu.
dev(){ curl -sS -X POST -H 'Content-Type: application/json' -H 'Authorization: MediaBrowser Client="Kinora", Device="Switch", DeviceId="3", Version="1"' -d "$2" "$url$1"; }
own="$(dev /QuickConnect/Initiate '{}')"
curl -fsS -X POST -H 'Content-Type: application/json' -H "Authorization: Bearer $kt" -d "{\"code\":\"$(echo "$own" | json "['Code']")\"}" $url/api/v1/me/quick-connect/approve; echo
[ "$(dev /Users/AuthenticateWithQuickConnect "{\"Secret\":\"$(echo "$own" | json "['Secret']")\"}" | json "['User']['Name']")" = Dziecko ]
# Logowanie kodem: urządzenie dostaje dostęp dopiero po zgodzie w panelu.
tv(){ curl -sS -X POST -H 'Content-Type: application/json' -H 'Authorization: MediaBrowser Client="Kinora", Device="TV", DeviceId="1", Version="1"' -d "$2" "$url$1"; }
quick="$(tv /QuickConnect/Initiate '{}')"; secret="$(echo "$quick" | json "['Secret']")"; me="$(curl -fsS -H "Authorization: Bearer $token" $url/api/v1/admin/users | json "['users'][0]['id']")"
[ -z "$(tv /Users/AuthenticateWithQuickConnect "{\"Secret\":\"$secret\"}")" ]
post /api/v1/admin/quick-connect/approve "{\"code\":\"$(echo "$quick" | json "['Code']")\",\"userId\":$me}"; echo
tv /Users/AuthenticateWithQuickConnect "{\"Secret\":\"$secret\"}" | json "['AccessToken']" >/dev/null
# Prawdziwy adres zza pośrednika: nagłówek liczy się dopiero, gdy administrator zaufa temu, kto go wysłał.
who(){ curl -s -o /dev/null -X POST -H 'Content-Type: application/json' -H "X-Forwarded-For: $1" -d "{\"username\":\"$2\",\"password\":\"zle\"}" $url/api/v1/auth/login; curl -fsS -H "Authorization: Bearer $token" "$url/api/v1/admin/events?category=auth" | grep -oE "Użytkownik: $2; adres: [0-9a-f.:]+" | sed 's/.*adres: //'; }
proxies(){ curl -sS -X PUT -H "Authorization: Bearer $token" -H 'Content-Type: application/json' -d "{\"addresses\":[$1]}" $url/api/v1/settings/proxies; }
[ "$(curl -s -o /dev/null -w '%{http_code}' $url/api/v1/settings/proxies)" = 401 ]
peer="$(who 203.0.113.7 obcy1)"; echo "Pośrednik: $peer"; [ -n "$peer" ] && [ "$peer" != 203.0.113.7 ]
curl -fsS -H "Authorization: Bearer $token" $url/api/v1/settings/proxies | grep -q "\"address\":\"$peer\""
proxies '"router"' | grep -q '"error"'; proxies '"0.0.0.0/0"' | grep -q '"error"'
proxies "\"$peer\"" | grep -q '"trusted":true'
[ "$(who 203.0.113.7 obcy2)" = 203.0.113.7 ]
[ "$(who '1.2.3.4, 203.0.113.8' obcy3)" = 203.0.113.8 ] || { echo "Uwierzył w adres dopisany przez obcego"; exit 1; }
[ "$(who 'bzdura' obcy4)" = "$peer" ]; [ "$(who '2001:db8::5' obcy5)" = 2001:db8::5 ]
# Pluginy: serwer w kontenerze sam buduje DLL, a plugin działa dopiero po włączeniu i przeżywa restart.
plugins=$url/api/v1/admin/plugins; as(){ curl -sS -H "Authorization: Bearer $token" "$@"; }
[ "$(curl -s -o /dev/null -w '%{http_code}' $plugins)" = 401 ]
echo '[Plugin("Testowy", "1.0")] public class T : KinoraPlugin { public override Task StartAsync(CancellationToken stop) => Kinora.LogAsync("Plugin testowy ruszył"); }' > "$media.cs"
as -X POST --data-binary "@$media.cs" "$plugins/upload?name=T.cs" | grep -q '"id":"testowy"'
for p in discord:powiadomienia-discord telegram:powiadomienia-telegram tydzien:podsumowanie-tygodnia odcinki:brakujace-odcinki obejrzec:co-obejrzec; do as -X POST "$plugins/examples/${p%%:*}" | grep -q "\"id\":\"${p#*:}\""; done
# Próg większy niż każdy dysk: ostrzeżenie ma przyjść od razu i objąć folder z filmami.
disk="$(as -X POST "$plugins/examples/miejsce" | json "['id']")"
as -X PUT -H 'Content-Type: application/json' -d '{"limit":"99999999"}' "$plugins/$disk/settings" >/dev/null
as -X PUT -H 'Content-Type: application/json' -d '{"enabled":true}' "$plugins/$disk/enabled" | grep -q '"error":null'
as "$url/api/v1/admin/events?category=plugins" | grep 'miejsce na dysku' | grep -q '/media/filmy'
as -X PUT -H 'Content-Type: application/json' -d '{"enabled":true}' "$plugins/testowy/enabled" | grep -q '"error":null'
as "$url/api/v1/admin/events?category=plugins" | grep -q 'Plugin testowy'
docker exec $name test -s /var/lib/kinora/plugins/testowy/bin/plugin.dll
code="$(curl -s -o /dev/null -w '%{http_code}' -X POST -H "Authorization: Bearer $token" $url/api/v1/admin/server/shutdown)"; [ "$code" = 409 ] || { echo "Wyłączanie: $code"; exit 1; }
# Restart z panelu podmienia proces, dane zostają.
code="$(curl -s -o /dev/null -w '%{http_code}' -X POST -H "Authorization: Bearer $token" $url/api/v1/admin/server/restart)"; [ "$code" = 202 ] || { echo "Restart: $code"; exit 1; }
sleep 3; wait_up
[ "$(curl -fsS $url/api/v1/server/status | json "['mediaItems']")" = 2 ]
[ "$(docker inspect -f '{{.RestartCount}} {{.State.Running}}' $name)" = "0 true" ]
for _ in $(seq 20); do as $plugins | python3 -c "import json,sys;sys.exit(not any(p['id']=='testowy' and p['running'] for p in json.load(sys.stdin)['items']))" && break; sleep 1; done
as $plugins | python3 -c "import json,sys;assert any(p['id']=='testowy' and p['running'] for p in json.load(sys.stdin)['items'])"
# Dwa filmy MPEG-4: AVI z przestawionymi klatkami bez czasów oraz ten sam obraz z poprawnymi czasami.
for f in Nierowny:1998:avi Rowny:1999:matroska; do IFS=: read -r n y format <<< "$f"
  mkdir "$media/.nowy"; docker exec $name sh -c "ffmpeg -nostdin -loglevel error -f lavfi -i testsrc2=size=640x360:rate=24 -t 30 -c:v mpeg4 -bf 2 -f $format /tmp/$n && cat /tmp/$n && rm /tmp/$n" > "$media/.nowy/Film $n ($y).${format/matroska/mkv}"
  mv "$media/.nowy" "$media/Film $n ($y)"; done
post "/api/v1/libraries/$id/scan" '{}'; echo
python3 "$(dirname "$0")/docker-test-media.py" $url $name mpeg4
# Czołówki: plugin znajduje powtarzającą się muzykę w odcinkach z różnym dźwiękiem.
python3 "$(dirname "$0")/docker-test-intros.py" $url tester smoke-test-password "$media.seriale" /media/seriale docker exec -i $name ffmpeg
# Przerabianie 4K na 1080p w folderze z prawem zapisu.
python3 "$(dirname "$0")/docker-test-convert.py" $url tester smoke-test-password "$media.4k" /media/4k docker exec -i $name ffmpeg
# Drugi folder: dysk bazy, wnętrze kontenera i folder „:ro” mają być odrzucone. Ten test jest ostatni, bo blokuje logowanie.
docker exec $name mkdir -p /var/lib/kinora/kopie /tmp/kopie
python3 "$(dirname "$0")/docker-test-guard.py" $url tester smoke-test-password /kopie /var/lib/kinora/kopie /tmp/kopie /media/filmy
docker exec $name sh -c 'ls -l /kopie; test "$(ls /kopie/kinora-manual-*.db | wc -l)" = 2; ! ls /kopie/*.part 2>/dev/null'
echo "Obraz działa: $version"
