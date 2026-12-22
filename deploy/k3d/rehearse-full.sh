#!/usr/bin/env bash
set -euo pipefail

# Prevent Git Bash on Windows from rewriting container paths like /data or /backups.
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

for cmd in helm kubectl k3d docker python; do
  if ! command -v "$cmd" >/dev/null 2>&1; then
    echo "Missing required tool on PATH: $cmd" >&2
    if [[ "$cmd" == "helm" ]]; then
      echo "Install Helm on Windows with: winget install Helm.Helm" >&2
    fi
    exit 1
  fi
done

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
cd "$REPO_ROOT"

CLUSTER_NAME="shamebot-dev"
KUBE_CONTEXT="k3d-${CLUSTER_NAME}"

echo "Running base bot rehearsal..."
"$SCRIPT_DIR/rehearse.sh" "$ENV_FILE"

echo "Setting up monitoring stack (kube-prometheus-stack)..."
helm repo add prometheus-community https://prometheus-community.github.io/helm-charts --force-update
helm repo update

kubectl --context "$KUBE_CONTEXT" create namespace monitoring --dry-run=client -o yaml \
  | kubectl --context "$KUBE_CONTEXT" apply -f -

kubectl --context "$KUBE_CONTEXT" -n monitoring create secret generic grafana-admin \
  --from-literal=admin-user=admin \
  --from-literal=admin-password=localdev \
  --dry-run=client -o yaml | kubectl --context "$KUBE_CONTEXT" apply -f - >/dev/null

kubectl --context "$KUBE_CONTEXT" -n monitoring create secret generic alertmanager-discord-webhook \
  --from-literal=webhook-url=http://localhost:9/unused \
  --dry-run=client -o yaml | kubectl --context "$KUBE_CONTEXT" apply -f - >/dev/null

CERT_DIR="$(mktemp -d)"
# MSYS_NO_PATHCONV is set, so hand openssl and kubectl relative paths.
(cd "$CERT_DIR" && openssl req -x509 -newkey rsa:2048 -nodes -days 30 -subj "/CN=localhost" -keyout tls.key -out tls.crt 2>/dev/null \
  && kubectl --context "$KUBE_CONTEXT" -n monitoring create secret tls grafana-tls --cert=tls.crt --key=tls.key --dry-run=client -o yaml \
  | kubectl --context "$KUBE_CONTEXT" apply -f - >/dev/null)
rm -rf "$CERT_DIR"

# Loopback only: the dev Grafana password is public. The NAS publishes it on the home network (create-nas.sh).
if ! docker port "k3d-${CLUSTER_NAME}-serverlb" | grep -q '^30300/'; then
  k3d cluster edit "$CLUSTER_NAME" --port-add "127.0.0.1:3003:30300@loadbalancer"
  bash "$SCRIPT_DIR/pin-ips.sh" "$CLUSTER_NAME"
fi

helm upgrade --install kube-prometheus-stack prometheus-community/kube-prometheus-stack \
  --kube-context "$KUBE_CONTEXT" \
  --namespace monitoring \
  -f deploy/k8s/monitoring/values.yaml \
  --wait \
  --timeout 8m

kubectl --context "$KUBE_CONTEXT" apply -k deploy/k8s/monitoring
curl -skf --retry 10 --retry-delay 3 --retry-all-errors https://localhost:3003/api/health

echo "Running backup CronJob rehearsal..."
kubectl --context "$KUBE_CONTEXT" apply -k deploy/k8s/cronjobs/backup
docker exec "k3d-${CLUSTER_NAME}-server-0" sh -c 'mkdir -p /var/lib/shamebot/backups && chown 999:10 /var/lib/shamebot/backups'

kubectl --context "$KUBE_CONTEXT" -n shamebot delete job backup-rehearsal --ignore-not-found
kubectl --context "$KUBE_CONTEXT" -n shamebot create job backup-rehearsal --from=cronjob/db-backup
kubectl --context "$KUBE_CONTEXT" -n shamebot wait --for=condition=complete job/backup-rehearsal --timeout=180s
kubectl --context "$KUBE_CONTEXT" -n shamebot logs job/backup-rehearsal --all-containers=true

echo "Running digest CronJob rehearsal (dry-run only)..."
docker build -f deploy/digest/Dockerfile -t valorantapp-digest:latest .
k3d image import valorantapp-digest:latest -c "$CLUSTER_NAME"

kubectl --context "$KUBE_CONTEXT" -n shamebot create secret generic digest-github-token \
  --from-literal=GITHUB_TOKEN=dummy \
  --dry-run=client -o yaml | kubectl --context "$KUBE_CONTEXT" apply -f - >/dev/null

kubectl --context "$KUBE_CONTEXT" apply -k deploy/k8s/cronjobs/digest
kubectl --context "$KUBE_CONTEXT" -n shamebot patch cronjob digest -p '{"spec":{"suspend":true}}'

kubectl --context "$KUBE_CONTEXT" -n shamebot delete job digest-dry --ignore-not-found
kubectl --context "$KUBE_CONTEXT" -n shamebot create job digest-dry --from=cronjob/digest --dry-run=client -o json \
  | python -I -c 'import json,sys; d=json.load(sys.stdin); d["spec"]["template"]["spec"]["containers"][0]["args"].append("--dry-run"); print(json.dumps(d))' \
  | kubectl --context "$KUBE_CONTEXT" apply -f -
kubectl --context "$KUBE_CONTEXT" -n shamebot wait --for=condition=complete job/digest-dry --timeout=180s
DIGEST_LOG="$(kubectl --context "$KUBE_CONTEXT" -n shamebot logs job/digest-dry --all-containers=true)"
echo "$DIGEST_LOG"
# post.py exits 0 even when building the digest fails, so check its output.
if grep -q "No digest today" <<<"$DIGEST_LOG"; then
  echo "Digest dry run failed to build a digest" >&2
  exit 1
fi

echo "Running daily-report CronJob rehearsal..."
# Local image only: a published image without the daily-report argument would start a second full bot.
kubectl kustomize deploy/k8s/cronjobs/daily-report \
  | sed -e 's#ghcr.io/haiethan1/valorantapp:latest#valorantapp:dev#' -e 's#imagePullPolicy: Always#imagePullPolicy: Never#' -e 's#^spec:#spec:\n  suspend: true#' \
  | kubectl --context "$KUBE_CONTEXT" apply -f -

# Before 11:00 UTC the job only logs that it refuses, which still proves the image takes the job path.
kubectl --context "$KUBE_CONTEXT" -n shamebot delete job daily-report-rehearsal --ignore-not-found
kubectl --context "$KUBE_CONTEXT" -n shamebot create job daily-report-rehearsal --from=cronjob/daily-report
kubectl --context "$KUBE_CONTEXT" -n shamebot wait --for=condition=complete job/daily-report-rehearsal --timeout=180s
JOB_LOG="$(kubectl --context "$KUBE_CONTEXT" -n shamebot logs job/daily-report-rehearsal --all-containers=true)"
echo "$JOB_LOG"
grep -q "Daily report job:" <<<"$JOB_LOG"

cat <<'EOF'

Full local rehearsal complete.

Access Grafana (admin / localdev, self-signed certificate):
  https://localhost:3003

Access Prometheus:
  kubectl --context k3d-shamebot-dev -n monitoring port-forward svc/kube-prometheus-stack-prometheus 9090:9090
  http://localhost:9090

Stop the cluster when done:
  k3d cluster stop shamebot-dev
EOF
