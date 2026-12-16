#!/usr/bin/env bash
set -euo pipefail

export MSYS_NO_PATHCONV=1

if [[ $# -lt 2 || -z "${1:-}" || -z "${2:-}" ]]; then
  echo "Usage: $0 <nas-data-dir> <nas-backup-dir>" >&2
  exit 1
fi

DATA_DIR="$1"
BACKUP_DIR="$2"

if [[ ! -d "$DATA_DIR" ]]; then
  echo "Data directory not found: $DATA_DIR" >&2
  exit 1
fi
if [[ ! -d "$BACKUP_DIR" ]]; then
  echo "Backup directory not found: $BACKUP_DIR" >&2
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

k3d cluster create shamebot \
  --config "$SCRIPT_DIR/cluster.yaml" \
  --volume "$DATA_DIR:/var/lib/shamebot/data@server:0" \
  --volume "$BACKUP_DIR:/var/lib/shamebot/backups@server:0"
