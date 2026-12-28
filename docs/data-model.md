# Data model

## SQLite only (SQL Server removed in #195)
| | SQLite | SQL Server (removed in #195) |
|---|---|---|
| Where | `myDatabase.db` in the app's working dir (prod: `<nas-app-dir>/data`) | Legacy containers on the NAS (`<nas-host>`), DB `Valorant`. Separate dev and prod containers (see docs/hosting.md) |
| Connection | `ConnectionStrings:Sqlite` (defaults to `myDatabase.db`) | Removed in #141 (config) and #195 (all code) |
| Role | **Only database.** Source of truth for all reads and writes. | **Removed (#195).** Previously disabled by default since #175 (`SqlServerEnabled = false`). |
| Schema created by | App at startup (`CREATE TABLE IF NOT EXISTS`) + manual scripts in `db/sqlite/` | Historically manual (`db/sqlserver/`, deleted in #195). |
| Backups | Manual copy to the dev PC (`<backup-dir>/DB/`) | **None** |

**Why SQL Server existed:** heatmap data (per-kill events and player positions) caused SQLite
performance problems in late 2024. The SQL Server migration started but wasn't finished, so core
reads never moved. From #175 it defaulted to off (`SqlServerEnabled = false`), and in #195 all SQL
Server code, dual writes, heatmap collection, and `db/sqlserver/` scripts were removed: the bot
runs on SQLite only.

## Table name mapping
| Concept | SQLite | Historical SQL Server (removed #195) | Model (`Database/Tables/`) | DAO (`Database/Extensions/`) |
|---|---|---|---|---|
| Tracked users (Riot ↔ Discord) | `ValorantUsers` | `lu_valorant_users` | `ValorantUsers` | `ValorantUsersExtension` |
| Channel subscriptions | `ValorantChannelMapping` | `lu_valorant_channel_mappings` | `ValorantChannelMappings` | `ValorantChannelMappingsExtension` |
| Match metadata | `Matches` | `lu_matches` | `Matches` | `MatchesExtension` |
| Per-player match stats (tracked users) | `MatchStats` | `lu_match_stats` | `MatchStats` | `MatchStatsExtension` |
| Durable outbound Discord messages | `outbox` | n/a | `Outbox` | `OutboxExtension` |
| Last completed daily report time (#319) | `daily_report_status` | n/a | n/a | `DailyReportStatusExtension` |
| All players seen (heatmap) | (script exists, unused) | `lu_valorant_players` | (removed #195) | (removed #195) |
| Players in a match + agent (heatmap) | (script exists, unused) | `lu_match_players` | (removed #195) | (removed #195) |
| Kill and other round events (heatmap) | (script exists, unused) | `lu_match_events` | (removed #195) | (removed #195) |
| Player x/y at each event (heatmap) | (script exists, unused) | `lu_player_locations` | (removed #195) | (removed #195) |
| Query retry log | `QueryLog`? | `lu_query_log` | n/a | (removed #195) |

`ValorantUsers.expires_at` stores the temporary account expiry in UTC round-trip format; NULL means permanent. `ValorantUsers.active_since` stores the UTC round-trip reactivation time; NULL means no match cutoff. Matches ending at or before this time are excluded for that account. Expired accounts remain inactive rather than being pruned so the original Discord user can reactivate them. This retains one small row per account added, removable through `/deletechannel` or `/deleteuser`.

`MatchStats.won` records the player’s win (`1`) or loss (`0`). NULL means unknown, including rows from before this change, draws, deathmatch, and missing data; existing rows are not backfilled.

`MatchStats.first_bloods` and `first_deaths` count the earliest timed enemy kill in each round for the killer and victim. Suicides and team kills are excluded. NULL means no usable kill data, deathmatch, or a historical row; old rows are not backfilled. A player with no first kill or death in a match with usable data has zero. These columns remain bounded by the existing match stats rows.

`MatchStats.party_id` and `party_size` record the player’s party and its size across all match players. Missing party IDs leave the size unknown; historical rows are not fetched again. These fields are bounded by existing match stats rows.

`MatchStats.clutches` counts rounds won after the player was the last teammate alive against at least two enemies (at most once per round; kills after the spike exploded, the defuse or the round timer are ignored). NULL means a historical row, a respawn mode, or missing location data; existing rows are not backfilled. Storage is bounded by existing match stats rows.

Sent `outbox` rows (including finished `rr_update` rows) are retained for 30 days (`OutboxExtension.PruneSent`) and `dead` rows (including given-up `rr_update` rows) for 90 days (`PruneDead`, by `created_at`), both pruned daily; `pending` and `sending` rows are kept (they are retried or turn `dead`). The nullable `message_id` column stores the posted Discord message ID for follow-up edits (`rr_update` kind) and is added idempotently at startup by `OutboxExtension.EnsureColumns`.

`daily_report_status` holds a single row enforced by `CHECK (id = 1)`, so it stays bounded and needs no pruning.

Whether the Nov-2024 SQLite heatmap tables were ever applied on the Pi is unconfirmed. Verify against
a copy of the prod DB before relying on them.

## Persisted enums: append only
`MatchPlayers.agent` stores `(byte)Agents`. `team` stores `TeamEnum`, and `event_type` stores
`EventTypeEnum`. Reordering or inserting enum members silently corrupts historical rows.

## Migrations
No migration framework. Scripts in `db/` are applied **by hand** in filename order:
- `db/sqlite/`: applied to prod's `myDatabase.db`, with the bot stopped
  (owner only; see docs/hosting.md and the `deploy-nas` skill).
- `db/sqlserver/`: legacy SQL Server scripts, removed in #195 (previously `2024-11_schema.sql` and `2026-11_match_stats_rr_change_smallint.sql`).
- `db/queries/`: ad-hoc reporting queries, not migrations (e.g. year-end stats).

When changing schema:
1. Add a new dated script under `db/sqlite/`. Never edit applied scripts.
2. Update the `CREATE TABLE IF NOT EXISTS` DDL in the DAO so fresh databases match, and add idempotent `ALTER TABLE` upgrades in `ITable.CreateTables` when adding columns to existing tables (e.g., `ValorantUsersExtension.EnsureColumns` for `next_poll_at`, `last_polled_at`, `is_active`, `is_main`, `expires_at`, `active_since`).
3. Update the model in `Database/Tables/` and the SQLite DAO queries.
4. Test against a copy of the prod DB (`getValDB`), never the live file.
