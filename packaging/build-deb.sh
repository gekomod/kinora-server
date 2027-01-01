#!/usr/bin/env bash
# Pakiet dla Debiana i Ubuntu: build-deb.sh PLIK_SERWERA WERSJA amd64|arm64 FOLDER_WYNIKOWY
set -euo pipefail
bin="$1" version="$2" arch="$3" out="$4"
here="$(cd "$(dirname "$0")" && pwd)"
root="$(mktemp -d)"; trap 'rm -rf "$root"' EXIT
chmod 0755 "$root"
install -d -m 0755 "$root/DEBIAN" "$root/mnt/kinora"
install -D -m 0755 "$bin" "$root/opt/kinora/kinora-server"
install -D -m 0755 -t "$root/usr/lib/kinora" "$here/kinora-storage-helper" "$here/kinora-update-helper"
install -D -m 0644 "$here/kinora.service" "$root/usr/lib/systemd/system/kinora.service"
install -D -m 0440 "$here/kinora.sudoers" "$root/etc/sudoers.d/kinora-storage"
install -D -m 0644 "$here/../LICENSE" "$root/usr/share/doc/kinora-server/copyright"
install -m 0755 "$here/deb/postinst" "$here/deb/prerm" "$here/deb/postrm" "$root/DEBIAN/"
echo /etc/sudoers.d/kinora-storage > "$root/DEBIAN/conffiles"
cat > "$root/DEBIAN/control" <<EOF
Package: kinora-server
Version: $version
Architecture: $arch
Maintainer: gekomod <gekomod@users.noreply.github.com>
Section: video
Priority: optional
Homepage: https://github.com/gekomod/kinora-server
Installed-Size: $(du -sk --exclude=DEBIAN "$root" | cut -f1)
Depends: libc6 (>= 2.27), libgcc-s1, libstdc++6, libssl3t64 | libssl3 | libssl1.1, ca-certificates, passwd, systemd, sudo, cifs-utils, nfs-common, unzip, curl, file
Recommends: ffmpeg
Description: domowy serwer filmów i seriali
 Serwer dla aplikacji Kinora z panelem w przeglądarce na porcie 8787.
EOF
suffix=""; [ "$arch" = amd64 ] || suffix="-$arch"
mkdir -p "$out"
# xz: Debian 11 nie zna zstd, domyślnego w Ubuntu.
dpkg-deb --root-owner-group -Zxz --build "$root" "$out/Kinora-server-$version$suffix.deb"
