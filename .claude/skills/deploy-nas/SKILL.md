---
name: deploy-nas
description: Release ValorantApp and update the production bot in k3d on the NAS. User-triggered only.
disable-model-invocation: true
---

# Deploy to production (NAS)

Production is live for real users. **Only run this when the user explicitly asks to deploy.**
Background and commands: `docs/hosting.md` ("Production on the NAS").

- Read `docs/hosting.local.md` for the `<placeholders>`. If it doesn't exist, stop: deploying isn't possible from here.
- **You have no access to the NAS.** The user runs every NAS command. Give them one step at a time and wait for the output.

## Steps
0. **Local QA** (dev bot, before the user merges the release PR). Stop any local dev bot first (`k3d cluster stop shamebot-dev`, compose, `dotnet run`): one token, one bot.
   - Run `python -I tools/agent/smoke_container.py`.
   - Run `./deploy/k3d/rehearse-full.sh <path-to-secrets.env>` for the full local k3d rehearsal (bot, monitoring, backup, and digest `--dry-run`).
   - Then `k3d cluster stop shamebot-dev`: its dev bot keeps running, and the next step starts another.
   - Give the user a checklist of the batch's visible changes. To try recaps and reports, run the dev bot with `VALORANTAPP_Outbox__Enabled=true`,
     then `/devdeletematch` (re-posts a recap) and `/devdailyreport days:N` (runs the report now). Also repeat with `VALORANTAPP_Outbox__Enabled=false`.
1. **Release:** unless a `develop` → `main` PR is already open, **open it yourself** with `gh pr create --base main --head develop` (title `Release: <summary>`; body = batch summary from `git log main..develop`, every `## Check before release` section from the merged PRs, the extras below, and the QA done). Never merge it, never use `--admin`: the user merges. Releases are batches of merged issues, not one per issue; if it is unclear that the batch is complete, ask before opening. Check what it needs beyond a new image:
   `compose.yaml` changes (re-copy it: it is the fallback), `deploy/` changes (`deploy/k8s/`, `tools/digest/` or `deploy/digest/`), new `db/sqlite/` scripts, new variables in `deploy/valorantapp.env.example`.
2. **Before the user merges** (the bot runs `:latest` with `imagePullPolicy: Always`, so once the image publishes, any restart or NAS reboot runs the new code):
   - Back up the DB (user): `kubectl -n shamebot create job --from=cronjob/db-backup db-backup-manual-$(date -u +%Y%m%d%H%M%S)`, wait for it, then copy that file in `<nas-backup-dir>` to `myDatabase-<date>-predeploy.db` (the 04:00 UTC job reuses the date name; the `myDatabase-*` prefix keeps it pruned).
   - Note the full 40-character SHA of the release running now, for rollback (`git rev-parse origin/main` before the merge; images are not tagged with short SHAs).
   - A `db/sqlite/` script that only adds a column the app also adds at startup (`EnsureColumns`) needs no run: skip it. If the batch adds any other script, stop the bot now: `kubectl -n shamebot scale deployment/bot --replicas=0`, then `kubectl -n shamebot wait --for=delete pod -l app=bot --timeout=60s`.
3. After the merge, wait for the "Publish image" run on `main` to pass (`gh run list --workflow publish.yml`). Note the SHA.
4. **Always, even with no extras:** check `docker ps --filter name=valorantapp` is empty (if not, after a Compose fallback: `docker compose stop bot`, `docker compose rm -f bot`), because every `apply` or scale-up starts the k3d bot. Then apply the extras from step 1, in this order (user), copying files from a checkout of the released `main` commit.
   - Migrations (bot already at 0): `scp -O` `data/myDatabase.db` to the PC (keep a copy), apply those scripts (not the app-added columns from step 2) in filename order with `sqlite3`, copy it back over the same file, `rm -f` any leftover `data/myDatabase.db-journal`, check it is still owned `999:10`.
   - Env vars: update `<nas-app-dir>/valorantapp.env`, then `kubectl -n shamebot create secret generic valorantapp-secrets --from-env-file=<nas-app-dir>/valorantapp.env --dry-run=client -o yaml | kubectl apply -f -`.
   - Changed files under `deploy/` or `tools/digest/`: copy them first, as below. The NAS has no clone.
     PC (Git Bash only: `cmd` splits the single-quoted command and PowerShell corrupts binary pipes): `git -c core.autocrlf=false -c core.eol=lf archive <released-sha> deploy tools/digest | ssh <nas-ssh> 'cd <nas-app-dir> && tar -xf -'`.
     Don't copy folders with `scp -O` and a `C:\...` path: it creates a remote folder named after the whole path and reports success.
   - **Check the copy before any `build` or `apply`.** For one or two files the batch changed, run `MSYS_NO_PATHCONV=1 git cat-file blob <released-sha>:<path> | sha256sum` yourself, have the user run `sha256sum <path>` in `<nas-app-dir>`, and compare.
   - Manifest changes: `kubectl apply -k deploy/k8s/overlays/nas`. The overlay doesn't include `deploy/k8s/cronjobs/*` or `deploy/k8s/monitoring`: `apply -k` each one that changed (monitoring only once `kube-prometheus-stack` is installed, see its README).
   - Digest changes (`tools/digest/` or `deploy/digest/`): after the copy, in `<nas-app-dir>` build and `k3d image import` per `deploy/k8s/cronjobs/digest/README.md` (cluster `shamebot`).
5. **Update** (user): `kubectl -n shamebot scale deployment/bot --replicas=1`, then `kubectl -n shamebot rollout restart deployment/bot`, `kubectl -n shamebot rollout status deployment/bot` and `kubectl -n shamebot logs -f deployment/bot`. After an earlier `set image` rollback, run `kubectl apply -k deploy/k8s/overlays/nas` first, or the pinned SHA stays.
6. Confirm `prod`, Discord connected, commands registered, a `Poll tick finished` line with players polled, no errors.
7. Report the released SHA and where the backup is.

## Daily report CronJob
It runs `:latest` against the live database, separately from the bot.
- **Install** (first time, or after it changes) only once the new image is published: `kubectl apply -k deploy/k8s/cronjobs/daily-report`.
- **Whenever you stop the bot** (migration, restore, rollback, Compose fallback), suspend it too: `kubectl -n shamebot patch cronjob daily-report -p '{"spec":{"suspend":true}}'`. Resume when the bot is back on the current release: `kubectl -n shamebot patch cronjob daily-report -p '{"spec":{"suspend":false}}'`.
- Before `main` is reverted to a release without this job, suspend it: that image ignores `daily-report` and would start a second full bot.

## Rollback
- **If a migration ran:** scale to 0, set the old image, restore the `-predeploy` backup (steps 1-3 of the restore procedure in `deploy/k8s/cronjobs/backup/README.md`), then scale to 1. Matches played since the backup get posted again.
- **Code:** `kubectl -n shamebot set image deployment/bot bot=ghcr.io/haiethan1/valorantapp:<sha>`. A later `kubectl apply -k` puts `:latest` back.
- **Fallback to Docker Compose** (untested on the NAS; same `data/` dir, no DB copy needed): `kubectl -n shamebot scale deployment/bot --replicas=0`, `kubectl -n shamebot wait --for=delete pod -l app=bot --timeout=60s`, set `VALORANTAPP_TAG=<known-good SHA>` in `<nas-app-dir>/.env`, then `docker compose pull && docker compose up -d`. To go back to the Pi: `docs/plans/nas-move.md`.
