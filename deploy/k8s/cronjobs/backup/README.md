# SQLite Database Backup CronJob

Daily Kubernetes `CronJob` (`db-backup` in namespace `shamebot`) that takes a consistent online snapshot of `myDatabase.db` from `bot-data-pvc`, verifies it with `PRAGMA integrity_check`, prunes old snapshots, and optionally copies backups off-box with `rclone`.

## Prerequisites

- **PR #267 must be applied first** so the `shamebot` namespace and `bot-data-pvc` exist.
- On the NAS, `deploy/k3d/create-nas.sh <data-dir> <backup-dir>` bind-mounts the NAS backup folder into the k3d node at the fixed path `/var/lib/shamebot/backups` (`bot-backups-pv` uses `hostPath: /var/lib/shamebot/backups`, `persistentVolumeReclaimPolicy: Retain`, and `storageClassName: manual`). **The backup folder must exist and be writable by the bot user (uid 999, gid 10) before the first run**: Kubernetes ignores `fsGroup` on `hostPath`, so a folder created by the node is root-owned and the non-root job gets "permission denied". `create-nas.sh` only checks that the folder exists. If the bind mount is missing, backups land inside the k3d node and are lost with the cluster: after the first run check that the NAS folder has the file. For the dev rehearsal, the node path `/var/lib/shamebot/backups` is root-owned too: `docker exec k3d-shamebot-dev-server-0 chown 999:10 /var/lib/shamebot/backups` once before the first run.
- **Image choices:**
  - `keinos/sqlite3:3.55.0`: tiny Alpine-based multi-arch (`amd64`/`arm64`) image with `sqlite3` pre-installed, avoiding runtime `apk add` network dependencies; pinned to a specific version tag for reproducible runs.
  - `rclone/rclone:1.76.0`: official multi-arch `rclone` image; pinned to a specific version tag.

Render or apply as is with Kustomize (no edits to tracked files needed):

```bash
kubectl kustomize deploy/k8s/cronjobs/backup
kubectl apply -k deploy/k8s/cronjobs/backup
```

## How It Works

1. **`sqlite-backup` (`initContainer`)** mounts `bot-data-pvc` read-only at `/data` and `bot-backups-pvc` read-write at `/backups`.
2. Runs `sqlite3 /data/myDatabase.db ".backup /backups/myDatabase-$(date -u +%F).db"` (online SQLite backup API, safe while the bot is running; never `cp`).
3. Runs `sqlite3 <file> "PRAGMA integrity_check;"` and exits `1` (removing the corrupt file) if the output is not `ok`.
4. Deletes `myDatabase-*.db` files older than `BACKUP_RETENTION_DAYS` (default `14`).
5. **`rclone-offsite` (main container)** runs only after `sqlite-backup` succeeds, copies the snapshots off-box and prunes old remote ones. If the `backup-offsite` Secret is absent (`optional: true`), it exits `0` immediately.

> **Rollback-journal caveat:** `/data` is mounted read-only and the app uses SQLite's default rollback journal. If the bot crashed leaving a hot journal, `.backup` will fail on the read-only mount until the bot restarts and reopens the database; the failed Job is visible via `kube_job_status_failed`.

## Monitoring & Alerting

Backup staleness and failures are alerted from `kube-state-metrics` in the in-cluster monitoring stack:
- `kube_cronjob_status_last_successful_time` (staleness, e.g. > 36h since last successful run)
- `kube_job_status_failed` (failed backup Job runs)

## Optional Off-Box Copy (Google Drive via rclone)

Off-box sync is disabled by default. It uses the `drive.file` scope: the token can only reach files rclone itself created.
After each copy, snapshots on the remote older than `BACKUP_RETENTION_DAYS` (default `14`) are deleted. Drive moves
them to the trash, which it empties after 30 days.

Setup, on your PC:

1. Create your own OAuth client ID ([rclone's guide](https://rclone.org/drive/#making-your-own-client-id)); rclone's shared one is being retired. Set the app's publishing status to **In production**: in "Testing", Google expires the sign-in after 7 days.
2. `winget install Rclone.Rclone`, then `rclone config`: new remote `gdrive`, type `drive`, your client ID and secret, scope `drive.file`.
3. `rclone config show gdrive` prints the token. It is a secret: never commit or paste it anywhere else.

Keep the same client ID: under `drive.file`, a new one can't see (or prune) old snapshots. Don't create the `shamebot-backups` folder by hand; rclone can't see it and makes a second one.

Then create the `backup-offsite` Secret in namespace `shamebot`:

```bash
kubectl -n shamebot create secret generic backup-offsite \
  --from-literal=RCLONE_CONFIG_GDRIVE_TYPE=drive \
  --from-literal=RCLONE_CONFIG_GDRIVE_SCOPE=drive.file \
  --from-literal=RCLONE_CONFIG_GDRIVE_CLIENT_ID='<client-id>' \
  --from-literal=RCLONE_CONFIG_GDRIVE_CLIENT_SECRET='<client-secret>' \
  --from-literal=RCLONE_CONFIG_GDRIVE_TOKEN='<token-json>' \
  --from-literal=BACKUP_OFFSITE_DEST='gdrive:shamebot-backups'
```

Without this, copy the NAS backup folder to your PC weekly.

## Manual Backup (One-Off Job)

Quickest way from the CronJob template:

```bash
kubectl -n shamebot create job --from=cronjob/db-backup db-backup-manual-$(date -u +%Y%m%d%H%M%S)
```

Or apply a standalone one-off `Job` manifest:

```yaml
apiVersion: batch/v1
kind: Job
metadata:
  name: db-backup-manual
  namespace: shamebot
spec:
  backoffLimit: 1
  template:
    spec:
      restartPolicy: OnFailure
      securityContext:
        runAsNonRoot: true
        runAsUser: 999
        runAsGroup: 10
        fsGroup: 10
      containers:
        - name: sqlite-backup
          image: keinos/sqlite3:3.55.0
          command: ["sh", "-c"]
          args:
            - |
              set -eu
              OUT="/backups/myDatabase-$(date -u +%F)-manual.db"
              sqlite3 /data/myDatabase.db ".backup ${OUT}"
              test "$(sqlite3 "${OUT}" "PRAGMA integrity_check;")" = "ok"
          volumeMounts:
            - name: bot-data
              mountPath: /data
              readOnly: true
            - name: bot-backups
              mountPath: /backups
      volumes:
        - name: bot-data
          persistentVolumeClaim:
            claimName: bot-data-pvc
        - name: bot-backups
          persistentVolumeClaim:
            claimName: bot-backups-pvc
```

## Restore Procedure

1. **Stop the bot** so nothing writes to SQLite during restore:
   ```bash
   kubectl -n shamebot scale deployment/bot --replicas=0
   kubectl -n shamebot wait --for=delete pod -l app=bot --timeout=60s
   kubectl -n shamebot patch cronjob daily-report -p '{"spec":{"suspend":true}}'   # it writes to the same database
   ```
2. **Reach `bot-data-pvc` and `bot-backups-pvc`** using either:
   - **Option A (bind-mounted NAS folders):** work directly in `<data-dir>` and `<backup-dir>` passed to `deploy/k3d/create-nas.sh <data-dir> <backup-dir>`.
   - **Option B (`kubectl exec` into a temporary helper pod):** start a short-lived pod mounting both `bot-data-pvc` at `/data` and `bot-backups-pvc` at `/backups` (with `securityContext` matching the bot's UID/GID), then `kubectl -n shamebot exec -it <helper-pod> -- sh`.
3. **Verify the backup**, preserve the current DB, **copy** the backup over `myDatabase.db`, removing any leftover rollback journal (a stale `myDatabase.db-journal` would be replayed into the restored file). Copying over the existing file keeps its owner, so no `chown` is needed:
   ```bash
   sqlite3 /backups/myDatabase-YYYY-MM-DD.db "PRAGMA integrity_check;"
   cp /data/myDatabase.db /data/myDatabase.db.pre-restore
   rm -f /data/myDatabase.db-journal
   cp /backups/myDatabase-YYYY-MM-DD.db /data/myDatabase.db
   ```
   (Delete the temporary helper pod if you used Option B.)
4. **Scale the bot back up** and verify logs:
   ```bash
   kubectl -n shamebot scale deployment/bot --replicas=1
   kubectl -n shamebot patch cronjob daily-report -p '{"spec":{"suspend":false}}'
   kubectl -n shamebot logs -f deployment/bot
   ```
