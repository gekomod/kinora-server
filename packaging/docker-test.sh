#!/usr/bin/env bash
# Sprawdza gotowy obraz: docker-test.sh OBRAZ WERSJA
set -euo pipefail
image="$1"; version="$2"; name=kinora-smoke; url=http://127.0.0.1:18787
trap 'docker logs $name 2>&1 | tail -30; docker rm -fv $name >/dev/null; docker volume rm kinora-smoke >/dev/null 2>&1 || true' EXIT
media="$(mktemp -d)"; chmod 755 "$media"; mkdir "$media/Film Testowy (2020)"
docker run -d --init --name $name -p 127.0.0.1:18787:8787 -v "$media:/media/filmy:ro" "$image" >/dev/null
docker run --rm --entrypoint ffmpeg "$image" -nostdin -loglevel error -f lavfi -i testsrc2=size=320x180:rate=24 -t 30 \
  -c:v libx264 -preset ultrafast -pix_fmt yuv420p -movflags frag_keyframe+empty_moov -f mp4 - > "$media/Film Testowy (2020)/Film Testowy (2020).mp4"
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
docker run -d --init --name $name -p 127.0.0.1:18787:8787 -v kinora-smoke:/var/lib/kinora -v "$media:/media/filmy:ro" -e KINORA_BOOTSTRAP_KEY=smoke-test-key "$image" >/dev/null
wait_up
json(){ python3 -c "import json,sys;print(json.load(sys.stdin)$1)"; }
post(){ curl -sS -X POST -H 'Content-Type: application/json' -H "Authorization: Bearer ${token:-}" -d "$2" "$url$1"; }
token="$(post /api/v1/auth/bootstrap '{"bootstrapKey":"smoke-test-key","username":"tester","password":"smoke-test-password","displayName":"Tester"}' | json "['accessToken']")"
id="$(post /api/v1/libraries '{"name":"Filmy","type":"movies"}' | json "['id']")"
post "/api/v1/libraries/$id/paths" '{"path":"/media/filmy"}'; echo
post "/api/v1/libraries/$id/scan" '{}'; echo
count=0; for _ in $(seq 20); do count="$(curl -fsS $url/api/v1/server/status | json "['mediaItems']")"; [ "$count" = 1 ] && break; sleep 1; done
[ "$count" = 1 ] || { echo "Skan nie znalazł filmu"; exit 1; }
# Kodeki: plik MP4 z H.264 ma zagrać wszędzie, a FFmpeg z obrazu ma mieć popularne dekodery.
codecs(){ curl -fsS -H "Authorization: Bearer $token" "$url/api/v1/admin/codecs$1"; }
[ "$(curl -s -o /dev/null -w '%{http_code}' $url/api/v1/admin/codecs)" = 401 ]
for _ in $(seq 40); do [ "$(codecs '' | json "['read']")" = 1 ] && break; sleep 1; done
codecs '' | python3 -c "import json,sys; d=json.load(sys.stdin); assert d['read']==1 and d['video'][0]=={'name':'H.264','files':1,'server':True}, d; assert all(x['ok']==1 for x in d['devices']), d"
codecs /server | python3 -c "import json,sys; d=json.load(sys.stdin); m={'h264','hevc','av1','vp9','mpeg4','vc1','dts','truehd','eac3','opus'}-set(d['video']+d['audio']); assert not m, m; print('FFmpeg', d['version'])"
code="$(curl -s -o /dev/null -w '%{http_code}' -X POST -H "Authorization: Bearer $token" $url/api/v1/admin/server/shutdown)"; [ "$code" = 409 ] || { echo "Wyłączanie: $code"; exit 1; }
# Restart z panelu podmienia proces, dane zostają.
code="$(curl -s -o /dev/null -w '%{http_code}' -X POST -H "Authorization: Bearer $token" $url/api/v1/admin/server/restart)"; [ "$code" = 202 ] || { echo "Restart: $code"; exit 1; }
sleep 3; wait_up
[ "$(curl -fsS $url/api/v1/server/status | json "['mediaItems']")" = 1 ]
[ "$(docker inspect -f '{{.RestartCount}} {{.State.Running}}' $name)" = "0 true" ]
echo "Obraz działa: $version"
