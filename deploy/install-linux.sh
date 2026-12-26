#!/usr/bin/env bash
# Installs, updates, or removes the Backup Manager systemd service. Run as root.
#   dotnet publish src/BackupManager.Host -c Release -o ./publish
#   sudo ./deploy/install-linux.sh ./publish
#   sudo ./deploy/install-linux.sh --uninstall
set -euo pipefail

SERVICE=backup-manager
INSTALL_DIR=/opt/backup-manager
DATA_DIR=/var/lib/backup-manager
USER_NAME=backupmanager
UNIT_SRC="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/backup-manager.service"
UNIT_DST="/etc/systemd/system/${SERVICE}.service"

if [[ $EUID -ne 0 ]]; then
  echo "Run as root (sudo)." >&2
  exit 1
fi

if [[ "${1:-}" == "--uninstall" ]]; then
  systemctl disable --now "$SERVICE" 2>/dev/null || true
  rm -f "$UNIT_DST"
  systemctl daemon-reload
  echo "Service removed. $INSTALL_DIR and $DATA_DIR were left in place."
  exit 0
fi

PUBLISH_DIR="${1:-}"
if [[ -z "$PUBLISH_DIR" || ! -f "$PUBLISH_DIR/BackupManager.Host" && ! -f "$PUBLISH_DIR/BackupManager.Host.dll" ]]; then
  echo "Usage: $0 <publish-dir> | --uninstall" >&2
  exit 1
fi

id -u "$USER_NAME" >/dev/null 2>&1 || useradd --system --home-dir "$DATA_DIR" --shell /usr/sbin/nologin "$USER_NAME"

mkdir -p "$INSTALL_DIR" "$DATA_DIR"
systemctl stop "$SERVICE" 2>/dev/null || true
cp -a "$PUBLISH_DIR"/. "$INSTALL_DIR"/
[[ -f "$INSTALL_DIR/BackupManager.Host" ]] && chmod +x "$INSTALL_DIR/BackupManager.Host"
chown -R root:root "$INSTALL_DIR"
chown -R "$USER_NAME":"$USER_NAME" "$DATA_DIR"
chmod 700 "$DATA_DIR"

install -m 644 "$UNIT_SRC" "$UNIT_DST"
systemctl daemon-reload
systemctl enable --now "$SERVICE"
echo "Service '$SERVICE' installed and started. Logs: journalctl -u $SERVICE -f"
