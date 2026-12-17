# Hosting, deployment & operations

This file describes **how** dev and prod are set up. Concrete hosts, paths, ports, and the owner's
shell aliases are in **`docs/hosting.local.md`**. That file is gitignored, so it exists only on the
owner's machine. If it's missing (cloud agent or CI), you don't need it: deploys and anything
touching prod are owner-only tasks.

## Prod access policy
AI agents never SSH to the Pi or connect to the NAS SQL Server themselves. When prod data or state
is needed (logs, a DB copy, process status), give the owner the exact commands to run and ask them
to paste the output, or tell them where to save the files. Work on copies, never live data.

## Machines (home LAN)
| Machine | Placeholder | Role |
|---|---|---|
| Dev PC (Windows 11, Git Bash) | n/a | Development, builds, publish. Keeps backups in `<backup-dir>` and logs in `<logs-dir>` |
| Raspberry Pi 4B (2 GB), headless | `<pi-host>` | Retired prod host, kept as the rollback. `valorantapp` and `valdigest.timer` are disabled |
| UGREEN NAS (UGOS) | `<nas-host>` | **Production bot** (Docker, `<nas-app-dir>`). Also legacy SQL Server 2022 (`mcr.microsoft.com/mssql/server:2022-latest`): two standalone Docker containers (dev `<sql-dev-container>`:`<sql-dev-port>`, prod `<sql-prod-container>`:`<sql-prod-port>`), managed in the UGOS Docker UI. No compose file. Volume mappings aren't recorded. Unused since #175; SQL Server code was removed from the bot in #195 |

### Retired: how the bot ran on the Pi (rollback only)
Don't start it while the NAS bot is running (they would double-post). Follow the rollback in [plans/nas-move.md](plans/nas-move.md).
From 2026-12-03 to 2026-12-14 the bot ran as the systemd service `valorantapp` (see below). It starts at boot and restarts after a crash.
- **Start/stop/restart:** `sudo systemctl start|stop|restart valorantapp`. Don't `pkill` it: systemd treats that as a crash and
  restarts it 30 s later.
- **Status:** `systemctl status valorantapp`, or `pgrep -af ValorantApp` (exactly one process)
- **Console output:** `journalctl -u valorantapp` (crashes and unhandled errors land here, not in `logs.txt`)

Before that it was started by hand under `nohup` (`cd <app-dir> && set -a && . <env-file> && set +a && VALORANTAPP_ENV=Production nohup ./ValorantApp &`, stop with `pkill -f ./ValorantApp`)
and stayed down after a reboot or crash. That is still the rollback path.

### Run under systemd (optional)
Installed on prod 2026-12-03.
A unit file template is in [`deploy/valorantapp.service`](../deploy/valorantapp.service). It starts the bot at boot, restarts it after a crash
(30 s delay, at most 5 starts per 10 min), and sends console output to the journal instead of `nohup.out`.
The external drive on the Pi is a desktop automount, not an `/etc/fstab` entry, so it shows up some time after boot. The unit doesn't use
`RequiresMountsFor` (it can't order against an automount); an `ExecStartPre` waits up to 5 min for `<app-dir>/ValorantApp` to exist. If the
drive never mounts, the unit fails with "app drive not mounted after 5 min" in the journal.
These steps are how it was installed; repeat them only to reinstall or change the unit.
**Owner installs it; agents never touch the Pi.** Steps (substitute `<pi-user>` and `<app-dir>`, see `docs/hosting.local.md`):
1. Stop the nohup instance: `pkill -f ./ValorantApp`, then `pgrep -af ValorantApp` prints nothing. (Two instances would double-post.)
2. On the Pi: create `<env-file>` (e.g. `/etc/valorantapp/env`) on the **root filesystem** with `chmod 600` from
   `deploy/valorantapp.env.example` (no `export`, quotes, or spaces around `=`).
3. On the dev PC: `sed -e 's|<pi-user>|...|g' -e 's|<app-dir>|...|g' -e 's|<env-file>|...|g' deploy/valorantapp.service > valorantapp.service`, then `scp` it to the Pi.
   The unit sets `EnvironmentFile=<env-file>` and `Environment=VALORANTAPP_ENV=Production`.
4. On the Pi: `sudo cp valorantapp.service /etc/systemd/system/ && sudo systemctl daemon-reload && sudo systemctl enable --now valorantapp`.
   (Any edit to `valorantapp.service` requires `sudo systemctl daemon-reload`.)
5. Check: `systemctl status valorantapp`, `journalctl -u valorantapp -f`, and `tail -f <app-dir>/logs.txt` for a clean startup (`prod` in logs) and first poll.
6. Prove the restart: `sudo systemctl kill -s SIGKILL valorantapp`; it should be back within ~30 s. Then `sudo reboot` once and confirm it comes back by itself.
After this, use `sudo systemctl stop|start|restart valorantapp` in place of the `nohup`/`pkill` commands above. Rollback: `sudo systemctl disable --now valorantapp`, then start with `nohup` after loading `<env-file>` (`set -a; . <env-file>; set +a`).

### Daily prod digest
Runs as a Kubernetes `CronJob` (`digest`, namespace `shamebot`) at **12:00 UTC** (`deploy/k8s/cronjobs/digest/`), using `deploy/digest/Dockerfile` (`python:3.9-slim`, `tools/digest/post.py`). It mounts `bot-data-pvc` read-only at `/data`, reads the token from Secret `digest-github-token` (key `GITHUB_TOKEN`), and comments on the locked "Prod health" issue (#181). In the container `journalctl` is unavailable, so the `Crashes` section reports `not provided`. GitHub doesn't notify you about your own token's comments.

Install, dry-run, and image build/import (`docker build` + `k3d image import`): see [`deploy/k8s/cronjobs/digest/README.md`](../deploy/k8s/cronjobs/digest/README.md).

#### Retired: Pi systemd timer (rollback only)
`deploy/valdigest.service` and `deploy/valdigest.timer` ran `tools/digest/post.py` on `<pi-host>` before the NAS move. Keep `valdigest.timer` disabled (`sudo systemctl disable --now valdigest.timer`) while the cluster CronJob is active.

**Copy the files** (from the repo, **on the commit the Pi is running**, normally `main`, so `log_sites.json` matches the binary):
`ssh <pi-host> 'mkdir -p digest' && scp tools/digest/{digest,sitematch,privacy,post}.py tools/digest/*.json <pi-host>:digest/`.
Until the release containing `post.py` is on `main`, copy from `develop` (fine while the C# is identical on both).

**One-time setup (owner):**
1. Create a fine-grained token: this repository only, **Issues: read and write**, longest expiry. Note the renewal date.
2. On the Pi: `read -rs t && (umask 077; printf '%s' "$t" > ~/.digest-token); unset t` (paste the token, press Enter).
3. Check journal access **without sudo**: `journalctl -u valorantapp -n 3` shows lines. If not: `sudo usermod -aG systemd-journal <pi-user>`, then log in again.
4. `python3 ~/digest/post.py --app-dir <app-dir> --dry-run` prints the comment without posting.
5. On the dev PC, fill in the placeholders and copy. Use absolute paths (`/home/<pi-user>/...`): systemd doesn't expand `~`.
   `sed -e 's|<pi-user>|...|g' -e 's|<app-dir>|...|g' -e 's|<digest-dir>|...|g' -e 's|<token-file>|...|g' deploy/valdigest.service > valdigest.service`,
   then `scp valdigest.service deploy/valdigest.timer <pi-host>:digest/`.
6. On the Pi: `sudo cp ~/digest/valdigest.{service,timer} /etc/systemd/system/ && sudo systemctl daemon-reload && sudo systemctl enable --now valdigest.timer`, then `systemctl list-timers valdigest.timer` shows the next run at 12:00 UTC.
7. Post once now: `sudo systemctl start valdigest`, check #181; on failure see `journalctl -u valdigest`.

Turn it off: `sudo systemctl disable --now valdigest.timer`.

## Production on the NAS (Docker)
Live since 2026-12-14 (#217). `Dockerfile` and `compose.yaml` run the bot in one container. Background and rollback to the Pi: [plans/nas-move.md](plans/nas-move.md).
Real host, user and path are in `docs/hosting.local.md`. Only one bot may run at a time.

**What's in `<nas-app-dir>` on the NAS** (no repo clone):
| File | What it is |
|---|---|
| `compose.yaml` | copied from the repo root |
| `valorantapp.env` | `chmod 600`; the three variables in `deploy/valorantapp.env.example` |
| `.env` | `VALORANTAPP_USER=<uid>:<gid>` of the NAS user (from `id`). UGOS ACLs deny the image's default user (1654), even on a `777` folder |
| `data/` | database and logs; owned by that user |

**Set up from scratch:**
1. NAS: `mkdir <nas-app-dir>`
2. PC, from the repo root: `scp -O compose.yaml <nas-ssh>:<nas-app-dir>/`
3. NAS, in `<nas-app-dir>`: `mkdir data`, `echo "VALORANTAPP_USER=$(id -u):$(id -g)" > .env`, create `valorantapp.env`, `chmod 600 valorantapp.env`,
   `sudo docker compose pull`.
4. To bring a database: `scp -O` it into `<nas-app-dir>`, then
   `mv myDatabase.db data/`. Starting without it creates an empty database.
5. `sudo docker compose up -d`

**Day to day** (on the NAS, in `<nas-app-dir>`):
- **Update** to the latest release (each push to `main` publishes an image): `sudo docker compose pull && sudo docker compose up -d`.
  Nothing updates by itself. Re-copy `compose.yaml` if it changed. The deploy procedure is the `deploy-nas` skill.
- **Migrations** (only if the release adds `db/sqlite/` scripts): stop the bot, copy `data/myDatabase.db` to the PC (keep a backup), apply the
  scripts in filename order with `sqlite3`, copy it back, then update.
- **Roll back:** add `VALORANTAPP_TAG=<old main commit SHA>` to `.env`, then run the update command. Remove that line to follow latest again.
- **Logs:** `sudo docker compose logs -f` (also `data/logs.txt` and `data/apilogs.txt`).
- **Stop / start:** `sudo docker compose stop` / `sudo docker compose up -d`.

## Monitoring (NAS)
Prometheus and a Grafana of its own for the bot, in `monitoring/`, deployed to `<nas-monitoring-dir>`. It joins the bot's
`valorantapp_default` network and scrapes `valorantapp:9464`, so **start the bot first**. The network name assumes the bot's folder is named `valorantapp`. `docker compose down` on the bot deletes the network, so after a bot `down` (not `restart`/`up -d`) bring this stack up again. Alert rules (bot down, poller stalled, restart loop, no players, HenrikDev 429/errors, Discord gateway, daily report overdue) are provisioned from `grafana/provisioning/alerting/` and post to a Discord webhook (below). It can't
report the NAS itself being down.

**Set up (owner):**
1. The bot needs a release with metrics and the current `compose.yaml` (it sets `VALORANTAPP_Metrics__Port`): re-copy it, then update.
2. PC, from the repo root: `scp -O -r monitoring <nas-ssh>:<docker-dir>/` (only from a checkout with no `monitoring/data` or `.env`).
3. NAS, in `<nas-monitoring-dir>`: `mkdir -p data/prometheus data/grafana`; create `.env` (`chmod 600`) with
   `MONITORING_USER=<uid>:<gid>` (from `id`, because of the UGOS ACLs), `GRAFANA_ADMIN_PASSWORD=...` and, if 3002 is taken, `GRAFANA_PORT=...`. The admin password only applies when Grafana first creates its database; changing it in `.env` later does nothing (reset it in Grafana or delete `data/grafana`).
   For alerts add `DISCORD_WEBHOOK_URL=<webhook url>` (Discord: channel settings, Integrations, Webhooks, copy the URL). It is a secret: only in this `.env` (`chmod 600`). Without it alerts still show in Grafana but go nowhere. Changing it needs `sudo docker compose up -d` (recreates Grafana).
4. `sudo docker compose up -d`, then open `http://<nas-host>:3002`, log in as `admin` and open the **Shamebot** dashboard.

**Update:** re-copy the folder, then `sudo docker compose up -d && sudo docker compose restart`.

## Kubernetes (k3d)
Kustomize manifests live in [`deploy/k8s/`](../deploy/k8s/README.md) and the k3d cluster config/scripts in [`deploy/k3d/`](../deploy/k3d/). Only one bot instance may run at a time.

**Step 0 prerequisite:** PR #264 (`/healthz` on port `8081`) must be merged and released to `main` so `ghcr.io/haiethan1/valorantapp:latest` contains `/healthz` (otherwise the liveness probe restarts the prod pod in a loop). Check the release notes or `main` commit history for PR #264.

**Dev rehearsal (Windows PC, Git Bash):**
Copy `deploy/k8s/valorantapp-secrets.env.example` to a git-ignored `valorantapp-secrets.env` with dev credentials, then run:
```bash
./deploy/k3d/rehearse.sh valorantapp-secrets.env
./deploy/k3d/teardown.sh
```

**NAS setup / apply (UGOS):**
The NAS has no repo clone; keep Docker Compose running until k3d, secrets, and the image are ready. `scp -O` is required on UGOS. One-time: add your user to the `docker` group, log out and back in, and verify with `docker ps` so `docker`, `docker compose`, `k3d`, and `kubectl` all run **without `sudo`** (`sudo` puts kubeconfig in `/root/.kube`; only `modprobe`, `/etc` writes, and `/usr/local/bin` installs need `sudo`). Verify `lsmod | grep br_netfilter` persists after a reboot. Verify `<nas-app-dir>/data/myDatabase.db` exists and is owned by `999:10` with `ls -ln` (`type: Directory` only checks the directory exists). `create-nas.sh` bind-mounts `<nas-app-dir>/data` to `/var/lib/shamebot/data` and `<nas-backup-dir>` to `/var/lib/shamebot/backups` (used by the backup CronJob, PR #268). Use `docker compose stop bot` + `docker compose rm -f bot` rather than `docker compose down` so `valorantapp_default` (used by `monitoring/compose.yaml` as an external network) is not removed. Note: the Compose monitoring stack scrapes `valorantapp:9464` over that network, so after stopping the Compose bot the `BotDown` alert fires until in-cluster monitoring (PR #270) or a pod scrape target exists (either apply that first or accept the alert during the cutover window).

On the PC:
```bash
scp -O -r deploy <nas-ssh>:<nas-app-dir>/
```

On the NAS (add user to `docker` group, log out and back in, then continue):
```bash
sudo usermod -aG docker "$USER"
```
Log out and back in, then verify and continue:
```bash
docker ps
curl -s https://raw.githubusercontent.com/k3d-io/k3d/main/install.sh | sudo bash
curl -LO "https://dl.k8s.io/release/$(curl -L -s https://dl.k8s.io/release/stable.txt)/bin/linux/amd64/kubectl"
sudo install -o root -g root -m 0755 kubectl /usr/local/bin/kubectl
rm kubectl
sudo modprobe br_netfilter
echo br_netfilter | sudo tee /etc/modules-load.d/br_netfilter.conf
cd <nas-app-dir>
ls -ln <nas-app-dir>/data/myDatabase.db
./deploy/k3d/create-nas.sh <nas-app-dir>/data <nas-backup-dir>
kubectl create namespace shamebot --dry-run=client -o yaml | kubectl apply -f -
kubectl -n shamebot create secret generic valorantapp-secrets --from-env-file=<nas-app-dir>/valorantapp.env --dry-run=client -o yaml | kubectl apply -f -
docker pull ghcr.io/haiethan1/valorantapp:latest
k3d image import ghcr.io/haiethan1/valorantapp:latest -c shamebot
docker compose stop bot
docker compose rm -f bot
docker ps --filter name=valorantapp
kubectl apply -k deploy/k8s/overlays/nas
kubectl -n shamebot rollout status deployment/bot
kubectl -n shamebot logs -f deployment/bot
```

**Rollback (scale to 0 before starting Docker Compose):**
Note that re-running `kubectl apply -k` resets `replicas` back to `1`.
```bash
kubectl -n shamebot scale deployment/bot --replicas=0
```

## Monitoring (k3d cluster)
Cluster monitoring manifests live in [`deploy/k8s/monitoring/`](../deploy/k8s/monitoring/README.md) (`kube-prometheus-stack` Helm values, `PodMonitor` for `app=bot` port `9464` in `shamebot`, `PrometheusRule` alerts, and the `Shamebot` dashboard `ConfigMap`). Cluster Prometheus scrapes the bot pod via `PodMonitor` and Alertmanager posts to Discord via a Secret; Grafana is `ClusterIP`-only (no public exposure). Keep the NAS compose Prometheus and Grafana stack in `monitoring/` running until the in-cluster alerts are tested (see the `Watchdog` dead-man's-switch follow-up in [`deploy/k8s/monitoring/README.md`](../deploy/k8s/monitoring/README.md)).

## Environments
| | Dev | Prod |
|---|---|---|
| Selected when | `VALORANTAPP_ENV=Development` (or unset) | `VALORANTAPP_ENV=Production` (set in `compose.yaml`) |
| Discord bot | `Discord:BotToken` via `dotnet user-secrets` (private test server) | `VALORANTAPP_Discord__BotToken` via `valorantapp.env` on the NAS (live friend-group servers) |
| HenrikDev key | `Henrik:ApiKey` via `dotnet user-secrets` | `VALORANTAPP_Henrik__ApiKey` via `valorantapp.env` on the NAS |
| SQLite | `myDatabase.db` in the local build output folder (or `ConnectionStrings:Sqlite`) | `<nas-app-dir>/data/myDatabase.db` |
| SQL Server | Removed (#195) | Removed (#195) |

With no secrets set, `dotnet run` refuses to start (logging missing key names only, never values).
In `Production`, setting any `VALORANTAPP_TESTMODE`-family variable also refuses startup.

## Development
1. Set dev secrets with `dotnet user-secrets`:
   ```bash
   dotnet user-secrets set "Discord:BotToken" "<dev-bot-token>" --project ValorantApp
   dotnet user-secrets set "Henrik:ApiKey" "<henrik-api-key>" --project ValorantApp
   ```
   (Optional: `ConnectionStrings:Sqlite`.)
2. Run with `dotnet run --project ValorantApp` or under a debugger (`Development` is the default; attaching
   a debugger also disables the poll watchdog timeout so breakpoints don't trigger a restart).
3. The SQLite DB is created in the working directory (`bin/Debug/net8.0/`) if missing. Add yourself
   with `/addme` and map a channel with `/addchannel` in the dev server.
4. To reproduce prod behavior, use a copy of a prod DB backup in the output folder.

Cloud agents and CI can `dotnet build` and `dotnet test` with no secrets (tests mock HTTP), but
can't run the bot.

### Local container check (dev PC)
Runs the real image against the **dev** bot. `python -I tools/agent/smoke_container.py` does all of the steps below and tears down (exit 3 INCOMPLETE if an env file or key is missing). Use it for changes to the Dockerfile, `compose.yaml`, metrics or `monitoring/`. One-time: copy
`deploy/valorantapp.env.example` to `valorantapp.env` in the repo root (gitignored) with the dev Discord token and a Henrik key, and create
`monitoring/.env` (gitignored) with `MONITORING_USER=1000:1000`, `GRAFANA_ADMIN_PASSWORD=<anything local>`.
```bash
docker build -t ghcr.io/haiethan1/valorantapp:dev .
VALORANTAPP_TAG=dev VALORANTAPP_ENV=Development docker compose up -d     # bot first
(cd monitoring && docker compose up -d)                                    # Grafana on http://localhost:3002
docker compose logs -f                                                     # expect Development, Discord connected, "Poll tick finished"
(cd monitoring && docker compose down) && docker compose down             # tear down, bot last (it owns the network)
```
Never use prod secrets or `VALORANTAPP_ENV=Production` here (two bots double-post). Automating this check: #233.

## Logs
Console output, including the app log (not the API log), goes to `docker compose logs`. In `<nas-app-dir>/data`: `logs.txt` (app) and `apilogs.txt`
(HenrikDev HTTP), rolling at 10 MB (`logs_001.txt`, …), with 5 `logs.txt` files and 10 `apilogs.txt` files kept. The owner copies them to
`<logs-dir>` with `scp -O`.

## Backups
- SQLite (k3d/Kubernetes): [`deploy/k8s/cronjobs/backup/`](../deploy/k8s/cronjobs/backup/README.md) defines the `db-backup` `CronJob` (daily 04:00 UTC in namespace `shamebot`). It takes an online `sqlite3 .backup` snapshot from `bot-data-pvc` to `bot-backups-pvc` (node path `/var/lib/shamebot/backups`, bind-mounted from `<backup-dir>` by `deploy/k3d/create-nas.sh <data-dir> <backup-dir>`), runs `PRAGMA integrity_check`, prunes snapshots older than 14 days, and optionally copies snapshots off-box with `rclone` when the `backup-offsite` Secret is present. Staleness and failures are tracked via `kube-state-metrics` (`kube_cronjob_status_last_successful_time`, `kube_job_status_failed`). See that README for manual backup and restore steps.
- SQLite (Docker Compose on the NAS): manual, no schedule (#194). On the NAS: `sudo docker compose stop`; on the PC: `scp -O <nas-ssh>:<nas-app-dir>/data/myDatabase.db <backup-dir>/DB/<date>.db`; on the NAS: `sudo docker compose start`. **There is now no automatic off-device copy of the SQLite database.**
- Releases: every one is an image on GHCR tagged with its commit SHA. Old Pi builds are in `<backup-dir>/releaseFiles/<date>/`. After credential rotation, release backups from before #141 hold dead tokens and cannot log in.
- SQL Server: **none** (removed from the bot in #195; legacy data lives only in the NAS Docker volumes).
- `<backup-dir>` also holds owner artifacts: year-end stats scripts, a post-match-analysis
  design diagram, and an embed prototype.
