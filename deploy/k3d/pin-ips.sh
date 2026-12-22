#!/usr/bin/env bash
set -euo pipefail

# Prevent Git Bash on Windows from rewriting container paths.
export MSYS_NO_PATHCONV=1

if [[ $# -ne 1 || -z "${1:-}" ]]; then
  echo "Usage: $0 <cluster-name>" >&2
  exit 1
fi

CLUSTER_NAME="$1"
NET="k3d-${CLUSTER_NAME}"
SERVER="k3d-${CLUSTER_NAME}-server-0"
LB="k3d-${CLUSTER_NAME}-serverlb"

get_state() {
  docker inspect -f '{{.State.Status}}' "$1" 2>/dev/null || true
}

get_ip() {
  docker inspect -f "{{with index .NetworkSettings.Networks \"${NET}\"}}{{.IPAddress}}{{end}}" "$1" 2>/dev/null || true
}

get_pinned_ip() {
  docker inspect -f "{{with index .NetworkSettings.Networks \"${NET}\"}}{{with .IPAMConfig}}{{.IPv4Address}}{{end}}{{end}}" "$1" 2>/dev/null || true
}

for c in "$SERVER" "$LB"; do
  if ! docker inspect "$c" >/dev/null 2>&1; then
    echo "Container not found: $c" >&2
    exit 1
  fi
done

SERVER_STATE="$(get_state "$SERVER")"
LB_STATE="$(get_state "$LB")"

if [[ "$SERVER_STATE" == "restarting" ]]; then
  echo "Server container '$SERVER' is restarting; fix the cluster first (stop both, start server, then serverlb) before pinning." >&2
  exit 1
fi
if [[ "$SERVER_STATE" != "running" ]]; then
  echo "Container '$SERVER' is not running (status: $SERVER_STATE)." >&2
  exit 1
fi
if [[ "$LB_STATE" != "running" ]]; then
  echo "Container '$LB' is not running (status: $LB_STATE)." >&2
  exit 1
fi

SERVER_IP="$(get_ip "$SERVER")"
LB_IP="$(get_ip "$LB")"

if [[ -z "$SERVER_IP" ]]; then
  echo "Container '$SERVER' has no IP on network '$NET'." >&2
  exit 1
fi
if [[ -z "$LB_IP" ]]; then
  echo "Container '$LB' has no IP on network '$NET'." >&2
  exit 1
fi

SERVER_PINNED="$(get_pinned_ip "$SERVER")"
LB_PINNED="$(get_pinned_ip "$LB")"

if [[ "$SERVER_PINNED" == "$SERVER_IP" && "$LB_PINNED" == "$LB_IP" ]]; then
  echo "Cluster '$CLUSTER_NAME' IPs are already pinned ($SERVER=$SERVER_IP, $LB=$LB_IP)."
  exit 0
fi

# A half-recovered cluster can be "running" on swapped IPs; pinning those would make the breakage permanent.
NODE_IP="$(docker exec "$SERVER" kubectl get node "$SERVER" -o jsonpath='{.status.addresses[?(@.type=="InternalIP")].address}' 2>/dev/null || true)"
if [[ "$NODE_IP" != "$SERVER_IP" ]]; then
  echo "Node IP '$NODE_IP' does not match container IP '$SERVER_IP'; recover the cluster first (stop both, start server, then serverlb)." >&2
  exit 1
fi

echo "Pinning IPs on network '$NET': $SERVER=$SERVER_IP, $LB=$LB_IP"

# However this exits, reconnect (a no-op when already connected) and start both, server first so it claims its node IP.
restore() {
  local c
  for c in "$SERVER" "$LB"; do
    docker network connect "$NET" "$c" >/dev/null 2>&1 || true
    docker start "$c" >/dev/null || echo "WARNING: failed to start '$c'." >&2
    [[ -n "$(get_ip "$c")" ]] || echo "WARNING: '$c' has no IP on network '$NET'; check it with docker inspect." >&2
  done
}
trap restore EXIT

docker stop "$SERVER" "$LB" >/dev/null

pin_one() {
  docker network disconnect "$NET" "$1"
  docker network connect --ip "$2" "$NET" "$1"
}

pin_one "$SERVER" "$SERVER_IP"
pin_one "$LB" "$LB_IP"
restore
trap - EXIT

# Callers talk to the API right away, so only report success once it answers.
cluster_ready() {
  [[ "$(get_state "$SERVER")" == "running" && "$(get_state "$LB")" == "running" ]] &&
    docker exec "$SERVER" kubectl get --raw /readyz >/dev/null 2>&1 &&
    docker exec "$SERVER" kubectl wait --for=condition=Ready "node/$SERVER" --timeout=5s >/dev/null 2>&1
}
for _ in $(seq 1 60); do
  if cluster_ready; then
    echo "Pinned '$CLUSTER_NAME': $SERVER=$SERVER_IP, $LB=$LB_IP"
    exit 0
  fi
  sleep 2
done
echo "Pinned, but cluster '$CLUSTER_NAME' is not ready; check: docker logs $SERVER" >&2
exit 1
