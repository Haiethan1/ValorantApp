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
1. **Release:** unless a `develop` → `main` PR is already open, **open it yourself** with `gh pr create --base main --head develop` (title `Release: <summary>`; body = batch summary from `git log main..develop`, the extras below, and the QA done). Never merge it, never use `--admin`: the user merges. Releases are batches of merged issues, not one per issue; if it is unclear that the batch is complete, ask before opening. Check what it needs beyond a new image:
   `deploy/` changes (`deploy/k8s/`, `tools/digest/` or `deploy/digest/`), new `db/sqlite/` scripts, new variables in `deploy/valorantapp.env.example`.
2. Wait for the "Publish image" run on `main` to pass (`gh run list --workflow publish.yml`). Note the SHA.
3. **Back up the DB** (user, see `deploy/k8s/cronjobs/backup/README.md` and `docs/hosting.md#backups`):
   `kubectl -n shamebot create job --from=cronjob/db-backup db-backup-manual-$(date -u +%Y%m%d%H%M%S)` and wait for it to complete. Note the previous release SHA for rollback.
4. Apply the extras from step 1 (all user on NAS, PC for `scp`):
   - Manifest changes: re-copy `deploy/` to `<nas-app-dir>/` (`scp -O -r deploy <nas-ssh>:<nas-app-dir>/`) and `kubectl apply -k deploy/k8s/overlays/nas`. The overlay doesn't include `deploy/k8s/cronjobs/*` or `deploy/k8s/monitoring`: `kubectl apply -k` each one that changed.
   - Digest changes (`tools/digest/` or `deploy/digest/`): the NAS has no clone, so from a `main` checkout copy them to the same relative paths (NAS: `mkdir -p <nas-app-dir>/tools`; PC: `scp -O -r tools/digest <nas-ssh>:<nas-app-dir>/tools/` and `scp -O -r deploy <nas-ssh>:<nas-app-dir>/`), then in `<nas-app-dir>` build and `k3d image import` per `deploy/k8s/cronjobs/digest/README.md` (cluster `shamebot`).
   - Migrations (`db/sqlite/` scripts): scale `deployment/bot` to 0 first (`kubectl -n shamebot scale deployment/bot --replicas=0`), apply scripts to `<nas-app-dir>/data/myDatabase.db`, then scale back to 1 (or let `apply -k` / rollout start it).
   - Env vars: update `<nas-app-dir>/valorantapp.env` and re-create Secret `valorantapp-secrets`.
5. **Update** (user, on the NAS; after an earlier rollback with `set image`, run `kubectl apply -k deploy/k8s/overlays/nas` first, or the pinned SHA stays): `kubectl -n shamebot rollout restart deployment/bot`, then `kubectl -n shamebot rollout status deployment/bot` and `kubectl -n shamebot logs -f deployment/bot`.
6. Confirm `prod`, Discord connected, commands registered, a `Poll tick finished` line with players polled, no errors.
7. Report the deployed SHA and where the backup is.

## Rollback
- **Code rollback:** `kubectl -n shamebot set image deployment/bot bot=ghcr.io/haiethan1/valorantapp:<sha>` (note: a later `kubectl apply -k` puts `:latest` back).
- **DB restore:** if a migration ran, restore the backup per `deploy/k8s/cronjobs/backup/README.md`.
- **Fallback to Docker Compose** (same `data/` dir, no DB copy needed): `kubectl -n shamebot scale deployment/bot --replicas=0`, wait for the pod to terminate, then `docker compose up -d` in `<nas-app-dir>`. To go back to the Pi: `docs/plans/nas-move.md`.
