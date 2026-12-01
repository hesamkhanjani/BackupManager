#!/usr/bin/env bash
# Removes the systemd service. The app folder and its data (/opt/backup-manager/data) are kept.
set -euo pipefail
systemctl disable --now backup-manager 2>/dev/null || true
rm -f /etc/systemd/system/backup-manager.service
systemctl daemon-reload
echo "Service removed. Delete /opt/backup-manager yourself if you no longer need the backups."
