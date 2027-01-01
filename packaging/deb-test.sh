#!/usr/bin/env bash
# Instaluje pakiet na tym komputerze, więc tylko w GitHub Actions: deb-test.sh PAKIET PLIK_SERWERA WERSJA
set -euo pipefail
[ "${GITHUB_ACTIONS:-}" = true ] || { echo "Ten test zmienia system. Uruchamia go GitHub Actions."; exit 1; }
deb="$(realpath "$1")" bin="$(realpath "$2")" version="$3"
cd "$(dirname "$0")/.."
trap 'echo "BŁĄD w linii $LINENO"; sudo journalctl -u kinora --no-pager | tail -40' ERR
up(){ for _ in $(seq 30); do curl -fsS http://127.0.0.1:8787/health 2>/dev/null | grep -q "\"version\":\"$version\"" && return; sleep 1; done; echo "Serwer nie odpowiada"; return 1; }
down(){ ! curl -fsS -m 3 http://127.0.0.1:8787/health >/dev/null 2>&1; }
get(){ sudo apt-get install -y -q "$@" "$deb"; }
echo "== nowa instalacja"
sudo apt-get update -q; get; up
[ "$(systemctl show -p User --value kinora)" = kinora ]; systemctl is-enabled kinora
sudo visudo -cf /etc/sudoers.d/kinora-storage
sudo test -f /var/lib/kinora/kinora.db; [ "$(stat -c %U /var/lib/kinora)" = kinora ]
# Panel montuje udziały przez sudo bez hasła: pomocnik ma się uruchomić i odrzucić złe dane.
[ "$(sudo -u kinora sudo -n /usr/lib/kinora/kinora-storage-helper zle 2>&1 || true)" = "Nieobsługiwana operacja." ]
echo "== aktualizacja: nowy proces, a wyłączona usługa zostaje wyłączona"
pid="$(systemctl show -p MainPID --value kinora)"; get --reinstall; up
[ "$(systemctl show -p MainPID --value kinora)" != "$pid" ]
sudo systemctl disable --now kinora; get --reinstall; down; [ "$(systemctl is-enabled kinora || true)" = disabled ]
sudo systemctl enable --now kinora; up
echo "== usunięcie i powrót: dane zostają"
sudo apt-get remove -y -q kinora-server; down; sudo test -f /var/lib/kinora/kinora.db
get; up
sudo apt-get purge -y -q kinora-server; down; sudo test -f /var/lib/kinora/kinora.db
[ ! -e /etc/sudoers.d/kinora-storage ]; [ ! -e /opt/kinora ]
echo "== przejście z install-debian.sh"
./install-debian.sh "$bin"; up; [ -f /etc/systemd/system/kinora.service ]
get; up; [ ! -e /etc/systemd/system/kinora.service ]; systemctl is-enabled kinora
[ "$(systemctl show -p FragmentPath --value kinora)" = /usr/lib/systemd/system/kinora.service ]
sudo apt-get purge -y -q kinora-server
echo "== zależności w Debianie"
pids=()
for image in debian:12 debian:13; do
  docker run --rm -v "$deb:/kinora.deb:ro" -e V="$version" $image sh -ec 'apt-get update -qq; apt-get install -y -qq --no-install-recommends /kinora.deb >/dev/null
    cd /var/lib/kinora; KINORA_DATA_DIR=/var/lib/kinora setpriv --reuid=kinora --regid=kinora --clear-groups env HOME=/var/lib/kinora /opt/kinora/kinora-server >/tmp/log 2>&1 &
    for _ in $(seq 30); do sleep 1; curl -fsS http://127.0.0.1:8787/health 2>/dev/null | grep -q "\"version\":\"$V\"" && exit 0; done; cat /tmp/log; exit 1' & pids+=($!)
done
for p in "${pids[@]}"; do wait "$p"; done
echo "Pakiet działa: $version"
