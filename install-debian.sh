#!/usr/bin/env bash
set -euo pipefail
BIN="${1:-./kinora-server}"
if [[ ! -x "$BIN" ]]; then echo "Nie znaleziono wykonywalnego pliku: $BIN"; exit 1; fi
sudo install -d -o root -g root /opt/kinora
if ! id kinora >/dev/null 2>&1; then
  sudo useradd --system --home /var/lib/kinora --shell /usr/sbin/nologin kinora
fi
sudo install -d -o kinora -g kinora /var/lib/kinora
sudo apt-get update
sudo apt-get install -y sudo cifs-utils nfs-common unzip curl file
sudo install -d -o root -g root -m 0755 /usr/lib/kinora /mnt/kinora
sudo install -o root -g root -m 0755 packaging/kinora-storage-helper /usr/lib/kinora/kinora-storage-helper
sudo install -o root -g root -m 0755 packaging/kinora-update-helper /usr/lib/kinora/kinora-update-helper
printf 'kinora ALL=(root) NOPASSWD: /usr/lib/kinora/kinora-storage-helper *, /usr/lib/kinora/kinora-update-helper *\n' | sudo tee /etc/sudoers.d/kinora-storage >/dev/null
sudo chmod 0440 /etc/sudoers.d/kinora-storage
sudo visudo -cf /etc/sudoers.d/kinora-storage
sudo install -m 0755 "$BIN" /opt/kinora/kinora-server
sudo install -m 0644 packaging/kinora.service /etc/systemd/system/kinora.service
sudo systemctl daemon-reload
sudo systemctl enable kinora
sudo systemctl restart kinora
echo "KINORA działa pod adresem http://IP_SERWERA:8787"
