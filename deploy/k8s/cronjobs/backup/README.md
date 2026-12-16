# SQLite Database Backup CronJob

Daily Kubernetes `CronJob` (`db-backup` in namespace `shamebot`) that takes a consistent online snapshot of `myDatabase.db` from `bot-data-pvc`, verifies it with `PRAGMA integrity_check`, prunes old snapshots, writes a Prometheus staleness metric, and optionally copies backups off-box with `rclone`.

## Prerequisites & Configuration

- Namespace `shamebot` and PVC `bot-data-pvc` (created by the bot base manifests) must exist.
- Set the host backup directory in `pvc.yaml` (or via a Kustomize overlay): replace `<nas-backup-dir>` with the local NAS backup path. `bot-backups-pv` uses `persistentVolumeReclaimPolicy: Retain` and `storageClassName: manual` so k3s `local-path` does not intercept it.
- Set `securityContext` (`runAsUser`, `runAsGroup`, `fsGroup`) in `cronjob.yaml` (or via a Kustomize overlay) to the NAS user UID/GID (`id -u` / `id -g`) matching the bot `Deployment`, because UGOS ACLs deny the default container UIDs.
- **Image choices:**
  - `keinos/sqlite3:3.55.0`: tiny Alpine-based multi-arch (`amd64`/`arm64`) image with `sqlite3` pre-installed, avoiding runtime `apk add` network dependencies; pinned to a specific version tag for reproducible runs.
  - `rclone/rclone:1.76.0`: official multi-arch `rclone` image; pinned to a specific version tag.

Apply with:

```bash
kubectl apply -k deploy/k8s/cronjobs/backup
```

## How It Works

1. **`sqlite-backup` (`initContainer`)** mounts `bot-data-pvc` read-only at `/data` and `bot-backups-pvc` read-write at `/backups`.
2. Runs `sqlite3 /data/myDatabase.db ".backup /backups/myDatabase-$(date -u +%F).db"` (online SQLite backup API, safe while the bot is running; never `cp`).
3. Runs `sqlite3 <file> "PRAGMA integrity_check;"` and exits `1` (removing the corrupt file) if the output is not `ok`.
4. Deletes `myDatabase-*.db` files older than `BACKUP_RETENTION_DAYS` (default `14`).
5. Atomically writes `/backups/last_success.prom` with `shamebot_db_backup_last_success_timestamp_seconds <unix>`.
6. **`rclone-offsite` (main container)** runs only after `sqlite-backup` succeeds. If the `backup-offsite` Secret is absent (`optional: true`), it exits `0` immediately.

> **Note:** If SQLite WAL mode is enabled in the future, verify `sqlite3` `.backup` behavior on a `readOnly: true` mount (WAL `-shm` creation may require `?immutable=1` or read-write mount).

## Monitoring & Staleness Alert

`/backups/last_success.prom` is formatted for Prometheus `node_exporter`'s textfile collector (`--collector.textfile.directory=/backups` or a shared host directory containing `*.prom` files).

The Grafana alerting rules in `monitoring/grafana/provisioning/alerting/rules.yml` include **`DbBackupStale`**, which fires when:

```promql
(time() - shamebot_db_backup_last_success_timestamp_seconds) / 3600 > bool 36
```

If using Prometheus Operator (`PrometheusRule`) instead of Grafana-managed alerts:

```yaml
apiVersion: monitoring.coreos.com/v1
kind: PrometheusRule
metadata:
  name: shamebot-db-backup
  namespace: shamebot
spec:
  groups:
    - name: shamebot-backup
      rules:
        - alert: DbBackupStale
          expr: (time() - shamebot_db_backup_last_success_timestamp_seconds) > 36 * 3600
          for: 5m
          labels:
            severity: warning
          annotations:
            summary: "No SQLite database backup succeeded in the last 36 hours."
```

## Optional Off-Box Copy (Backblaze B2 via rclone)

Off-box sync is disabled by default. To enable it, create the `backup-offsite` Secret in namespace `shamebot` (never commit secrets to git):

- **Recommended provider setup:** create a **bucket-scoped Backblaze B2 application key** with read/write access limited to the backup bucket, and configure a B2 lifecycle rule on the bucket to expire old snapshots if desired.
- Create the Secret using `rclone` environment variable keys (`RCLONE_CONFIG_<REMOTE>_*`) plus `BACKUP_OFFSITE_DEST`:

```bash
kubectl -n shamebot create secret generic backup-offsite \
  --from-literal=RCLONE_CONFIG_B2_TYPE=b2 \
  --from-literal=RCLONE_CONFIG_B2_ACCOUNT='<b2-key-id>' \
  --from-literal=RCLONE_CONFIG_B2_KEY='<b2-application-key>' \
  --from-literal=BACKUP_OFFSITE_DEST='b2:<bucket-name>/shamebot'
```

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
        runAsUser: 1000   # match bot Deployment UID
        runAsGroup: 1000  # match bot Deployment GID
        fsGroup: 1000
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
   kubectl -n shamebot scale deployment/valorantapp --replicas=0
   kubectl -n shamebot wait --for=delete pod -l app=valorantapp --timeout=60s
   ```
2. **Verify the backup** you plan to restore:
   ```bash
   sqlite3 <nas-backup-dir>/myDatabase-YYYY-MM-DD.db "PRAGMA integrity_check;"
   ```
3. **Copy the backup** over the live database file (preserving a copy of the broken DB first if needed) and **fix ownership** to match the NAS user (`<nas-uid>:<nas-gid>`):
   ```bash
   cp <nas-app-dir>/data/myDatabase.db <nas-app-dir>/data/myDatabase.db.pre-restore
   cp <nas-backup-dir>/myDatabase-YYYY-MM-DD.db <nas-app-dir>/data/myDatabase.db
   chown <nas-uid>:<nas-gid> <nas-app-dir>/data/myDatabase.db
   ```
4. **Scale the bot back up** and verify logs:
   ```bash
   kubectl -n shamebot scale deployment/valorantapp --replicas=1
   kubectl -n shamebot logs -f deployment/valorantapp
   ```
