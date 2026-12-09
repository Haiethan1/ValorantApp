# Plan: secrets & configuration redesign

**Status:** proposed, not started. Tracked in [issue #141](https://github.com/Haiethan1/ValorantApp/issues/141).
Parked in Nov 2026 until the validation layer existed (it now does, see [../testing.md](../testing.md)); to be picked
up by the owner in a dedicated session. The issue lists where the code stands now (`DbSettings`, `AppOptions`, the
`BuildServices` / `RunBotAsync` config reads), which changed after this plan was written.

## Problem
- Secrets (bot tokens, HenrikDev key, SQL Server logins) live in `ValorantApp/App.config`. It's
  committed with blank values and kept out of commits locally via `git update-index --assume-unchanged`.
  That's fragile, and it puts secrets inside the working tree where tools and agents can read them.
- The build copies App.config to `ValorantApp.dll.config`, so **secrets ship with every deploy**
  (`scp -r *` overwrites the Pi's config) and end up in local release backups.
- Dev vs prod is chosen by `Debugger.IsAttached`, so `dotnet run` silently uses **prod** credentials.

## Proposed design
Replace `System.Configuration.ConfigurationManager` + `App.config` with
`Microsoft.Extensions.Configuration` layers (later overrides earlier):

| Layer | Contents | Location | In git |
|---|---|---|---|
| `appsettings.json` | non-secret defaults (SQLite path, HenrikDev base URL) | repo | yes |
| `appsettings.{Env}.json` | non-secret per-env values (SQL Server host:port) | repo | yes |
| Dev: `dotnet user-secrets` | dev bot token, Henrik key, dev SQL login | `%APPDATA%\Microsoft\UserSecrets\<id>\` | no |
| Prod: environment variables | prod bot token, Henrik key (`VALORANTAPP_Discord__BotToken`, ...) | Pi: a `chmod 600` systemd `EnvironmentFile` outside the app dir. Kubernetes (#177): a Secret via `envFrom`, same keys | no |

- `VALORANTAPP_ENV` = `Development` | `Production` replaces `Debugger.IsAttached`. Proposed default
  when unset: `Development`, so prod has to opt in. The systemd unit (`deploy/valorantapp.service`) sets
  `VALORANTAPP_ENV=Production` and loads the `EnvironmentFile`.
- One key per secret, with the environment deciding the source: `Discord:BotToken`, `Henrik:ApiKey`,
  `ConnectionStrings:Sqlite`. This drops `DevelopBotToken` and `DatabaseDev`/`DatabaseProd`. No SQL Server keys:
  it is off (#175) and its code goes in #195.
- Fail fast at startup if a required key is missing. Log the key name, never the value.
- A static `AppConfig` built once in `Main`. It fits the static DAO design without a DI refactor.

### Code touchpoints (as of Nov 2026)
- `Program.cs:30` SQLite connection string, `:70` HenrikToken header, `:105` bot token
- `Database/Extensions/BaseTable.cs:8-9` SQLite + SQL Server connection strings
- `ValorantApp.csproj`: add `Microsoft.Extensions.Configuration.{Json,EnvironmentVariables,UserSecrets}`
  (9.0.x, matching existing `Microsoft.Extensions.*`), add `UserSecretsId`, copy `appsettings*.json` to output,
  remove `System.Configuration.ConfigurationManager` + `App.config`
- Docs: `AGENTS.md`, `README.md`, `docs/hosting.md`, `.claude/skills/deploy-pi`

## Migration (one time)
1. Dev: `git update-index --no-assume-unchanged ValorantApp/App.config`. The owner runs
   `dotnet user-secrets set ...` for each key (values never pass through an agent), then App.config
   is deleted.
2. Pi: the owner creates the `EnvironmentFile` from a template, adds `Environment=VALORANTAPP_ENV=Production` and
   `EnvironmentFile=` to the systemd unit, deploys the new build once, and deletes the old `ValorantApp.dll.config`.
3. Clean old secret copies out of local backups (`<backup-dir>/releaseFiles/*/ValorantApp.dll.config`,
   any `App.config.temp` copies in `<backup-dir>` and `ValorantApp/`).
4. **Rotate all credentials** while re-entering them: Discord bot tokens (dev + prod) and the HenrikDev key.
   Do it once here; the Kubernetes Secret later reuses the same keys, so nothing is redone.

## Open decisions
1. Default env when `VALORANTAPP_ENV` is unset: `Development` (proposed) vs refuse to start.
2. ~~Prod secrets: JSON file vs env vars~~ **Decided 2026-12-09: env vars via a systemd `EnvironmentFile`**, so the move to Kubernetes (#177) only changes where the values come from.
3. Rotate credentials during the migration (recommended).
4. ~~Scope~~ **Decided 2026-12-09: config only**, no Generic Host move.
