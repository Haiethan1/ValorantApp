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
| Raspberry Pi 4B (2 GB), headless | `<pi-host>` | **Production bot.** App runs from `<app-dir>` on an external drive |
| UGREEN NAS (UGOS) | `<nas-host>` | SQL Server 2022 (`mcr.microsoft.com/mssql/server:2022-latest`): two standalone Docker containers (dev `<sql-dev-container>`:`<sql-dev-port>`, prod `<sql-prod-container>`:`<sql-prod-port>`), managed in the UGOS Docker UI. No compose file. Volume mappings aren't recorded. Unused by the bot since #175 (`SqlServerEnabled` defaults to `false`) |

### How the bot runs on the Pi
Since 2026-12-03 the bot runs as the systemd service `valorantapp` (see below). It starts at boot and restarts after a crash.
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
After this, use `sudo systemctl stop|start|restart valorantapp` in place of the `nohup`/`pkill` commands above and in the `deploy-pi` skill
(the skill handles both: it checks whether the unit is enabled). Rollback: `sudo systemctl disable --now valorantapp`, then start with `nohup` after loading `<env-file>` (`set -a; . <env-file>; set +a`).

### Daily prod digest
`tools/digest/post.py` runs on the Pi at 12:00 UTC (units `deploy/valdigest.service` + `.timer`) and comments on the locked
"Prod health" issue (#181). It reads logs and the DB read-only. GitHub doesn't notify you about your own token's comments.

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

## Environments
| | Dev | Prod |
|---|---|---|
| Selected when | `VALORANTAPP_ENV=Development` (or unset) | `VALORANTAPP_ENV=Production` (set in `deploy/valorantapp.service`) |
| Discord bot | `Discord:BotToken` via `dotnet user-secrets` (private test server) | `VALORANTAPP_Discord__BotToken` via `<env-file>` (live friend-group servers) |
| HenrikDev key | `Henrik:ApiKey` via `dotnet user-secrets` | `VALORANTAPP_Henrik__ApiKey` via `<env-file>` |
| SQLite | `myDatabase.db` in the local build output folder (or `ConnectionStrings:Sqlite`) | `<app-dir>/myDatabase.db` |
| SQL Server | Disabled by default (`SqlServerEnabled = false`, #175) | Disabled by default (`SqlServerEnabled = false`, #175) |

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

## Deploy to production (manual, owner only)
The procedure, with concrete commands, is the `deploy-pi` skill. Overview:
1. Check out the release commit (normally `main`). Confirm the Pi has `<env-file>` (`chmod 600`, e.g. `/etc/valorantapp/env`)
   and `valorantapp.service` has `EnvironmentFile=` and `Environment=VALORANTAPP_ENV=Production` (if changed, `sudo systemctl daemon-reload`).
2. `dotnet publish ValorantApp -p:PublishProfile=FolderProfile`. Output goes to
   `ValorantApp/bin/Release/net8.0/publish/linux-arm64/` (self-contained, so the Pi doesn't need .NET).
   The build no longer copies `App.config` to `ValorantApp.dll.config`.
3. Back up the release folder and the prod `myDatabase.db` to `<backup-dir>`.
4. Stop the bot on the Pi.
5. `scp` the files to `<app-dir>`, excluding any `*.config` files: everything for dependency/runtime changes,
   `ValorantApp*` (excluding `*.config`) only for code-only changes.
6. Apply any new `db/` migration scripts (see [data-model.md](data-model.md#migrations)).
7. Start the bot and `tail -f logs.txt` until you see a clean startup (`prod` in logs) and the first poll (~1 min).

## Docker (NAS, not live yet)
`Dockerfile` and `compose.yaml` run the bot in one container. Plan, cutover and rollback: [plans/nas-move.md](plans/nas-move.md).

## Logs
Console output, including the app log (not the API log), goes to the journal (`journalctl -u valorantapp`; `nohup.out` before 2026-12-03)
or `docker compose logs`. In `<app-dir>`: `logs.txt` (app) and `apilogs.txt`
(HenrikDev HTTP), rolling at 10 MB (`logs_001.txt`, …), with 5 `logs.txt` files and 10 `apilogs.txt` files kept. The owner copies them to
`<logs-dir>` with scp.

## Backups
- SQLite: manual copy of `<app-dir>/myDatabase.db` to `<backup-dir>/DB/<date>.db`. No schedule. **There is now no automatic off-device copy of the SQLite database** (SQL Server dual-writes are disabled by default).
- Release binaries: copied to `<backup-dir>/releaseFiles/<date>/` before each deploy. After credential rotation, release backups from before #141 hold dead tokens and cannot log in.
- SQL Server: **none** (disabled by default since #175; legacy data lives only in the NAS Docker volumes).
- `<backup-dir>` also holds owner artifacts: year-end stats scripts, a post-match-analysis
  design diagram, and an embed prototype.
