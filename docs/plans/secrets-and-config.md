# Plan: secrets & configuration redesign

**Status:** design approved by the owner 2026-12-10; code implemented on branch `VAL-141`, pending the owner's rollout steps. Tracked in [issue #141](https://github.com/Haiethan1/ValorantApp/issues/141).
Reviewed 2026-12-10 by an Opus agent and a Gemini agent; their findings are folded in below. The follow-up
that deletes `App.config` and the old secret copies is tracked separately (see "Follow-up").

## Problem
- Secrets (bot tokens, HenrikDev key) live in `ValorantApp/App.config`. It's committed with blank values and
  kept out of commits locally via `git update-index --assume-unchanged`. That's fragile, and it puts secrets
  inside the working tree where tools and agents can read them.
- The build copies App.config to `ValorantApp.dll.config`, so **secrets ship with every deploy**
  (`scp -r ValorantApp*` overwrites the Pi's config) and end up in local release backups.
- Dev vs prod is chosen by `Debugger.IsAttached`, so `dotnet run` silently uses **prod** credentials.
- Git history is clean: every committed revision of App.config has blank values (checked 2026-12-10).
  Rotation is still needed because of the local copies and release backups.

## Design
Replace `System.Configuration.ConfigurationManager` + `App.config` with `Microsoft.Extensions.Configuration`
(later layers win):

| Layer | Contents | In git |
|---|---|---|
| Defaults in code | SQLite path, HenrikDev base URL (`AppOptions.DefaultHenrikBaseUrl` exists) | yes |
| Dev: `dotnet user-secrets` | dev bot token, Henrik key | no (user profile) |
| Environment variables, `VALORANTAPP_` prefix | prod secrets, `VALORANTAPP_ENV` | no |

No `appsettings.json`: the only non-secret values are two defaults, and a loose JSON file would need copying
on code-only deploys. Add one later if non-secret values grow.

- Prod source: a `chmod 600` systemd `EnvironmentFile`, owned by the app user (systemd reads it as root; the nohup fallback sources it as the app user), on the **root filesystem** (not the automounted drive),
  e.g. `/etc/valorantapp/env`. Kubernetes later supplies the same variables from a Secret via `envFrom` (#177).
  EnvironmentFile lines have no `export`, quotes or spaces around `=`.
- Keys: `Discord:BotToken`, `Henrik:ApiKey`, `ConnectionStrings:Sqlite` (env form `VALORANTAPP_Discord__BotToken`).
  `DevelopBotToken` and `DatabaseDev`/`DatabaseProd` go away. SQL Server keys are not needed (#175, #195).
- **Environment:** `VALORANTAPP_ENV` = `Development` (default when unset) or `Production`. Read it one way only
  (not both raw and through config).
- **The unit file sets it:** `Environment=VALORANTAPP_ENV=Production` goes in `deploy/valorantapp.service`,
  next to `EnvironmentFile=`, not only in the secrets file. Otherwise a secrets file with the prod token but
  no ENV line would start the prod bot as Development and register `/devdeletematch` on prod.
- Static `AppConfig` built once in `Main`. Fits the static DAOs, no DI refactor. `BuildServices` must still work
  without `Main` (`AppStartupTests.cs:161` calls it directly).
- User-secrets are only loaded when the environment is Development.
- Scope: config only, no Generic Host move.

### Which `Debugger.IsAttached` uses change
- `Program.cs:210` (version log), `:215` (token choice), `:301` and `DiscordBotSlashCommands.cs:118`
  (dev-only `/devdeletematch`) become `AppConfig.IsProduction`.
- **`BaseValorantProgram.cs:1188` stays.** It stops the poll watchdog exiting while you're paused at a
  breakpoint. That is about the debugger, not the environment; tying it to Development would hang a
  misconfigured Pi instead of restarting it.
- `DbSettings.cs:36` (SQL Server by environment) is deleted, not ported.

### Fail fast
- Required keys: `Discord:BotToken`, `Henrik:ApiKey`. Log key names only, never values.
- Empty or whitespace counts as missing (`ConfigurationManager` returned blank App.config values; an
  EnvironmentFile line `KEY=` gives `""`).
- Skipped in test mode (CI, `replay.py:161`, `OutOfProcessE2ETests` run with no secrets).
- Runs before `DbSettings.Sqlite` is first read (`Program.cs:44`, `ITable.CreateTables`).

### Test-only switches
`AppOptions` throws today when a test-only variable is set without `VALORANTAPP_TESTMODE=1`
(`AppOptions.cs:65-76`, pinned by `AppStartupTests.cs:50-60`). New rule: with `VALORANTAPP_ENV=Production`, any
test-mode variable (including `TESTMODE` itself) makes startup **refuse**, not get ignored. Unit-tested.

## Code PR checklist
- Config layer, `AppConfig`, unit tests (env parsing, missing key lists names but not values, default is
  Development, Production rejects test variables, empty values count as missing).
- **Stop `ValorantApp.dll.config` shipping in this PR**, not the follow-up: remove App.config from the build
  output (or exclude it in the deploy-pi glob). Otherwise the `scp -r ValorantApp*` glob still matches it.
- `deploy/valorantapp.service`: add `Environment=` and `EnvironmentFile=`. Template for the env file in the repo.
- deploy-pi skill and `docs/hosting.md`: stop copying any config file. The nohup start and rollback paths must
  load the env file (`set -a; . <envfile>; set +a`).
- `RealDiscordSmokeTests` keeps its own `VALORANTAPP_SMOKE_BOT_TOKEN`. Reading user-secrets from the test
  assembly would break the rule that tests never read secrets (`docs/testing.md`).
- Remove `using System.Configuration;` from `HenrikApiTests.cs:5`; drop the package from `ValorantApp.csproj`.
- `DbSettingsTests.AppConfig_IsNotCopiedIntoTestOutput` would pass without testing anything, so the test csproj no longer
  excludes `.dll.config` from the app's related files: the test now fails if the app build ever produces one again.
- `log_sites.json` needed no regeneration (the log template is unchanged); no `json` regex change in `verify.py`, since there is no appsettings file.
- Docs: `AGENTS.md`, `README.md`, `docs/hosting.md`, `docs/testing.md`, `.claude/skills/deploy-pi`.
- Confirm `valdigest` doesn't read App.config (the reviews found it uses its own token file).

## Rollout (order matters)
1. Code PR merged to `develop`.
2. Dev machine, owner: with **no** secrets set, run plain `dotnet run` and confirm it refuses to start. Then
   `dotnet user-secrets set` the two dev values and run on the dev bot.
3. Pi, owner, before deploying: create the EnvironmentFile and add `EnvironmentFile=` and
   `Environment=VALORANTAPP_ENV=Production` to the unit, then `systemctl daemon-reload`. Harmless to the
   old build. Deploying first makes the new build exit at startup and systemd restart-loop.
4. Deploy with `/deploy-pi`. Logs must show Production and the bot must connect.
5. Only then rotate the Discord tokens (dev and prod) and the Henrik key. The previous release folder holds the
   old tokens, so rotating earlier would leave rollback with a dead token. After rotation, release backups
   before the new build cannot log in; rollback targets are only builds from this change on.
6. Follow-up issue: delete old copies and `App.config`.

Values never pass through an agent: the owner types them; an agent writes only the template and key names.

## Follow-up
Separate issue (#212): delete `App.config`, the local git hooks that restore it, `App.config.temp` copies, old
`ValorantApp.dll.config` files in release backups and on the Pi, and the `ConfigurationManager` package.
Depends on the code PR being deployed and credentials rotated.

## Decisions (owner, 2026-12-10)
1. Default environment when unset: `Development`.
2. Rotate credentials after the deploy is proven.
3. Variable name `VALORANTAPP_ENV`.
4. One code PR plus the follow-up issue/PR above.
Earlier (2026-12-09): prod secrets via systemd `EnvironmentFile`; config only, no Generic Host.
