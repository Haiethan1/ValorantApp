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
The NAS has no repo clone; keep Docker Compose running until k3d, secrets, and the image are ready. `create-nas.sh` also bind-mounts `<nas-backup-dir>` to `/var/lib/shamebot/backups` for the backup CronJob (PR #268).

1. **PC:** copy `deploy/` to the NAS (`scp -O` is required on UGOS):
   ```bash
   scp -O -r deploy <nas-ssh>:<nas-app-dir>/
   ```
2. **NAS:** install `k3d` and `kubectl`, and load `br_netfilter` now and at boot (verify `lsmod | grep br_netfilter` persists after a reboot):
   ```bash
   curl -s https://raw.githubusercontent.com/k3d-io/k3d/main/install.sh | sudo bash
   curl -LO "https://dl.k8s.io/release/$(curl -L -s https://dl.k8s.io/release/stable.txt)/bin/linux/amd64/kubectl"
   sudo install -o root -g root -m 0755 kubectl /usr/local/bin/kubectl
   rm kubectl
   sudo modprobe br_netfilter
   echo br_netfilter | sudo tee /etc/modules-load.d/br_netfilter.conf
   ```
3. **NAS:** create the `shamebot` k3d cluster (no bot runs in it yet), namespace, and secret (`--dry-run=client | kubectl apply -f -` makes re-runs idempotent):
   ```bash
   ./deploy/k3d/create-nas.sh <nas-data-dir> <nas-backup-dir>
   kubectl create namespace shamebot --dry-run=client -o yaml | kubectl apply -f -
   kubectl -n shamebot create secret generic valorantapp-secrets --from-env-file=<path-to-env> --dry-run=client -o yaml | kubectl apply -f -
   ```
4. **NAS:** pull and verify the image before stopping Compose:
   ```bash
   sudo docker pull ghcr.io/haiethan1/valorantapp:latest
   ```
5. **NAS:** stop and remove the Docker Compose bot, and verify no bot container is running (two bots double-post):
   ```bash
   sudo docker compose down
   sudo docker ps --filter name=valorantapp
   ```
6. **NAS:** apply the NAS overlay:
   ```bash
   kubectl apply -k deploy/k8s/overlays/nas
   ```
7. **NAS:** watch rollout and logs:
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
