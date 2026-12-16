# Kubernetes manifests (Kustomize)

Kustomize manifests for running the bot in single-node k3s/k3d (`shamebot` namespace).

## Layout
- `base/` — Namespace `shamebot`, ConfigMap `bot-config`, `hostPath` PV/PVC (`bot-data-pv` / `bot-data-pvc`), and Deployment `bot` (`replicas: 1`, `strategy: Recreate`, no Service/Ingress/HPA).
- `overlays/dev/` — Local k3d rehearsal (`valorantapp:dev`, `imagePullPolicy: Never`, `VALORANTAPP_ENV=Development`, dev `hostPath`).
- `overlays/nas/` — Production on the NAS (`ghcr.io/haiethan1/valorantapp:latest`, `imagePullPolicy: IfNotPresent`, `VALORANTAPP_ENV=Production`, `<nas-data-dir>` placeholder).
- `valorantapp-secrets.env.example` — Template for `valorantapp-secrets` (`VALORANTAPP_Discord__BotToken`, `VALORANTAPP_Henrik__ApiKey`). Copy to a git-ignored `*.env` file outside git or ignored by `.gitignore`.

## Image pull policy
`base/` uses `imagePullPolicy: IfNotPresent` so pod restarts reuse the cached image without hitting GHCR rate limits (pin a commit SHA tag or run `kubectl -n shamebot rollout restart deployment/bot` after pulling a new image). `overlays/dev/` sets `imagePullPolicy: Never` because `rehearse.sh` imports `valorantapp:dev` directly into k3d via `k3d image import`.

## Apply
1. Create the namespace and secret (replace `<path-to-env>` with your git-ignored `*.env` file):
   ```bash
   kubectl create namespace shamebot --dry-run=client -o yaml | kubectl apply -f -
   kubectl -n shamebot create secret generic valorantapp-secrets --from-env-file=<path-to-env>
   ```
2. Apply the overlay (for `nas`, replace `<nas-data-dir>` first or patch locally):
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
Wait for the pod to terminate (`kubectl -n shamebot get pods`), then start the previous container/service.
