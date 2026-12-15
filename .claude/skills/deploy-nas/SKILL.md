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
1. **Release:** `develop` → `main` PR, merged by the user. Releases are batches of merged issues, not one per issue; ask what's on `develop` (`git log main..develop`) and summarize it for the PR. Check what it needs beyond a new image:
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
