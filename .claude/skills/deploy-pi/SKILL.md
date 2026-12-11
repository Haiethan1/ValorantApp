---
name: deploy-pi
description: Publish ValorantApp and deploy it to the production Raspberry Pi. User-triggered only.
disable-model-invocation: true
---

# Deploy to the production Raspberry Pi

Production is live for real users. **Only run this when the user explicitly asks to deploy**, and
confirm before each step that touches the Pi (stop, copy, migrate, start).
Background: `docs/hosting.md`.

## Before anything
- Read `docs/hosting.local.md` and substitute its values for the `<placeholders>` below.
  **If that file doesn't exist, stop.** You're not on the owner's machine, and deploying isn't
  possible from here.
- **You have no access to the Pi.** The user runs every Pi-side command. Give exact commands one step
  at a time and wait for confirmation or pasted output. Local steps (publish, backup copy) you may
  run once the user approves the deploy.

## Preconditions
- On the release commit (normally `main` after merging `develop`), with `git status` clean.
- `dotnet build` and `dotnet test` pass (except known failures listed in `docs/backlog.md`).
- **Pre-deploy Pi check** (user runs): confirm the Pi has `<env-file>` (e.g. `/etc/valorantapp/env`, `chmod 600`)
  and the systemd unit has `EnvironmentFile=` and `Environment=VALORANTAPP_ENV=Production`. If not, **stop**
  and give the user the exact steps to create `<env-file>` from `deploy/valorantapp.env.example`, update the unit,
  and run `sudo systemctl daemon-reload` before deploying (deploying first makes the new build exit at startup and
  systemd restart-loop).

## Steps
1. **Publish:** `dotnet publish ValorantApp -p:PublishProfile=FolderProfile`
   → `ValorantApp/bin/Release/net8.0/publish/linux-arm64/`.
2. **Back up the release** locally: copy the publish folder to `<backup-dir>/releaseFiles/<mon_dd_yyyy>/`.
3. **Back up the prod DB** (user runs): `scp <pi-host>:<app-dir>/myDatabase.db <backup-dir>/DB/<mon_dd_yyyy>.db`.
4. **Stop the bot** (user runs): `ssh <pi-host>`, then check `systemctl is-enabled valorantapp`.
   `enabled` → `sudo systemctl stop valorantapp`. Anything else (unit not installed yet) → `pkill -f ./ValorantApp`.
   Either way, `pgrep -af ValorantApp` should then print nothing.
5. **Copy files** (user runs, from the publish folder). **No config file may be copied**: first check
   `ls *.config` in the publish folder prints nothing. The build no longer produces `ValorantApp.dll.config`, but `dotnet publish`
   doesn't clean the folder, so the first publish after #141 may still hold the old build's copy (with real tokens): delete
   that one stale file (`rm ValorantApp.dll.config`) or the whole publish folder. Any other `*.config`: stop and ask. Then:
   code-only change → `scp -r ValorantApp* <pi-host>:<app-dir>`;
   dependency/runtime/content changes → `scp -r * <pi-host>:<app-dir>`.
6. **Migrations** (only if the release includes new `db/sqlite/` scripts): copy them to
   `<release-scripts-dir>`, stop the bot, and apply in filename order with
   `sqlite3 <app-dir>/myDatabase.db < script.sql`.
7. **Start the bot** (user runs):
   - Unit installed: `sudo systemctl start valorantapp`.
   - Unit not installed yet: offer to install it now (docs/hosting.md#run-under-systemd-optional, steps 2-6; the bot is
     already stopped, so skip step 1). If the user declines, fall back to
     `cd <app-dir> && set -a && . <env-file> && set +a && VALORANTAPP_ENV=Production nohup ./ValorantApp &`.
   Then `tail -f <app-dir>/logs.txt` (and `journalctl -u valorantapp -f` under systemd) for a clean startup:
   confirm the startup log shows `prod`, Discord connected, commands registered, and first poll ~1 min later.
8. **Recopy the digest files** from the same commit (docs/hosting.md#daily-prod-digest, "Copy the files"), so its
   table of log messages matches the new binary.
9. Report what was deployed (commit SHA) and where the backups are.

## Rollback
Stop the bot (as in step 4), copy the previous release from `<backup-dir>/releaseFiles/<date>/` back to `<app-dir>`
(note: after credential rotation, release backups from before #141 hold dead tokens and cannot log in),
restore the DB backup if a migration ran, start the bot (as in step 7). Rolling back the systemd unit itself:
`sudo systemctl disable --now valorantapp`, then start with `nohup` after loading `<env-file>`
(`set -a; . <env-file>; set +a; VALORANTAPP_ENV=Production nohup ./ValorantApp &`).
