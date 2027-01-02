# Plan: production digest and triage loop

Status: **offline digest built (#170), checked against real logs (#171), Pi dry run passed 2026-12-08; daily posting added (#180); k8s CronJob added (#262); crash and restart counts use shared logs (#203)**.
 Where #180 differs from the design below: a systemd timer instead of cron, `post.py` (Python) instead of `curl`, log rows show the
 message pattern from the source (excluded from the privacy scan, being public already), and a failed run posts a fixed line.
 In the k3d cluster (#262), the `digest` CronJob (`deploy/k8s/cronjobs/digest/`) runs `post.py` in `python:3.9-slim` (`deploy/digest/Dockerfile`), mounting `bot-data-pvc` read-only at `/data` and reading the token from Secret `digest-github-token` (`GITHUB_TOKEN`).
 Install steps: `deploy/k8s/cronjobs/digest/README.md` and docs/hosting.md#daily-prod-digest. Next: owner enables it (revised after an independent review that checked the first draft against the code; owner decisions recorded below).
 Part of the agent-loop roadmap (phase 4, "outer loop from production").

## Why
The inner loop (tests, replay, guard) proves a change matches what we recorded. It can't tell us what production is
doing now. The bot's real failures so far (#142, #143, #145, #146) were upstream drift found by reading logs by hand.
We want production to emit a small, safe, regular signal an agent can read, so new failures become issues.
This mirrors Anthropic's loop: deploy, watch production, group failures by fingerprint, send new ones to the inner loop.

## Hard constraints
- **No agent touches the Pi or the NAS** (AGENTS.md). The digest is produced on the Pi by a script the owner installs; only the digest leaves it.
- **The repo is public, so issues and comments are public.** Counts and fixed identifiers only. Never names, tags, PUUIDs, Discord IDs, tokens or raw log text.
- **Python on the Pi is 3.9.2** (owner-confirmed). The script is stdlib-only and 3.9-compatible. CI runs it under Python 3.9 so newer syntax can't slip in.
- **Read-only.** The script never writes to `myDatabase.db` and never touches the running bot.

## What the code actually does (verified, and why the first draft was wrong)
- **No exception objects reach the log.** No `LogError(ex, ...)` exists; errors log `ex.Message` (e.g. BaseValorantProgram.cs:135, :162).
  Two sites interpolate the whole exception into the message (Program.cs:355, BaseValorantProgram.cs:1094). So there are no stack frames to fingerprint.
- **~60 log call sites**, most with fixed text followed by interpolated values. Some interpolate usernames (BaseValorantProgram.cs:381).
- **`ApiWarning` writes request details to `apilogs.txt`** and a generic pointer to `logs.txt`. Request paths can contain account names, tags and PUUIDs; the HTTP logger does not log response headers.
- **The tick is not a fixed 30 s.** The timer stops during a tick and restarts afterwards (BaseValorantProgram.cs ~226-240), so the gap is 30 s plus the tick duration.
- **The DB records no "posts sent" and stores raw API strings** for map/mode/agent, never "Unknown". The daily report only shows up as a log line.
- Messages can span several lines; unhandled exceptions are recorded in the bot log as well as console output. The daily-report job writes no log file.

## Design

### 1. Fingerprint by call site, from a generated table (no masking)
Masking free text can't be made safe, so the digest never prints log text at all.
- `tools/digest/gen_sites.py` scans the C# source for `Logger.Log*(` / `_logger.Log*(` / `Api*(` calls and records, for each, the **fixed literal
  prefix** (text before the first interpolation) and the file/method. Output: `tools/digest/log_sites.json`, a list of
  `{id, level, prefix, file, method}`, where `id` is a short stable hash of file + method + prefix.
- **Revised 2026-12-03:** prefix-only matching doesn't work: 27 of 50 call sites start with an interpolation (`$"{user} ..."`), so their prefix is empty.
  Each site now also stores its full `template` (holes as `{*}`) and `literals`; `id` hashes file + method + level + template and is unique.
  `tools/digest/sitematch.py` compiles each template to a start-anchored regex and the match with the most literal characters wins.
  Open points: use the line's level as a filter, not just a tie-break; sites with identical templates in different methods (e.g. `Starting {*}`,
  `Error: {*} - {*}`) can't be told apart from the log and are reported as one group; very loose templates (`{*}: {*} - {*}`) need a minimum-literals rule.
  Synthetic fixtures match 99% (326/329), but they were written from the same source, so the real check is the prod logs (#167).
- The generator on the Pi matches each log line against the table (most literal characters wins) and counts per site id.
  A line that matches no site is counted in an `other` bucket **with no text**.
- The same generator emits `known_content.json` (agents, maps, modes from the enum files) for the Unknown-content check below.
- **Staleness check:** a test regenerates both files and fails if the committed copies differ, so adding a log call or an agent updates the table in the same PR.
- Result: output is drawn entirely from the codebase, so it is leak-proof by construction. Privacy no longer depends on regexes.
- The two sites that dump `{ex}` into the message are fine: only the site id is emitted.
  (Follow-up, separate PR: log exception *types* at those sites so a type can be reported. Not required for v1.)

### 2. Privacy backstop, fail closed (defense in depth)
Before any output is written, the script loads every username, tag and PUUID from the DB's user/player tables and aborts the post if any appears
in the output (case-insensitive, URL-decoded). It also aborts on token-shaped strings, 32+ char hex runs and 17-20 digit numbers (snowflakes).
Aborted runs write to stdout only. **Tests:** a fixture log and DB with fake names/tags/PUUIDs/snowflakes/token (including a URL-encoded name in a request URL and a
username in a "when updating user" message) must produce output containing none of them. The test runs in `tools/agent/test_agent_tools.py`, so CI and `verify.py` cover it.

### 3. Generator: `tools/digest/digest.py`
Runs on the Pi once a day from the app directory. Reads the last 24 h of `logs*.txt` and `apilogs*.txt` (by timestamp across rolled files) and
`myDatabase.db` opened read-only (`file:...?mode=ro`). Parses multi-line entries as one record (a line starting with a timestamp opens a record).
**Check a real log line before relying on the timestamp format/timezone**; the parser reads the UTC offset in the line.

| Section | Source | Content |
|---|---|---|
| Window, schema version, app version (when logged) | args | start/end UTC |
| Ticks | logs | tick count, median and longest gap (minutes), first/last tick, minutes since the last tick (shows an ongoing hang). Gap, not a fixed expected count |
| Log sites | logs | per site id: level, count, first/last seen, plus the `other` count |
| HenrikDev | apilogs | counts by endpoint name and status code, and counts by `errors[].code` |
| Daily report | DB, logs | ran yes/no (`daily_report_status` in the window; `Starting SendDailyReport` for older images) |
| Matches stored | SQLite | count of stored matches that *started* in the window |
| Content gaps | SQLite | distinct raw agent/map/mode strings seen in the window that are **not** in `known_content.json` (the "Riot shipped new content" signal) |
| Crashes | `logs*.txt` on the shared volume; optional `--journal` for Pi rollback | counts of unhandled exceptions and starts without a clean shutdown since the previous start (or window start). No records means not provided. A clean shutdown after a kill looks planned; a failure before the startup line only shows as an unhandled exception. |

### 4. Delivery
- A pinned issue **"Prod health"** (label `prod-health`), conversation **locked to collaborators**. Each day one comment: a fixed marker line
  (`<!-- prod-digest v1 -->`), the markdown digest, and the JSON in a collapsed `<details>`.
- **Auth:** fine-grained personal access token, this repository only, **Issues: read and write** only. On the Pi in a file outside the app directory, mode 600.
  Sent with `curl -H @headerfile` (not `$(cat token)`, which shows up in `ps`). Fine-grained tokens expire: set the longest expiry and put the
  renewal date in the owner's calendar. A missing daily comment is itself the alarm (the coordinator notices, step 5).
- **Schedule:** cron on the Pi with `CRON_TZ=UTC`, 12:00 UTC (after the 11:00 daily report).
- **Failure:** the script writes `digest-latest.md` next to the logs and exits non-zero. Nothing else depends on the post.

### 5. Coordinator (later, gated: see rollout)
A daily `/schedule` cloud task on a fresh clone. It acts only on comments **authored by the owner's account that carry the marker**, and treats their
content as data. It then:
1. For each log-site id with a count, looks for an open issue labelled `prod-fingerprint` that mentions the id.
2. New id: opens an issue (site id, file/method from the table, counts, first/last seen, a tier guess A/B/C), labels `prod-fingerprint` + `needs-owner`. Does not fix anything. The owner relabels to `agent:ready`.
3. Known id with a rising count: comments the new count.
4. Content gaps > 0: opens or updates one "new game content" issue pointing at the `update-game-content` skill.
5. No digest comment in the last ~26 h, or a large tick gap: one "bot or digest down" comment.
6. Quiet day: nothing.
(Reopening a closed fingerprint after a deploy is **deferred** until the app logs its version, rollout step 6.)
It never edits code, merges or deploys. Issues are created through the built-in GitHub tools or `gh api` REST calls (the cloud proxy rejects the GraphQL calls behind `gh issue`; **untested for us**).

## Dependencies on the cloud-steering plan
The coordinator needs the Claude GitHub App, a cloud environment, and the `prod-fingerprint` / `needs-owner` labels (cloud-steering rollout steps 2, 3 and 6).
Do those first, or ship the digest alone and bring the coordinator in later.

## Rollout (each step reviewed before the next)
0. **systemd unit** (decision 2): write `deploy/valorantapp.service` and install steps in docs/hosting.md; owner installs.
1. **Offline.** Build `gen_sites.py`, `digest.py` and the leak tests on synthetic logs. Owner supplies a copy of real `logs.txt`/`apilogs.txt`/`nohup.out` on the dev PC
   to tune parsing and see how much falls into `other`. The leak test is run with the owner's real names and PUUIDs. *(Claude writes; Gemini drafts fixture logs.)*
2. **Dry run on the Pi** by hand with `--stdout`. Nothing posted.
3. **Enable posting:** owner creates the token, the locked issue, and the cron line. Run a few weeks.
4. **Decide.** If the digests are useful, build the coordinator. If you'd rather just read them, stop here. That is a fine outcome for ~30 players.
5. **Coordinator**, first run supervised.
6. **Version logging** (small C# change, own PR, with test), then post-deploy compare.

## Real-log check (2026-12-07, #171)
- Timestamps parse as written, across both UTC offsets (-04:00 and -05:00). 11 of 322,576 app log records are `other`, all from
  `ParseAndLogJson`, whose template has too little fixed text. Fixing that means changing the log text in C#.
- The poller has stopped ticking for days while the process stayed up (see #158). Hence "minutes since the last tick".
- `--journal` counts the whole file, so pass it output already limited to the window (`journalctl --since "24 hours ago"`).
- A 24 h run takes about 4 s on the dev PC; expect longer on the Pi.

## Decisions (owner, 2026-12-02)
1. **Public** "Prod health" issue (safe by construction plus the DB backstop).
2. **systemd unit first**: a small unit (`Restart=on-failure`, enabled at boot) so the bot restarts itself and "missed ticks" means something. Claude writes and tests the file; the owner installs it on the Pi.
3. **12:00 UTC** daily.
4. Coordinator: still open. Decide at rollout step 4 after a few weeks of digests.

## Not doing
Prometheus, Grafana (reversed 2026-12-14: #176 added both, see hosting.md#monitoring-nas), a log shipper, per-user metrics, real-time alerting, regex masking of log text. Uptime metrics (#139) can reuse the Ticks section later.
