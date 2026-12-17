---
name: deploy-nas
description: Release ValorantApp and update the production Docker container on the NAS. User-triggered only.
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
     then `/devdeletematch` (re-posts a recap) and `/devdailyreport days:N` (runs the report now). Also repeat with the flag off, which is prod's default.
1. **Release:** unless a `develop` → `main` PR is already open, **open it yourself** with `gh pr create --base main --head develop` (title `Release: <summary>`; body = batch summary from `git log main..develop`, the extras below, and the QA done). Never merge it, never use `--admin`: the user merges. Releases are batches of merged issues, not one per issue; if it is unclear that the batch is complete, ask before opening. Check what it needs beyond a new image:
   `compose.yaml` changes, new `db/sqlite/` scripts, new variables in `deploy/valorantapp.env.example`.
2. Wait for the "Publish image" run on `main` to pass (`gh run list --workflow publish.yml`). Note the SHA.
3. **Back up the DB** (user, see docs/hosting.md#backups). Note the previous release SHA for rollback.
4. Apply the extras from step 1 (re-copy `compose.yaml`, migrations with the bot stopped, env file).
5. **Update** (user, in `<nas-app-dir>`): `sudo docker compose pull && sudo docker compose up -d`, then `sudo docker compose logs -f`.
6. Confirm `prod`, Discord connected, commands registered, a `Poll tick finished` line with players polled, no errors.
7. Report the deployed SHA and where the backup is.

## Rollback
Put `VALORANTAPP_TAG=<previous SHA>` in `.env` on the NAS (keep the `VALORANTAPP_USER` line), pull and `up -d`.
Restore the DB backup if a migration ran. To go back to the Pi: `docs/plans/nas-move.md`.
