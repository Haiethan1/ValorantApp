# Prod Digest CronJob

Runs `tools/digest/post.py` daily at **12:00 UTC** in namespace `shamebot`, mounting `bot-data-pvc` read-only at `/data` and posting to GitHub issue #181.

## Prerequisites
- Namespace `shamebot` and PVC `bot-data-pvc` exist (from `deploy/k8s/base`, PR #267).
- A fine-grained GitHub personal access token with **Issues: Read and write** on `Haiethan1/ValorantApp` only.

## Install (one command per line)

Check out the commit prod is running (so `log_sites.json` matches the bot binary), build the digest image tagged with that commit SHA, and import it into the k3d cluster:
```bash
git checkout <prod-commit-sha>
docker build -f deploy/digest/Dockerfile -t valorantapp-digest:<prod-commit-sha> -t valorantapp-digest:latest .
k3d image import valorantapp-digest:<prod-commit-sha> valorantapp-digest:latest -c <cluster-name>
```

Create the token secret (never commit tokens):
```bash
kubectl -n shamebot create secret generic digest-github-token --from-literal=GITHUB_TOKEN=<github-pat>
```

Dry-run first (reads `/data` read-only, prints the digest to stdout, does not post):
```bash
kubectl -n shamebot run digest-dry-run --rm -it --restart=Never --image=valorantapp-digest:latest --overrides='{"spec":{"securityContext":{"runAsNonRoot":true,"runAsUser":999,"runAsGroup":10,"fsGroup":10},"containers":[{"name":"digest-dry-run","image":"valorantapp-digest:latest","imagePullPolicy":"IfNotPresent","args":["--app-dir","/data","--dry-run"],"volumeMounts":[{"name":"bot-data","mountPath":"/data","readOnly":true}]}],"volumes":[{"name":"bot-data","persistentVolumeClaim":{"claimName":"bot-data-pvc","readOnly":true}}]}}'
```

Apply the CronJob:
```bash
kubectl apply -k deploy/k8s/cronjobs/digest
```

Trigger one manual run to verify GitHub posting and inspect logs:
```bash
kubectl -n shamebot create job --from=cronjob/digest digest-manual-1
kubectl -n shamebot logs -f job/digest-manual-1
kubectl -n shamebot get cronjob digest
```

## Retiring the Pi timer
The old Pi systemd units (`deploy/valdigest.service` and `deploy/valdigest.timer`) are retired. Ensure the timer is disabled on `<pi-host>` so only the cluster CronJob posts:
```bash
sudo systemctl disable --now valdigest.timer
```
Keep `deploy/valdigest.service` and `deploy/valdigest.timer` only as a Pi rollback reference (or remove them once the CronJob has run cleanly in prod).
