#!/usr/bin/env bash
# Unprivileged node_exporter install for cachyos-server-01 (M-1003).
# Run as the 'ddv' user; no root needed (9100 is unprivileged, all files under $HOME).
# The ddv-server-00 Prometheus scrapes this at 100.108.233.103:9100.
set -euo pipefail

VERSION="${NODE_EXPORTER_VERSION:-1.9.1}"
ARCH="$(uname -m)"
case "$ARCH" in
  x86_64|amd64) pkg_arch=amd64 ;;
  aarch64|arm64) pkg_arch=arm64 ;;
  *) echo "unsupported arch: $ARCH" >&2; exit 1 ;;
esac

TARBALL="node_exporter-${VERSION}.linux-${pkg_arch}.tar.gz"
URL="https://github.com/prometheus/node_exporter/releases/download/v${VERSION}/${TARBALL}"
CACHE="${XDG_CACHE_HOME:-$HOME/.cache}/m1003-node-exporter"
BIN_DIR="${HOME}/.local/bin"
UNIT_DIR="${HOME}/.config/systemd/user"
UNIT="${UNIT_DIR}/node_exporter.service"

mkdir -p "$CACHE" "$BIN_DIR" "$UNIT_DIR"

if [ ! -x "$BIN_DIR/node_exporter" ]; then
  echo "Downloading $URL"
  curl -fsSL "$URL" -o "${CACHE}/${TARBALL}"
  tar -xzf "${CACHE}/${TARBALL}" -C "$CACHE" "node_exporter-${VERSION}.linux-${pkg_arch}/node_exporter"
  install -m 0755 "${CACHE}/node_exporter-${VERSION}.linux-${pkg_arch}/node_exporter" "$BIN_DIR/node_exporter"
fi

cat > "$UNIT" <<EOF
[Unit]
Description=Prometheus node_exporter (unprivileged, M-1003)
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
ExecStart=${BIN_DIR}/node_exporter --web.listen-address=0.0.0.0:9100 --path.procfs=/proc --path.sysfs=/sys
Restart=on-failure
RestartSec=5

[Install]
WantedBy=default.target
EOF

# Keep user services alive after SSH logout (reversible: loginctl disable-linger ddv).
loginctl enable-linger "$(whoami)" 2>/dev/null || echo "note: could not enable linger; unit may stop on logout"

systemctl --user daemon-reload
systemctl --user enable --now node_exporter.service

echo "--- installed ---"
"$BIN_DIR/node_exporter" --version 2>&1 | head -1 || true
systemctl --user --no-pager status node_exporter.service || true
echo "--- local probe ---"
curl -fsS -o /dev/null -w "local metrics HTTP %{http_code}\n" http://127.0.0.1:9100/metrics
echo "OK: listening on :9100; verify remotely with: curl http://100.108.233.103:9100/metrics"
echo "Rollback: systemctl --user disable --now node_exporter.service; rm -f $UNIT $BIN_DIR/node_exporter"
