#!/usr/bin/env bash
# Installs (or upgrades) Backup Manager as a systemd service.
# Run from the extracted linux package:  sudo bash install.sh
set -euo pipefail

APP_DIR=/opt/backup-manager
APP_USER=backupmgr
SRC="$(cd "$(dirname "$0")" && pwd)"

if [ "$(id -u)" -ne 0 ]; then
  echo "Run with sudo: sudo bash install.sh" >&2
  exit 1
fi

id -u "$APP_USER" >/dev/null 2>&1 || useradd --system --home-dir "$APP_DIR" --shell /usr/sbin/nologin "$APP_USER"
systemctl stop backup-manager 2>/dev/null || true
mkdir -p "$APP_DIR/data"

# Keep the existing settings (login, paths) on upgrade.
saved=""
if [ -f "$APP_DIR/appsettings.json" ] && [ "$SRC" != "$APP_DIR" ]; then
  saved="$(mktemp)"
  cp "$APP_DIR/appsettings.json" "$saved"
fi
if [ "$SRC" != "$APP_DIR" ]; then
  cp -r "$SRC"/. "$APP_DIR"/
fi
if [ -n "$saved" ]; then
  mv "$saved" "$APP_DIR/appsettings.json"
fi

chmod +x "$APP_DIR/BackupManager"
chown -R "$APP_USER:$APP_USER" "$APP_DIR/data"
chmod 640 "$APP_DIR/appsettings.json"
chgrp "$APP_USER" "$APP_DIR/appsettings.json"

install -m 644 "$APP_DIR/backup-manager.service" /etc/systemd/system/backup-manager.service
systemctl daemon-reload
systemctl enable --now backup-manager

if ! ls "$APP_DIR"/tools/postgresql-*.tar.gz >/dev/null 2>&1 \
   && ! command -v pg_dumpall >/dev/null 2>&1 \
   && ! ls /usr/lib/postgresql/*/bin/pg_dumpall >/dev/null 2>&1 \
   && ! ls /usr/pgsql-*/bin/pg_dumpall >/dev/null 2>&1; then
  echo
  echo "WARNING: this package has no bundled PostgreSQL client and pg_dumpall is not installed:"
  echo "  Debian/Ubuntu: sudo apt install postgresql-client   (or postgresql-client-18 from apt.postgresql.org)"
  echo "  RHEL/Rocky:    sudo dnf install postgresql"
fi

echo
echo "Backup Manager is running: http://$(hostname -I 2>/dev/null | awk '{print $1}'):5080"
echo "Logs: journalctl -u backup-manager -f"
