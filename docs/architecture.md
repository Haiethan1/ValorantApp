# Architecture

## Components
```
            ┌───────────────── NAS, Docker (prod) ──────────────────┐
 Discord ◄──┤ ValorantApp (.NET 10, linux-x64)                       │
 gateway    │   ├─ Discord.Net client + slash commands              │
            │   ├─ BaseValorantProgram: 30s poll, status timers     │──► HenrikDev API
            │   ├─ SQLite myDatabase.db                             │    api.henrikdev.xyz/valorant/
            │   └─ logs.txt / apilogs.txt (Serilog, rolling 10 MB)  │
            └───────────────────────────────────────────────────────┘
```

## Startup (`ValorantApp/Program.cs`)
1. `ITable.CreateTables` runs `CREATE TABLE IF NOT EXISTS` against **SQLite only**. A missing
   `myDatabase.db` is created empty.
2. Serilog: two rolling file sinks in the working directory. `apilogs.txt` gets entries tagged with the `ApiLog` property only; other entries go to `logs.txt` and the console. API failures also write a warning pointing to the API log.
   Files are 10 MB each; 5 retained for `logs.txt`, 10 for `apilogs.txt`.
3. DI container: named `HttpClient` for HenrikDev (base `https://api.henrikdev.xyz/valorant/`,
   `Authorization: <Henrik:ApiKey>`, minimal HTTP logger), singletons for `BaseValorantProgram`,
   `DiscordSocketClient` (all gateway intents), `InteractionService`, `DiscordBotSlashCommands`.
4. If `Metrics:Port` is set (`VALORANTAPP_Metrics__Port`, 9464 in `compose.yaml`), a Prometheus `/metrics` endpoint starts (prometheus-net, no player identifiers in labels). See [hosting.md](hosting.md#monitoring-nas). If `Health:Port` (`VALORANTAPP_Health__Port`) is set, `GET /healthz` returns 200 while a poll tick finished within 15 minutes (or before the first tick) and 503 after that, for a container liveness probe (#257). The poll watchdog exits the process at 10 minutes, so the probe is the backstop.
5. Login with `Discord:BotToken` (environment chosen by `VALORANTAPP_ENV`: `Development` by default, or `Production`). On `Ready`, slash
   commands are bulk-overwritten globally.

## Runtime loops (`Valorant/BaseValorantProgram.cs`)

The poll loop, its deadlines, health tracking and watchdog live in `Valorant/PollLoop.cs`; `BaseValorantProgram` supplies the tick body.
Match polling, backfill, and recap processing live in `Valorant/MatchProcessor.cs`; `BaseValorantProgram` orchestrates each tick.
Daily and act report scheduling and building live in `Valorant/DailyReports.cs`.
Match recap and rank-change embed building live in `Valorant/RecapEmbeds.cs`. Competitive recaps show each tracked player’s current win or loss streak when it reaches three; draws end the streak and other modes are ignored.

- Expired temporary accounts are deactivated and unloaded at startup and before polling; their stored matches remain.
- **Match poll loop.** Starts after 1 min, then waits 30 s after each tick finishes. A per-instance non-overlapping
  tick guard (`_tickGuard`) skips a tick with a warning if one is still running. Each tick enforces a 5-minute
  deadline on HenrikDev calls (linked to the shutdown token); if the deadline trips it logs one error, counts
  unfinished players as failed, posts the matches found so far, and still advances the cursor for the whole batch,
  putting players after the one in progress first and that one last, so a hanging call cannot starve others.
  Selects up to 15 active users (`is_active = 1`)
  from `ValorantUsers` ordered by `next_poll_at` (`NULL`s first, then oldest `next_poll_at`, then `rowid`),
  updates `last_polled_at` and `next_poll_at` (strictly increasing per user, in poll order, so the order is FIFO
  across restarts) after polling, fetches each user's latest match from HenrikDev, skips already-stored matches,
  then either writes `Matches`/`MatchStats` to SQLite and posts a recap embed (and rank promotions/demotions)
  directly (`Outbox:Enabled = false`) or, by default, writes them in one transaction with the match's `match_recap`
  rows (and, when a ranked competitive player's MMR is not yet available, an `rr_update` row) into the
  SQLite `outbox` table, then enqueues `rank_change` rows (`Outbox:Enabled`, default `true` since #300; set
  `VALORANTAPP_Outbox__Enabled=false` to post directly). One failing recap row is left out; if anything else in
  that transaction fails, nothing is stored and the match is tried again on a later tick (#346).
  When a player's newly processed latest match is not competitive, the tick also reads their newest MMR history entry; if
  that match is under 3 days old and not stored, it fetches the competitive-only match list once and processes it the
  same way (#67).
  `ReloadFromDB` rebuilds the user map under a short private lock and swaps the `volatile` reference atomically
  without waiting for a running tick (keeping the old map on DB error); each user's `ChannelIds` is a
  set that is replaced, never changed in place, under a per-user lock that also covers the DB write.
- **Outbox dispatcher loop (`DiscordBot/OutboxDispatcher.cs`).** Uses `PeriodicTimer`. When `Outbox:Enabled` is `true`, polls
  the `outbox` table every 5 s, claims due `pending` rows (or reclaims `sending` rows past the 5-minute lease
  timeout for at-least-once delivery; `rr_update` rows are claimed after other kinds and have a 40-attempt limit),
  checks guild membership at send time and omits confirmed departed players; if none remain it marks the row sent without a message. Unknown membership preserves delivery. It sends via `IDiscordNotifier` (saving `message_id`), and retries transient failures with
  exponential backoff (marking `dead` after 8 attempts or on non-retryable Discord errors). For `rr_update` rows,
  `RrUpdates.ProcessRrUpdateAsync` re-fetches MMR (with a 15 s budget), saves `rr_change`/`new_tier`,
  queues any missed `rank_change` notice without mutating shared user state, and updates recap payloads (and edits
  sent embeds via `EditEmbedAsync` once, showing `⏳ pending` then `unavailable` at 32 min, or the RR number when it
  arrives); retries back off to 32 min, then hourly up to 24 h. It also prunes
  `sent` rows older than 30 days and `dead` rows older than 90 days once at startup and at most once per day thereafter.
- **Poll watchdog.** A separate thread. If no poll tick has finished in 10 minutes it logs an error and exits with
  code 1, so systemd restarts the bot (not under a debugger).
- **Daily loop.** Loops with `Task.Delay` against an explicit next-run UTC target instead of a fixed 24 h
  `PeriodicTimer`, running once `NowUtc >= next` and then advancing `next` to the first 11:00 UTC strictly after
  both `now` and the previous target (`GenericUtils/TimerUtils.cs`) so early wakes or starts at 11:00 cannot
  double-run. The bot only updates its activity status (matches found and server count; no longer shows 'Events Processed').
  Daily reports and act summaries on an act's last day are queued by the k3d `daily-report` CronJob
  (#274, `ValorantApp.dll daily-report`), which writes `daily_report` outbox rows when the outbox is enabled. It also queues up to three weekly stories per channel for the previous Monday-to-Monday window, retrying missed Monday runs during the week with outbox deduplication; with the
  outbox disabled no automatic daily report is sent. After startup or a polling gap, the bot backfills up to ten matches per player silently, then catches up missed daily reports within 3 days and act reports within 7 days. The CronJob defers while a polling gap remains and catches up eligible reports before today's report. Without the CronJob (Docker Compose), reports go out only as catch-up after a restart or polling gap, not daily.
  Heatmap event capture and the 90-day purge were removed with the SQL Server code (#195).
  The last completed report timestamp is persisted in `daily_report_status` by the CronJob and bot so it survives restarts
  and stays visible to the bot's metric; `/devdailyreport` does not count, and a fresh install shows the first start time (#319).
- Each loop awaits its work, so it never overlaps itself.
- **Shutdown.** On SIGTERM/SIGINT, `StopAsync` cancels pending HenrikDev calls, while matches already stored still get their recap. The bot waits up to 8 s for running work (Docker kills at 10 s) and logs a warning if it had to give up.

## Slash commands (`DiscordBot/DiscordBotSlashCommands.cs`, registered in `Program.cs`)
| Command | Purpose |
|---|---|
| `/help` | List available commands and their descriptions |
| `/stats [act]` | Your competitive averages (including first bloods, first deaths, and clutches per game, excluding unknown values) and map records for an act (current act by default) |
| `/party player1 player2 [player3]` | Exact duo or trio competitive party win rate over the last two months |
| `/stack player1 player2 player3 player4 player5` | Competitive win rate together over the last two months |
| `/playedwith player` | Games and wins and losses on the same team over the last two months (all modes except Deathmatch) |
| `/mmr` | Current rank/MMR for a tracked player |
| `/today` | Your competitive stats since 11:00 UTC |
| `/last10` | Your last 10 competitive games and totals |
| `/rrgraph` | Net RR change over your last 20 competitive games |
| `/duos` | Compare tracked pairs’ competitive win rates together and apart over the last two months |
| `/headshot [days]` | Caller’s competitive headshot percentage overall and per agent (default 30 days) |
| `/addme` | Link a permanent Riot ID or use optional `days` (1–30) for a temporary account; rerun to update or reactivate it |
| `/addchannel` | Subscribe the current channel to a player's updates |
| `/deletechannel` | Unsubscribe a channel (or delete the account) |
| `/deleteuser` | Admin (KickMembers): unlink a user |

## HenrikDev API (`HenrikApi.cs`)
`HenrikApi` is a stateless typed client (`IHenrikApi`), registered in `Program.BuildServices` with decompression,
a 100s timeout and pooled connection lifetime. Every call takes a `CancellationToken`.

Endpoints: `v2/account/{name}/{tag}`, `v3/by-puuid/mmr/{region}/pc/{puuid}`,
`v2/by-puuid/mmr-history/{region}/pc/{puuid}`, `v4/by-puuid/matches/{region}/pc/{puuid}?mode=&map=&size=`.
A shared `HenrikRateLimiter` (80 req/min sliding 60s window, `int.MaxValue` in test mode) and
`HenrikRateLimitHandler` sit outside `RequestEndOnlyLogger` on `HenrikApiClient`, pausing on 429 or
`x-ratelimit-remaining: 0` and retrying 429/5xx up to 2 times within a 30s per-call wait budget.
`HenrikApi` returns a typed status and payload: success, not found, rate limited, server error (including invalid or missing data), or timeout. Caller cancellation and network exceptions still propagate. It also reads `x-ratelimit-*` headers and logs a warning at 60% used and an error at 80%.

## Game content
Agents, maps, modes, ranks, and emojis are hardcoded enums with string, image-URL, and Discord-emoji
mappings in `Valorant/Enums/`. Episode/act date ranges are hardcoded in
`Valorant/Helpers/EpisodeActInfos.cs`. These go stale when Riot ships content. See the
`update-game-content` skill. `ValorantApp/Images/` holds icons copied to output, but current code
uses wiki image URLs and custom Discord emojis instead.
