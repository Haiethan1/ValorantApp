#!/usr/bin/env bash
set -euo pipefail

export MSYS_NO_PATHCONV=1

if [[ $# -lt 2 || -z "${1:-}" || -z "${2:-}" ]]; then
  echo "Usage: $0 <nas-data-dir> <nas-backup-dir>" >&2
  exit 1
fi

if [[ ! -d "$1" ]]; then
  echo "Data directory not found: $1" >&2
  exit 1
fi
if [[ ! -d "$2" ]]; then
  echo "Backup directory not found: $2" >&2
  exit 1
fi

# Resolve to absolute paths; Docker treats a relative volume source as a named volume.
DATA_DIR="$(cd "$1" && pwd)"
BACKUP_DIR="$(cd "$2" && pwd)"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# Backups bind-mount (/var/lib/shamebot/backups) is used by the backup CronJob (PR #268).
k3d cluster create shamebot \
  --config "$SCRIPT_DIR/cluster.yaml" \
  --port "0.0.0.0:3003:30300@loadbalancer" \
  --volume "$DATA_DIR:/var/lib/shamebot/data@server:0" \
  --volume "$BACKUP_DIR:/var/lib/shamebot/backups@server:0"

bash "$SCRIPT_DIR/pin-ips.sh" shamebot
