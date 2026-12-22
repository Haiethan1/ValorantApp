#!/usr/bin/env bash
set -euo pipefail

# Prevent Git Bash on Windows from rewriting container paths.
export MSYS_NO_PATHCONV=1

CLUSTER_NAME="${1:-shamebot-restart}"
API_PORT="${2:-16445}"

if [[ "$CLUSTER_NAME" == "shamebot" || "$CLUSTER_NAME" == "shamebot-dev" ]]; then
  echo "Refusing to run against protected cluster name: $CLUSTER_NAME" >&2
  exit 1
fi

for cmd in k3d docker; do
  if ! command -v "$cmd" >/dev/null 2>&1; then
    echo "Missing required tool on PATH: $cmd" >&2
    exit 1
  fi
done

if k3d cluster list --no-headers 2>/dev/null | awk '{print $1}' | grep -Fxq "$CLUSTER_NAME"; then
  echo "Cluster '$CLUSTER_NAME' already exists; refusing to touch it." >&2
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
NET="k3d-${CLUSTER_NAME}"
SERVER="k3d-${CLUSTER_NAME}-server-0"
LB="k3d-${CLUSTER_NAME}-serverlb"

cleanup() {
  k3d cluster delete "$CLUSTER_NAME" >/dev/null 2>&1 || true
}
trap cleanup EXIT

get_ip() {
  docker inspect -f "{{with index .NetworkSettings.Networks \"${NET}\"}}{{.IPAddress}}{{end}}" "$1" 2>/dev/null || true
}

get_state() {
  docker inspect -f '{{.State.Status}}' "$1" 2>/dev/null || true
}

wait_node_ready() {
  local server_state
  local i
  for i in $(seq 1 30); do
    server_state="$(get_state "$SERVER")"
    if [[ "$server_state" == "restarting" ]]; then
      echo "Server container '$SERVER' is restarting (attempt $i)." >&2
      return 1
    fi
    if docker exec "$SERVER" kubectl get node "$SERVER" \
      -o jsonpath='{range .status.conditions[?(@.type=="Ready")]}{.status}{end}' 2>/dev/null | grep -qx 'True'; then
      return 0
    fi
    sleep 2
  done
  echo "Timed out waiting for node '$SERVER' to become Ready." >&2
  return 1
}

echo "Creating throwaway cluster '$CLUSTER_NAME' on 127.0.0.1:${API_PORT}..."
k3d cluster create "$CLUSTER_NAME" \
  --config "$SCRIPT_DIR/cluster.yaml" \
  --api-port "127.0.0.1:${API_PORT}" \
  --kubeconfig-update-default=false \
  --kubeconfig-switch-context=false

wait_node_ready

ORIG_SERVER_IP="$(get_ip "$SERVER")"
ORIG_LB_IP="$(get_ip "$LB")"
if [[ -z "$ORIG_SERVER_IP" || -z "$ORIG_LB_IP" ]]; then
  echo "Failed to read initial container IPs (server='$ORIG_SERVER_IP', lb='$ORIG_LB_IP')." >&2
  exit 1
fi
echo "Initial IPs: server=$ORIG_SERVER_IP, lb=$ORIG_LB_IP"

bash "$SCRIPT_DIR/pin-ips.sh" "$CLUSTER_NAME"

for round in 1 2; do
  echo "=== Restart round $round: stopping both, starting serverlb first ==="
  docker stop "$SERVER" "$LB" >/dev/null
  docker start "$LB" >/dev/null
  sleep 2
  docker start "$SERVER" >/dev/null

  NEW_SERVER_IP="$(get_ip "$SERVER")"
  NEW_LB_IP="$(get_ip "$LB")"
  echo "Round $round IPs: server=$NEW_SERVER_IP, lb=$NEW_LB_IP"

  if [[ "$NEW_SERVER_IP" != "$ORIG_SERVER_IP" || "$NEW_LB_IP" != "$ORIG_LB_IP" ]]; then
    echo "FAIL (round $round): IPs changed (expected server=$ORIG_SERVER_IP lb=$ORIG_LB_IP, got server=$NEW_SERVER_IP lb=$NEW_LB_IP)." >&2
    exit 1
  fi

  wait_node_ready
  SERVER_STATE="$(get_state "$SERVER")"
  if [[ "$SERVER_STATE" != "running" ]]; then
    echo "FAIL (round $round): server state is '$SERVER_STATE', expected 'running'." >&2
    exit 1
  fi
  echo "Round $round PASS: IPs unchanged and node Ready."
done

echo "PASS: '$CLUSTER_NAME' survived two LB-first restarts with pinned IPs."
