# Plan: run the bot in Docker on the NAS (#77)

**Status:** image, publish workflow and compose file written; nothing published, NAS not touched. Phase 0 of [k8s-architecture.md](k8s-architecture.md).

## What ships
- `Dockerfile` (linux-x64 only: the NAS is x86-64; the Pi stays on systemd as the rollback).
- `.github/workflows/publish.yml`: each push to `main` publishes `ghcr.io/haiethan1/valorantapp` (`latest` and the commit SHA).
  The NAS pulls it, like TeslaMate; no repo clone there.
- `compose.yaml`: one container, secrets in `valorantapp.env`, database and logs in `data/` (a local NAS disk, never SMB/NFS).
- The binary is in `/app`, the working directory is the `/data` volume. The container runs as UID 1654.

## Decided
- UGOS takes a compose file and SSH is enabled. Copy only `compose.yaml` to the NAS.
- `compose.yaml` matches the Pi: `TZ=America/New_York`, `LANG=en_US.UTF-8`.
- The daily digest (`valdigest` on the Pi) is turned off at cutover. No prod health report (#181) until #203/#176.
- No auto-updaters (Watchtower etc.): deploys are owner-triggered.

## Try it on the dev PC
Put the **dev** token and Henrik key in a `valorantapp.env` (format: `deploy/valorantapp.env.example`, git-ignored) and delete
its `VALORANTAPP_ENV=Production` line. Then:
```bash
docker build -t ghcr.io/haiethan1/valorantapp:dev .
VALORANTAPP_TAG=dev VALORANTAPP_ENV=Development docker compose up
```
Check `dev` in the startup log (the console, or `data/logs.txt`), then `/devdeletematch` to drive a recap through.

## Cutover
Only one bot may run at any time.
1. On the NAS: a folder with `compose.yaml`, `valorantapp.env` (`chmod 600`, prod values), `.env` containing
   `VALORANTAPP_TAG=<release commit SHA>`, and `data/` (`sudo chown 1654:1654 data`). Run `docker compose pull`. Do not start it.
2. On the Pi: `sudo systemctl disable --now valorantapp`, then `pgrep -af ValorantApp` prints nothing. *Disable*, not just stop,
   or a Pi reboot starts a second bot. Also `sudo systemctl disable --now valdigest.timer`.
3. Copy the Pi's `myDatabase.db` to `<backup-dir>` and into the NAS `data/` folder (owned by 1654).
4. On the NAS: `docker compose up -d`. Check `docker compose logs -f`: `prod`, connected, first poll; then `/mmr`.

## Updating and rollback
Update: set `VALORANTAPP_TAG` to the new SHA, `docker compose pull && docker compose up -d`. Roll back a release: the previous SHA.

Back to the Pi:
`docker compose down` on the NAS, copy `data/myDatabase.db` **back to the Pi** (the old copy would re-post every match played
since), then `sudo systemctl enable --now valorantapp`.

## After it has run clean
Update `docs/hosting.md` and replace the `deploy-pi` skill. Automatic backups are #194.
