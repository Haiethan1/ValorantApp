#!/usr/bin/env bash
set -euo pipefail

# Prevent Git Bash on Windows from rewriting container paths like /data or /healthz.
export MSYS_NO_PATHCONV=1

if [[ $# -lt 1 || -z "${1:-}" ]]; then
  echo "Usage: $0 <path-to-secrets.env>" >&2
  exit 1
fi

ENV_FILE="$1"
if [[ ! -f "$ENV_FILE" ]]; then
  echo "Env file not found: $ENV_FILE" >&2
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
cd "$REPO_ROOT"

CLUSTER_NAME="shamebot-dev"

if k3d cluster get "$CLUSTER_NAME" >/dev/null 2>&1; then
  echo "Reusing existing k3d cluster '${CLUSTER_NAME}'..."
  K3D_OUTPUT=""
  if ! K3D_OUTPUT="$(k3d cluster start "$CLUSTER_NAME" 2>&1)"; then
    # k3d's leftover tools container can occupy the pinned load balancer IP.
    if ! STOP_OUTPUT="$(docker stop "k3d-${CLUSTER_NAME}-tools" 2>&1)"; then
      case "$STOP_OUTPUT" in
        *"No such container"*) ;;
        *) printf '%s\n%s\n' "$STOP_OUTPUT" "$K3D_OUTPUT" >&2; exit 1 ;;
      esac
    fi
    if ! docker start "k3d-${CLUSTER_NAME}-server-0" >/dev/null; then
      printf '%s\n' "$K3D_OUTPUT" >&2
      exit 1
    fi
    if ! docker start "k3d-${CLUSTER_NAME}-serverlb" >/dev/null; then
      printf '%s\n' "$K3D_OUTPUT" >&2
      exit 1
    fi
  fi
  k3d kubeconfig merge "$CLUSTER_NAME" --kubeconfig-switch-context >/dev/null
  READY=0
  READY_OUTPUT=""
  for _ in $(seq 1 30); do
    if READY_OUTPUT="$(kubectl --context "k3d-${CLUSTER_NAME}" get --raw /readyz --request-timeout=1s 2>&1)"; then
      READY=1
      break
    fi
    sleep 1
  done
  if [[ "$READY" -ne 1 ]]; then
    printf 'Cluster readiness timed out:\n%s\n%s\n' "$READY_OUTPUT" "$K3D_OUTPUT" >&2
    docker inspect --format '{{.Name}}: {{.State.Status}}' "k3d-${CLUSTER_NAME}-server-0" "k3d-${CLUSTER_NAME}-serverlb" >&2 || true
    docker logs --tail 20 "k3d-${CLUSTER_NAME}-server-0" >&2 || true
    docker logs --tail 20 "k3d-${CLUSTER_NAME}-serverlb" >&2 || true
    exit 1
  fi
else
  echo "Creating k3d cluster '${CLUSTER_NAME}'..."
  k3d cluster create "$CLUSTER_NAME" --config deploy/k3d/cluster.yaml
fi

echo "Building dev image..."
docker build -t valorantapp:dev .

echo "Importing image into k3d..."
k3d image import valorantapp:dev -c "$CLUSTER_NAME"

echo "Applying namespace and secret..."
kubectl create namespace shamebot --dry-run=client -o yaml | kubectl apply -f -
kubectl -n shamebot create secret generic valorantapp-secrets \
  --from-env-file="$ENV_FILE" \
  --dry-run=client -o yaml | kubectl apply -f - >/dev/null

echo "Applying kustomize dev overlay..."
kubectl apply -k deploy/k8s/overlays/dev

# Same tag, new image: without this a reused cluster keeps running the old build.
kubectl -n shamebot rollout restart deployment/bot

echo "Waiting for rollout..."
kubectl -n shamebot rollout status deployment/bot --timeout=180s

PF_PID=""
cleanup() {
  if [[ -n "$PF_PID" ]]; then
    kill "$PF_PID" >/dev/null 2>&1 || true
  fi
}
trap cleanup EXIT

echo "Checking /healthz via port-forward..."
kubectl -n shamebot port-forward deployment/bot 18081:8081 >/dev/null 2>&1 &
PF_PID=$!

HEALTH_OK=0
for _ in $(seq 1 15); do
  if curl -fsS http://127.0.0.1:18081/healthz; then
    echo ""
    echo "Health check passed."
    HEALTH_OK=1
    break
  fi
  sleep 1
done

if [[ "$HEALTH_OK" -ne 1 ]]; then
  echo "Health check failed on http://127.0.0.1:18081/healthz" >&2
  exit 1
fi

cat <<'EOF'

Manual checks:
  1. Check pod logs for 'Development', Discord connection, and first poll tick:
     kubectl -n shamebot logs -f deployment/bot
  2. In the dev Discord server, run /mmr or /devdeletematch to verify a recap posts.
  3. Verify metrics via port-forward:
     kubectl -n shamebot port-forward deployment/bot 19464:9464
     curl -fsS http://127.0.0.1:19464/metrics | head -n 20
EOF
