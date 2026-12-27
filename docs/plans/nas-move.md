# Plan: run the bot in Docker on the NAS (#77)

**Status:** done, prod runs on the NAS since 2026-12-14 (#217). Operations: [hosting.md](../hosting.md). Phase 0 of [k8s-architecture.md](k8s-architecture.md).

## What ships
- `Dockerfile` (built for the target arch; the published image is linux-x64 because CI runs on x64; the NAS is x86-64, and the Pi stays on systemd as the rollback).
- `.github/workflows/publish.yml`: each push to `main` publishes `ghcr.io/haiethan1/valorantapp` (`latest` and the commit SHA).
  The NAS pulls it, like TeslaMate; no repo clone there.
- `compose.yaml`: one container, secrets in `valorantapp.env`, database and logs in `data/` (a local NAS disk, never SMB/NFS).
- The binary is in `/app`, the working directory is the `/data` volume. The container runs as UID 1654 unless `VALORANTAPP_USER` is set (needed on the NAS: UGOS ACLs deny 1654).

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
1. On the NAS: a folder with `compose.yaml`, `valorantapp.env` (`chmod 600`, prod values), `.env` (`VALORANTAPP_USER=<uid>:<gid>` from `id`) and `data/` owned by that user. Run `docker compose pull`. Do not start it.
2. On the Pi: `sudo systemctl disable --now valorantapp`, then `pgrep -af ValorantApp` prints nothing. *Disable*, not just stop,
   or a Pi reboot starts a second bot. Also `sudo systemctl disable --now valdigest.timer`.
3. Copy the Pi's `myDatabase.db` to `<backup-dir>` and into the NAS `data/` folder (owned by the `VALORANTAPP_USER` user).
4. On the NAS: `docker compose up -d`. Check `docker compose logs -f`: `prod`, connected, first poll; then `/mmr`.

## Updating and rollback
The NAS follows `latest` (owner decision, 2026-12-14): `docker compose pull && docker compose up -d`.
Roll back a release: pin the previous SHA with `VALORANTAPP_TAG` in `.env`.

Back to the Pi:
Stop whichever NAS bot is running (k3d: `kubectl -n shamebot scale deployment/bot --replicas=0` and wait for the pod to go; Compose: `docker compose down`), copy `data/myDatabase.db` **back to the Pi** (the old copy would re-post every match played
since), then `sudo systemctl enable --now valorantapp`.

## After it has run clean
Done: `docs/hosting.md` updated, `deploy-pi` replaced by `deploy-nas`. Automatic backups are #194.
