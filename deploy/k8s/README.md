# Kubernetes manifests (Kustomize)

Kustomize manifests for running the bot in single-node k3s/k3d (`shamebot` namespace).

## Layout
- `base/` — Namespace `shamebot`, ConfigMap `bot-config`, `hostPath` PV/PVC (`bot-data-pv` / `bot-data-pvc` at `/var/lib/shamebot/data`), and Deployment `bot` (`replicas: 1`, `strategy: Recreate`, no Service/Ingress/HPA).
- `overlays/dev/` — Local k3d rehearsal (`valorantapp:dev`, `imagePullPolicy: Never`, `VALORANTAPP_ENV=Development`, `DirectoryOrCreate` `hostPath`).
- `overlays/nas/` — Production on the NAS (`ghcr.io/haiethan1/valorantapp:latest`, `imagePullPolicy: Always`, `VALORANTAPP_ENV=Production`, `hostPath.type: Directory` so a missing bind-mount fails instead of creating an empty DB).
- `valorantapp-secrets.env.example` — Template for `valorantapp-secrets` (`VALORANTAPP_Discord__BotToken`, `VALORANTAPP_Henrik__ApiKey`). On the NAS, reuse the existing `<nas-app-dir>/valorantapp.env`.

## Image pull policy
`base/` uses `imagePullPolicy: Always` because the NAS follows `:latest` and `kubectl -n shamebot rollout restart deployment/bot` must pull the updated image into k3d's containerd. `overlays/dev/` sets `imagePullPolicy: Never` because `rehearse.sh` imports `valorantapp:dev` directly via `k3d image import`.

## Full local rehearsal
Run the full local k3d rehearsal (bot, `kube-prometheus-stack` with a dummy Alertmanager webhook, `db-backup` CronJob, and `digest` CronJob in `--dry-run` mode):
```bash
./deploy/k3d/rehearse-full.sh <path-to-secrets.env>
```
Requires `helm`, `kubectl`, `k3d`, `docker`, and `python` on `PATH` (on Windows, install Helm with `winget install Helm.Helm`). Stop the cluster when done (`k3d cluster stop shamebot-dev`) so it does not double-post with another dev instance.

## Apply (NAS cutover)
> **Status:** Cutover completed **2026-12-16** (k3d cluster `shamebot`, namespace `shamebot`, `kubectl` 1.38 against k3s 1.33). Kept below as the setup record.

The NAS has no repo clone; `create-nas.sh` also bind-mounts `<nas-backup-dir>` to `/var/lib/shamebot/backups` for the backup CronJob (PR #268).

1. **PC:** copy `deploy/` to the NAS (`scp -O` is required on UGOS):
   ```bash
   scp -O -r deploy <nas-ssh>:<nas-app-dir>/
   ```
2. **NAS (one-time):** add your user to the `docker` group so `docker`, `docker compose`, `k3d`, and `kubectl` all run **without `sudo`** (running `k3d` with `sudo` puts kubeconfig in `/root/.kube`). Log out and back in, then verify with `docker ps`:
   ```bash
   sudo usermod -aG docker "$USER"
   ```
   Log out and back in, then verify:
   ```bash
   docker ps
   ```
3. **NAS:** install `k3d` and `kubectl`, and load `br_netfilter` now and at boot (`modprobe` and `/etc` writes still need `sudo`; verify `lsmod | grep br_netfilter` persists after a reboot):
   ```bash
   curl -s https://raw.githubusercontent.com/k3d-io/k3d/main/install.sh | sudo bash
   curl -LO "https://dl.k8s.io/release/$(curl -L -s https://dl.k8s.io/release/stable.txt)/bin/linux/amd64/kubectl"
   sudo install -o root -g root -m 0755 kubectl /usr/local/bin/kubectl
   rm kubectl
   sudo modprobe br_netfilter
   echo br_netfilter | sudo tee /etc/modules-load.d/br_netfilter.conf
   ```
4. **NAS:** `cd <nas-app-dir>` so relative paths resolve, verify `<nas-app-dir>/data/myDatabase.db` exists and is owned by `999:10` with `ls -ln` (`type: Directory` only checks that the directory exists), then create the `shamebot` k3d cluster (no bot runs in it yet), namespace, and secret from `<nas-app-dir>/valorantapp.env` (`--dry-run=client | kubectl apply -f -` makes re-runs idempotent):
   ```bash
   cd <nas-app-dir>
   ls -ln <nas-app-dir>/data/myDatabase.db
   ./deploy/k3d/create-nas.sh <nas-app-dir>/data <nas-backup-dir>
   kubectl create namespace shamebot --dry-run=client -o yaml | kubectl apply -f -
   kubectl -n shamebot create secret generic valorantapp-secrets --from-env-file=<nas-app-dir>/valorantapp.env --dry-run=client -o yaml | kubectl apply -f -
   ```
5. **NAS:** pull and import the image into k3d before stopping Compose (`docker pull` only fills the host image store; `imagePullPolicy: Always` pulls on pod start anyway, so this proves the image is fetchable before prod goes down):
   ```bash
   docker pull ghcr.io/haiethan1/valorantapp:latest
   k3d image import ghcr.io/haiethan1/valorantapp:latest -c shamebot
   ```
6. **NAS:** stop and remove only the `bot` container in `<nas-app-dir>`, and verify no bot container is running (two bots double-post). Use `stop` + `rm -f` instead of `docker compose down` so the `valorantapp_default` network used by `monitoring/compose.yaml` stays intact:
   ```bash
   cd <nas-app-dir>
   docker compose stop bot
   docker compose rm -f bot
   docker ps --filter name=valorantapp
   ```
7. **NAS:** apply the NAS overlay:
   ```bash
   kubectl apply -k deploy/k8s/overlays/nas
   ```
8. **NAS:** watch rollout and logs:
   ```bash
   kubectl -n shamebot rollout status deployment/bot
   kubectl -n shamebot logs -f deployment/bot
   ```

## Rollback
Only one bot instance may run at a time (two Discord gateway clients double-post).
`<nas-app-dir>/data` is the same bind-mounted directory owned `999:10` that Compose used, so rollback needs no DB copy.
To stop the Kubernetes pod and return to Docker Compose:
```bash
kubectl -n shamebot scale deployment/bot --replicas=0
```
Wait for the pod to terminate (`kubectl -n shamebot get pods`), then `cd <nas-app-dir>`, set `VALORANTAPP_TAG=<known-good SHA>` in `.env` (the local `:latest` may be old) and start Docker Compose (`docker compose pull && docker compose up -d`). This fallback is untested on the NAS. There is no automatic daily report on Docker Compose (no `daily-report` CronJob runs there). Note that re-running `kubectl apply -k` resets `replicas` back to `1`.
