# Plan: Kubernetes architecture (containers, outbox, split services)

**Status:** proposed. Design for the umbrella issue [#199](https://github.com/Haiethan1/ValorantApp/issues/199); this
document is [#207](https://github.com/Haiethan1/ValorantApp/issues/207). Phases 0 to 3 are planned work. Phase 4 is
**proposed** and its decisions are still open (see [Open decisions](#open-decisions)).
The roadmap in [#179](https://github.com/Haiethan1/ValorantApp/issues/179) links here for the infrastructure steps.
Today's runtime is described in [../architecture.md](../architecture.md); the schema in [../data-model.md](../data-model.md).

## Goals and non-goals
- Run the bot in containers on single-node Kubernetes (k3s), and split it so **posting to Discord is decoupled from
  polling HenrikDev**. The project is learning-driven, but every phase has to ship something useful on its own.
- **Redundancy, not scale.** The bottleneck is the HenrikDev rate limit (~90 requests/min on the key; the poller uses 15 users
  per 30 s tick), not CPU. More pollers add no throughput. They only mean a dead poller doesn't stop recaps.
- Keep what works: SQLite stays until Phase 4, the poll budget does not change, and each phase can be rolled back.
- **Out of scope:** #193, #194, #198 and other bug or feature work. They stay outside the umbrella. The website, Tailscale,
  CI/CD to the cluster, alerting and security work are in [#208](https://github.com/Haiethan1/ValorantApp/issues/208); the design only
  leaves room for them ([Extension points](#extension-points)).

## Hard constraints
| Constraint | Why |
|---|---|
| Exactly **one** Discord client (`bot` pod now, `discord` pod later): `replicas: 1`, `strategy: Recreate`, no autoscaling | Two gateway sessions double-post and double-register commands. No sharding at this size. |
| SQLite only on a **local** volume (`hostPath` or `local-path`), never SMB/NFS | SQLite file locking is unreliable over network filesystems. |
| No secrets in the image or in git (#141) | The repo is public. `App.config` and `ValorantApp.dll.config` must not be copied into the image. |
| No inbound HTTP for the bot (no Service/Ingress) | Discord is an outbound WebSocket, HenrikDev an outbound call. Loosened only when a website exists (#208). |
| No agent touches the Pi, the NAS or the cluster | AGENTS.md. Agents write manifests and runbooks; the owner applies them. |
| No names, tags, PUUIDs or Discord IDs in metric labels or logs shipped off-box | Public repo and safe telemetry (#176). |
| Image architecture must match the node | Build multi-arch (arm64 + amd64) until the target host is settled. |

## Target shape
```
                         ┌────────────── k3s (single node) ──────────────┐
  HenrikDev API ◄────────┤ poller        Deployment, 1 replica (2 in P4) │
  (~90 req/min)          │   polls, writes matches/stats + outbox rows   │
                         │                                               │
                         │ discord       Deployment, exactly 1 replica   │──► Discord
                         │   gateway, slash commands, outbox dispatcher  │    gateway + REST
                         │                                               │
                         │ daily-report  CronJob 11:00 UTC               │
                         │   reads DB, writes outbox rows                │
                         │ digest        CronJob 12:00 UTC (prod digest) │──► GitHub issue #181
                         │                                               │
                         │ database      SQLite on a local volume (P0-3) │
                         │               Postgres StatefulSet (P4)       │
                         │ prometheus + grafana (Ops 2/3, #176)          │
                         └───────────────────────────────────────────────┘
```
Until Phase 3 the `poller` and `discord` roles are one process, the single `bot` pod. The phases below move one
responsibility at a time, so the bot is never rewritten in one step.

## Phases
Each item is a GitHub issue. Order: #141 → #77 → #177; outbox → cursor → split; #195 → Postgres → poller HA.

| Phase | What ships | Issues | Rollback |
|---|---|---|---|
| **0: one pod** | Secrets and explicit environment, Docker image, k3s `bot` pod, metrics, digest as a CronJob | #141, #77, #177, #176, #203; poller hardening #160-#164 first or alongside | Scale the Deployment to 0, start `valorantapp.service` on the Pi again |
| **1: outbox** | Messages become durable rows; daily report goes through them, then a CronJob | #200, #201 | Dispatcher flag off: the poller posts directly again (keep the old path for one release) |
| **2: stateless poller** | Poll cursor in the database replaces the in-memory queue | #202 | Columns are additive; the old queue code stays until the release after |
| **3: split services** | `poller` and `discord` Deployments | #204 | Scale both to 0, scale the Phase 0 `bot` Deployment back to 1 |
| **4: redundancy (proposed)** | Delete SQL Server code, Postgres via dual-path migration, poller HA | #195, #205, #206 | See [Postgres migration](#postgres-dual-path-migration) |

### Phase 0: one pod
- **Config (#141).** `Microsoft.Extensions.Configuration` layers, `VALORANTAPP_ENV` replaces `Debugger.IsAttached`, secrets come
  from environment variables (a systemd `EnvironmentFile` on the Pi, a Kubernetes Secret via `envFrom` in the cluster). Detail in
  [secrets-and-config.md](secrets-and-config.md). This must land first: in a container `Debugger.IsAttached` is false, so the
  bot would silently pick the prod token.
- **Image (#77).** Multi-arch Dockerfile, no config files or secrets inside, `myDatabase.db` on a mounted volume. A local
  `docker compose` file runs it against the dev bot.
- **k3s (#177).** `Deployment` (`replicas: 1`, `Recreate`), `Secret`, `ConfigMap`, `PersistentVolumeClaim` on a local-path volume,
  resource requests/limits, and a `livenessProbe`. The probe reads a health signal derived from the poll watchdog (#190):
  *healthy while a poll tick has finished in the last 10 minutes*. Cutover runbook: stop `valorantapp.service`, confirm zero
  running processes, start the pod. Rollback is the reverse. Take a manual copy of `myDatabase.db` before cutover.
- **Telemetry (#176).** `System.Diagnostics.Metrics` instruments exposed on a dedicated `/metrics` port (scrape only, internal).
  Metrics: tick duration and time since last tick, HenrikDev responses by status code, Discord send failures, matches processed,
  process memory. Prometheus and Grafana run in the cluster, with an alert on a stalled poller (the failure in #158).
- **Digest (#203).** `tools/digest/post.py` reads `logs.txt`, `apilogs.txt` and `journalctl -u valorantapp`. A pod has no journal, so
  the log source (shared log volume vs `kubectl logs` through a read-only service account) and the crash/restart signal have to
  be replaced. It stays a 12:00 UTC job with the token from a Secret, keeps `privacy.py` and the dry-run path.
- **Poller hardening (#160-#164)** is separate work that already reduces the risk: typed HTTP client, async end to end, lock scope
  and per-tick deadline, per-user failure isolation with a shared rate budget, fewer requests. Do not duplicate it in the new phases.

### Phase 1: outbox (#200, #201)
Today the poller saves a match and posts the recap in the same step, so a Discord failure for one channel can lose a recap (#193).
The first step is to make "a message to send" a durable row.

```
 poller ──insert──► outbox ◄──claim/send/mark── dispatcher ──► Discord
 daily report ─insert─┘      (in the bot process now, the discord pod in Phase 3)
```

**Schema** (SQLite now, Postgres later; new `db/sqlite/` migration plus the `CREATE TABLE IF NOT EXISTS` DDL in the DAO):
```sql
CREATE TABLE IF NOT EXISTS outbox (
    id                INTEGER PRIMARY KEY,   -- BIGSERIAL / identity in Postgres
    kind              TEXT NOT NULL,         -- match_recap | rank_change | daily_report
    target_channel_id INTEGER NOT NULL,
    payload_json      TEXT NOT NULL,         -- everything needed to build the message, no live lookups
    dedupe_key        TEXT NOT NULL UNIQUE,  -- e.g. match_id:channel_id; daily_report:YYYY-MM-DD:channel_id
    status            TEXT NOT NULL,         -- pending | sending | sent | dead
    attempts          INTEGER NOT NULL DEFAULT 0,
    next_attempt_at   TEXT NOT NULL,         -- UTC, ISO 8601
    last_error        TEXT,
    created_at        TEXT NOT NULL,
    sent_at           TEXT
);
CREATE INDEX IF NOT EXISTS ix_outbox_due ON outbox (status, next_attempt_at);
```
**Behavior**
- The poller (and the daily report builder) `INSERT ... ON CONFLICT(dedupe_key) DO NOTHING`. The unique key makes a re-run or a
  second writer idempotent. Inserting the outbox rows happens in the same transaction as saving the match.
- The dispatcher claims due rows (`pending` and `next_attempt_at <= now`), sets `sending`, sends, then sets `sent` only after
  Discord accepts. One channel failing never blocks the others: rows are independent.
- Failures back off (`next_attempt_at` grows with `attempts`). After N attempts, or on a non-retryable error (unknown channel,
  missing permission), the row becomes `dead` and keeps `last_error`.
- The dispatcher sits behind an interface (the existing `IDiscordNotifier` is the natural seam), so Phase 3 can move it to the
  `discord` service without touching the poller.
- Metrics: count of pending rows, age of the oldest pending row, sends by outcome.
- **Delivery guarantee.** Discord has no idempotency key, so a crash after Discord accepts but before the row is marked `sent`
  can post twice, and the opposite choice can lose one. See [Open decisions](#open-decisions) #1.
- **Daily report (#201).** Step 1: the report builder writes `daily_report` rows and the dispatcher sends them (the 11:00 UTC
  in-process timer stays). Step 2, only once Phase 0 is live: the same builder runs as a CronJob that reads the DB and writes rows;
  the in-process timer stays until the CronJob is verified. A CronJob cannot post by itself because it has no Discord login, which
  is why the outbox comes first.

### Phase 2: persisted poll cursor (#202)
The round-robin queue lives in memory and resets on restart, which makes the poller stateful and unsafe to run twice. Add to
`ValorantUsers` (additive migration, existing columns `val_username, val_tagname, val_affinity, val_puuid, disc_id` unchanged):
```sql
ALTER TABLE ValorantUsers ADD COLUMN next_poll_at   TEXT;               -- UTC; NULL = due now
ALTER TABLE ValorantUsers ADD COLUMN last_polled_at TEXT;
ALTER TABLE ValorantUsers ADD COLUMN is_active      INTEGER NOT NULL DEFAULT 1;
ALTER TABLE ValorantUsers ADD COLUMN is_main        INTEGER NOT NULL DEFAULT 1;  -- carried over from #43
```
Each tick selects the 15 most overdue active users (`WHERE is_active = 1 AND (next_poll_at IS NULL OR next_poll_at <= now)
ORDER BY next_poll_at LIMIT 15`) and, after polling, sets `last_polled_at` and pushes `next_poll_at` out by one full cycle
(`ceil(active users / 15) * 30 s`, matching today's round-robin). Stale users get a long interval (about a day) and are
reactivated when they play. A restart resumes where it stopped. Poll order and the 15-per-30 s budget must stay unchanged for
active users (replay and E2E tests), and the lock and failure-isolation overlap with #162/#163 is reviewed, not duplicated.

### Phase 3: split into `poller` and `discord` (#204)
- **`poller`:** polls HenrikDev, writes matches, stats and outbox rows. No Discord connection, so no gateway token needed there.
- **`discord`:** gateway, slash commands, outbox dispatcher. Exactly one instance.
- On a single node both pods can mount the same RWO volume, so SQLite still works, but only because they share a node, and SQLite has
  one writer at a time. That is not redundancy; it is why Phase 4 exists.
- `/mmr` and `/addme` call HenrikDev from the `discord` pod, so they must draw from the same rate budget as the poller
  (see [Rate budget](#poller-high-availability)).
- Probes: poller liveness from the tick signal (#162/#190), discord liveness from the gateway connection state.
- Rollback: scale both to 0 and scale the Phase 0 `bot` Deployment back to 1, with no data change (the schema is additive).

### Phase 4: real redundancy (proposed)
Only worth doing if the owner wants it for the learning value; Phases 0 to 3 already fix the actual failures seen in production.

**Prerequisite (#195).** Delete the SQL Server code first. It shrinks the SQL dialect port to one target and removes the dual-write
code that caused the blocking in #165.

#### Postgres dual-path migration
Two or more pods writing the same database need a server database; SQLite is single-writer and file-local. The earlier SQL Server
dual-write (#165) wrote to a second database **on the poll thread** and caused blocking and timeouts, so the new path does not
do that.
1. **Schema and backfill.** Create the Postgres schema and backfill from a consistent SQLite snapshot (`.backup`, see #194).
2. **Shadow write.** SQLite stays the source of truth. Every write is also applied to Postgres **off the poll thread** through a
   queue (same pattern as the outbox: a `shadow_writes` table drained by a background worker). Failures are logged and counted,
   never fatal.
3. **Verify.** A compare job (row counts, per-table checksums, sampled rows) plus shadow reads that diff SQLite and Postgres results.
   Report on #181 and in metrics. Run clean for an agreed period (1 to 2 weeks).
4. **Flip.** Postgres becomes primary, SQLite is shadow-written for a rollback window.
5. **Drop SQLite** once the window passes.

Cost to plan for: the DAOs are raw ADO.NET with SQLite SQL, so the dialect port is the main work (upserts, `INSERT OR IGNORE`,
integer widths for Discord IDs, date handling, identity columns). Postgres runs as a StatefulSet and backups (#194) have to keep working.
Keep the heatmap tables out. Write down real numbers as it goes, for the migration write-up (#208).

#### Poller high availability
- Two `poller` replicas, one active through a Kubernetes **Lease** (leader election); the other is a hot standby.
- Claim work with `FOR UPDATE SKIP LOCKED` (outbox rows, cursor rows).
- **Rate budget.** Replicas and slash commands share one HenrikDev budget so they never exceed ~90 req/min: a
  `rate_budget(window_start, used)` row, or a token bucket in the DB.
- The `discord` pod stays at exactly 1. This replaces the single-replica rule of #177 for the poller only.
- Done when killing the active poller makes the standby take over within an agreed time with no missed or duplicated recaps.

## Data model changes at a glance
| Table / column | Phase | Issue |
|---|---|---|
| `outbox` (new) | 1 | #200 |
| `ValorantUsers.next_poll_at, last_polled_at, is_active, is_main` | 2 | #202 |
| `shadow_writes` (new, temporary) | 4 | #205 |
| `rate_budget` (new, optional) | 4 | #206 |
Every change follows the rules in [../data-model.md](../data-model.md#migrations): a dated script in `db/sqlite/`, matching
`CREATE TABLE IF NOT EXISTS` DDL, model and DAO updates, tested against a copy of the prod database.

## Extension points
Not part of this refactor; tracked in [#208](https://github.com/Haiethan1/ValorantApp/issues/208). The design leaves room for
them without committing to them.
- **Website / read API.** A third Deployment (`web`) that only reads the database with a read-only DB role. Keep database access behind
  the DAO layer and keep the schema additive. This is the point where the "no inbound HTTP" rule is loosened. Privacy rule: no
  friends' Riot names, Discord IDs or match history are public without consent; default to demo or anonymised data.
- **Tailscale / private access** (Grafana, kubectl, the NAS) is an add-on to the cluster, with no app change. Public exposure is a separate decision.
- **CI/CD to the cluster** builds on #77 and #177 (multi-arch image to GHCR, then a GitOps or Helm/Kustomize deploy). The existing
  CI guards stay.
- **Alerting** builds on #176 (Alertmanager to a Discord channel, SLOs such as outbox age and poll tick freshness). Specifics undecided.
- **Security hygiene** (Dependabot, CodeQL, image scanning, sealed secrets or SOPS, least-privilege service accounts).
- **Guardrails to keep now:** config and secrets through the environment (#141); `/metrics` and a health endpoint on every workload;
  database access only through the DAO layer; an additive schema.
- **Architecture decision records** will live in `docs/adr/` (index in `docs/adr/README.md`) and be linked from here as they appear.
  Planned first ADRs: outbox vs a message queue, database-as-queue vs Redis/NATS, SQLite to Postgres via dual-path migration, one
  `discord` pod, k3s on a single node. The migration write-up goes in `docs/writeups/` after #205.

## Open decisions
1. **Outbox delivery guarantee (Phase 1).** On a stale `sending` row after a crash: re-send (at-least-once, a rare duplicate
   recap) or mark `dead` for review (a rare lost recap)? #200 asks for "neither loses nor duplicates", which Discord cannot
   guarantee without a message id to check. Proposed: at-least-once with a lease timeout, and a check for the channel's recent
   messages if that proves cheap.
2. **Target host.** Raspberry Pi 4 (arm64, 2 GB RAM) or the NAS (x86-64, runs Docker). Decides the image architectures and where Postgres
   would live. Build multi-arch until decided.
3. **Default `VALORANTAPP_ENV` when unset (#141):** `Development` (proposed) or refuse to start.
4. **Postgres vs reusing SQL Server (#205).** Default: Postgres (free, light on NAS RAM, the usual Kubernetes choice). Record the
   decision on #205.
5. **Digest log source (#203):** shared log volume or `kubectl logs` with a read-only service account.
6. **Metrics library (#176):** the `OpenTelemetry` packages already referenced or `prometheus-net`.
7. **Phase 4 at all.** It is proposed, not committed. Poller HA (#206) needs Postgres (#205), which needs #195 first.
