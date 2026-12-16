# Kubernetes manifests (Kustomize)

Kustomize manifests for running the bot in single-node k3s/k3d (`shamebot` namespace).

> **Prerequisite:** The liveness/readiness probes (`GET /healthz` on port `8081`) require PR #264 merged into the bot image first.

## Layout
- `base/` — Namespace `shamebot`, ConfigMap `bot-config`, `hostPath` PV/PVC (`bot-data-pv` / `bot-data-pvc` at `/var/lib/shamebot/data`), and Deployment `bot` (`replicas: 1`, `strategy: Recreate`, no Service/Ingress/HPA).
- `overlays/dev/` — Local k3d rehearsal (`valorantapp:dev`, `imagePullPolicy: Never`, `VALORANTAPP_ENV=Development`, `DirectoryOrCreate` `hostPath`).
- `overlays/nas/` — Production on the NAS (`ghcr.io/haiethan1/valorantapp:latest`, `imagePullPolicy: Always`, `VALORANTAPP_ENV=Production`, `hostPath.type: Directory` so a missing bind-mount fails instead of creating an empty DB).
- `valorantapp-secrets.env.example` — Template for `valorantapp-secrets` (`VALORANTAPP_Discord__BotToken`, `VALORANTAPP_Henrik__ApiKey`). Copy to a git-ignored `*.env` file.

## Image pull policy
`base/` uses `imagePullPolicy: Always` because the NAS follows `:latest` and `kubectl -n shamebot rollout restart deployment/bot` must pull the updated image into k3d's containerd. `overlays/dev/` sets `imagePullPolicy: Never` because `rehearse.sh` imports `valorantapp:dev` directly via `k3d image import`.

## Apply (NAS cutover)
0. Stop and remove the Docker Compose bot first (two bots double-post):
   ```bash
   sudo docker compose down
   sudo docker ps --filter name=valorantapp
   ```
1. Create the namespace and secret (replace `<path-to-env>` with your git-ignored `*.env` file; `--dry-run=client | kubectl apply -f -` makes re-runs idempotent):
   ```bash
   kubectl create namespace shamebot --dry-run=client -o yaml | kubectl apply -f -
   kubectl -n shamebot create secret generic valorantapp-secrets --from-env-file=<path-to-env> --dry-run=client -o yaml | kubectl apply -f -
   ```
2. Apply the NAS overlay (ensure the k3d cluster was created with `deploy/k3d/create-nas.sh` so `/var/lib/shamebot/data` is bind-mounted):
   ```bash
   kubectl apply -k deploy/k8s/overlays/nas
   ```
3. Verify rollout and logs:
   ```bash
   kubectl -n shamebot rollout status deployment/bot
   kubectl -n shamebot logs -f deployment/bot
   ```

## Rollback
Only one bot instance may run at a time (two Discord gateway clients double-post).
To stop the Kubernetes pod and return to Docker Compose:
```bash
kubectl -n shamebot scale deployment/bot --replicas=0
```
Wait for the pod to terminate (`kubectl -n shamebot get pods`), then start Docker Compose. Note that re-running `kubectl apply -k` resets `replicas` back to `1`.
