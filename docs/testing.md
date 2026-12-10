# Testing & validation

How to prove a change works in this repo. Design and rationale: [plans/e2e-validation.md](plans/e2e-validation.md).

## Prerequisites
.NET 8 SDK, Python 3.10+ (stdlib only, for `tools/`), git. **Docker** (Docker Desktop on Windows, running) for the
`SqlServer` test category. Without it those tests are Inconclusive locally and are reported as not run by
`tools/agent/verify.py`. CI always runs them.

## One command: verify
```bash
python -I tools/agent/verify.py                 # full: build, all tests, test-weakening guard, synthetic replay
python -I tools/agent/verify.py --tier quick    # build + tests minus SqlServer (~35 s), what the Stop hook runs
```
Prints a verdict block for the PR description: PASS (0), FAIL (1), ERROR (2) or INCOMPLETE (3, e.g. Docker not running
for the SqlServer tests). Skill: `.claude/skills/verify` (also documents the Stop hook). The commands below are what it
runs. The tools have their own regression tests: `python -I -m unittest discover -s tools/agent -p "test_*.py"`.

## Commands
```bash
dotnet build
dotnet test        # all tests: local, no secrets, no network, no Discord, never a real SQL Server
dotnet test --filter "TestCategory!=SqlServer"   # skip the Docker-backed SQL Server tests (~1 min container start)
dotnet tool restore && dotnet stryker            # mutation testing (scope in stryker-config.json), per release
```
The `SqlServer` category needs Docker. Without it those tests are Inconclusive locally and **fail in CI**.
`dotnet test` must be green before you call anything done. Some tests are skipped on purpose: the opt-in
real-Discord smoke test (below), and `[Ignore]`d tests that pin known bugs or stale game content until they're fixed
(each has a [backlog](backlog.md) entry or issue; `grep -rn '\[Ignore' ValorantAppTests` lists them). Never treat an
`[Ignore]`d area as covered, and remove the `[Ignore]` in the same change that fixes it.

## CI
`.github/workflows/ci.yml` runs restore, build (Release) and test on Linux for every PR and for pushes to `main` and
`develop`. It uses no secrets and must stay that way: the suite is hermetic by design. If CI is red, reproduce locally
with the same three commands (`dotnet restore`, `dotnet build -c Release`, `dotnet test -c Release`). Linux-only
failures are most likely path case, or time zone ids (the code uses the Windows id `"Eastern Standard Time"`,
which needs ICU/tzdata on Linux).

## Coverage
Generate code coverage locally using the Coverlet collector:
```bash
dotnet test --collect:"XPlat Code Coverage"
```
The Cobertura report is output to `TestResults/<guid>/coverage.cobertura.xml`.

Notes:
- `OutOfProcessE2ETests` starts the application as a separate child process, so code executed out-of-process is not counted by the in-process coverage collector.
- In CI, the test step collects coverage and an inline script prints a per-file and overall line/branch summary to the GitHub Actions job summary (`$GITHUB_STEP_SUMMARY`). The Cobertura XML is also uploaded as a workflow artifact.

## Safety: tests can never touch prod
`ValorantAppTests/TestSetup.cs` runs once per test run and:
- sets `DbSettings.SqlServerEnabled = false`, so every SQL Server write is skipped or a no-op, and
- points `DbSettings.Sqlite` at a throwaway temp file with the schema created.

- the test build never contains `ValorantApp.dll.config` (guarded by `DbSettingsTests.AppConfig_IsNotCopiedIntoTestOutput`), and tests never read `dotnet user-secrets` or the prod `<env-file>`.

Never read `dotnet user-secrets` or `<env-file>` from a test. The **only** way a test may enable SQL Server is `SqlServerContainer.Enable()`
(`ValorantAppTests/SqlServerContainer.cs`): it starts a throwaway SQL Server 2022 in Docker (Testcontainers, same image
as the NAS), applies `db/sqlserver/*.sql`, refuses any non-local server, and returns a scope that turns SQL Server
back off. Use it from `[TestInitialize]`/`[TestCleanup]` in a `[TestCategory("SqlServer")]` class, as
`SqlServerDualWriteTests` does. Never set `DbSettings.SqlServerEnabled = true` or `DbSettings.SqlServer` directly. `DbSettings` (in
`ValorantApp/Database/Extensions/DbSettings.cs`) defaults `SqlServerEnabled` to `false` (SQLite-only in production too).

**Never start the real executable without `VALORANTAPP_TESTMODE=1` from a test or script.** In `Production`, any
`VALORANTAPP_TESTMODE`-family variable makes startup refuse. See "Test mode" below.

## What exists
| Layer | Files in `ValorantAppTests/` | Notes |
|---|---|---|
| Unit | `EpisodeActTests`, `EnumMappingTests`, `TimerUtilsTests`, `AppStartupTests` (option parsing) | Pure logic. Pin *current* behavior, including known-stale data. |
| Persisted-enum guard | `PersistedEnumTests` | Pins integer values of `Agents`, `EventType`, `Team`. Appending is allowed; reorder/delete/insert fails. Add new `Agents` members here when adding content. |
| Characterization | `MatchCreateFromJsonTests` | Golden values for `MatchesExtension`/`MatchStatsExtension.CreateFromJson`. Some pin suspected bugs (marked `NOTE: possible bug`, tracked in issue #140). When you fix one, update the pinned value. |
| API client | `HenrikApiTests` | Mocked HTTP + JSON fixtures in `MockJsonResponse/`. Old and due for a refactor. |
| Component | `DbSettingsTests`, `DevToolsTests`, `BaseValorantProgramTests`, `LinkCommandServiceTests`, `AppStartupTests` (DI composition) | Real DAOs against the temp SQLite DB, `RecordingNotifier` for Discord. `LinkCommandServiceTests` pins every message of `/addme`, `/addchannel`, `/deletechannel`, `/deleteuser`. |
| End-to-end (in-process) | `PollTickE2ETests`, `DailyReportE2ETests` | Real engine, stubbed `HenrikApiClient` HTTP client, temp SQLite, `RecordingNotifier`, and an injected clock. Poll tick: new match stored and posted once, same match polled twice posts once, two tracked players post one combined recap, the 3-day cutoff on both sides. Daily job: the exact report window boundaries and the act-end report. |
| End-to-end (out-of-process) | `OutOfProcessE2ETests` | Starts the real `ValorantApp.dll` as a child process in test mode, with a fake HenrikDev server on loopback (`HttpListener`) and a seeded temp SQLite file. Asserts what lands in the recorder file and the DB, that a re-polled match is not posted twice, and that test mode refuses a non-loopback URL. This is the "build it, run it, prove it works" check for agents. The helper always sets `VALORANTAPP_TESTMODE=1`; never add a test that launches the executable without it. |
| Snapshot | `EmbedSnapshotTests` | Approval-style snapshot tests of full Discord embeds (single/combined non-comp recaps, competitive recaps, tier changes, daily and act reports). |
| Real Discord (local only) | `RealDiscordSmokeTests` | Opt-in, see below. Skipped by default and in CI. |

Shared helpers: `RecordingNotifier` (fake `IDiscordNotifier`: records sent embeds and statuses), `FixedTimeProvider`
(test clock), `TestSetup`.

## Seams (how production code is made testable)
- `DbSettings` (`Sqlite`, `SqlServer`, `SqlServerEnabled`): swap/disable databases.
- `IDiscordNotifier` / `DiscordNotifier`: all outbound Discord posts and the bot status go through it.
- `BaseValorantProgram.Start()` starts the timers (called from `RunBotAsync`); the constructor does not.
  `internal RunPollTickAsync()` and `RunDailyCheckAsync()` run one tick/daily job on demand
  (`InternalsVisibleTo ValorantAppTests`). Exceptions propagate, unlike the timer wrappers.
- `TimeProvider` (optional constructor argument, system clock by default): the 3-day cutoff, the daily report window,
  the act-end check, the tier-change season lookup and the daily timer start all read it. Slash-command time reads
  (`DiscordBotSlashCommands`) and `EpisodeActInfos.cs:83` still use the system clock.
- `LinkCommandService`: the logic of the linking slash commands, with plain ids/names in and a `CommandResult` out.
  The slash handlers only translate the Discord interaction and show the result.
- `AppOptions` + `ValorantApp.BuildServices(options)`: startup options and a testable service container (it constructs
  the Discord client but never connects).
- `DevToolsExtension.DeleteMatchEverywhere(matchId)` / `GetLatestMatchIdForUser(puuid)`: "forget" a match so the
  poller re-processes it.

## Test mode (running the real executable without Discord)
Opt-in with `VALORANTAPP_TESTMODE=1`; fails closed (`ValorantApp/AppOptions.cs`). It requires:
- `VALORANTAPP_SQLITE_PATH`: the SQLite file to use (never falls back to the configured database),
- `VALORANTAPP_HENRIK_URL`: must be a **loopback** http(s) URL (a fake server),
- `VALORANTAPP_RECORD_PATH`: a JSON-lines file where `JsonLinesNotifier` appends every embed and status,
- optional `VALORANTAPP_POLL_INITIAL_DELAY_MS` / `VALORANTAPP_POLL_INTERVAL_MS` (default 200 ms / 500 ms),
- optional `VALORANTAPP_NOW`: a frozen ISO-8601 UTC clock for the program (e.g. `2026-01-15T11:30:00Z`),
- optional `VALORANTAPP_MANUAL=1`: don't start the timers; drive the process from stdin instead with `poll` (one poll
  tick), `daily` (the 11:00 UTC job) and `quit`. Each command runs to completion and is answered with
  `OK <command>` or `ERR <command>: <exception>`. This is what the replay uses.

In test mode the app never reads bot tokens or `Henrik:ApiKey` (nor user-secrets or `<env-file>`), never logs into Discord, and disables SQL Server writes.
It prints `READY` once started (timers running, or waiting for commands in manual mode), then blocks until
stdin is closed. Outside test mode these variables must not
be set: startup throws if they are, so they can never look like production overrides.

## Real Discord smoke test (local only)
`RealDiscordSmokeTests` posts one embed through the real `DiscordNotifier`, reads it back, deletes it, and sets the
status. It checks what fakes cannot (the real client against real Discord). It does not read `dotnet user-secrets`
or `<env-file>`; it is skipped unless you set:
- `VALORANTAPP_SMOKE_BOT_TOKEN`: the **dev** bot token, and
- `VALORANTAPP_SMOKE_CHANNEL_ID`: a channel in your dev server the bot can post in.

It refuses to run as a bot whose name does not contain "develop" (override with `VALORANTAPP_SMOKE_ALLOW_ANY_BOT=1`
only if you know why). Run just it with `dotnet test --filter TestCategory=RealDiscord`. Slash commands cannot be
triggered by a bot, so their logic is tested through `LinkCommandService` instead.

## Snapshot tests
`ValorantAppTests/EmbedSnapshotTests.cs` runs approval-style tests of complete Discord embeds across all primary bot notifications (non-competitive single recap, two-player combined recap, competitive recap, competitive promotion and demotion tier-change embeds, daily report summary, and act-end report).
- Embed snapshots are serialized to indented JSON capturing all visible fields: `title`, `description`, `url`, `color`, `thumbnailUrl`, `imageUrl`, `author`, `footer`, `timestampPresence`, and `fields` (name/value/inline).
- Approved baselines live in `ValorantAppTests/Snapshots/*.approved.json` and copy to the build output directory via `ValorantAppTests.csproj`.
- If an approved file is missing or differs from test output, `<name>.received.json` is written next to it and the test fails with a clear message.
- To generate or update approved snapshots, set `VALORANTAPP_UPDATE_SNAPSHOTS=1` and run the tests:
  ```bash
  VALORANTAPP_UPDATE_SNAPSHOTS=1 dotnet test --filter EmbedSnapshotTests
  ```
- All snapshots are deterministic: they use injected `FixedTimeProvider` instances and fake fixtures with no wall-clock dependencies or randomized identifiers.

## Recorded API fixtures (contract tests)
`ValorantAppTests/MockJsonResponse/Recorded/` holds real HenrikDev responses (2026-11) with every identity replaced by
consistent fakes. See its README for the file list and the refresh steps (`tools/fixtures/fetch_henrik_fixtures.sh`,
then `tools/fixtures/scrub_henrik_fixtures.py`, which refuses to write if any real identifier survives). Raw files never
go in the repo. `RecordedFixtureContractTests` runs the real parsing and processing over them, so a HenrikDev format
change fails a test. Refresh roughly monthly, or when the API announces changes.

## Old-vs-new replay (does this change alter any post?)
```bash
python -I tools/replay/replay.py --base develop --db <copy of a prod myDatabase.db>   # head = current working tree
```
Builds both versions, runs each in manual test mode (`VALORANTAPP_MANUAL=1`, frozen clock `VALORANTAPP_NOW`) on its own
copy of the database, with `tools/replay/fake_henrik.py` giving every tracked user a recorded match, then runs the daily
report and diffs every post. Exit 0 = identical, 1 = different (see `diff.txt`), 2 = harness error. Use it for refactors
(expect IDENTICAL) and to review the exact effect of intended changes. The database copy and the output hold real
names: both must be outside the repo (the script enforces it). The owner provides the copy; agents never fetch it.

**In CI** (`replay` job in `.github/workflows/ci.yml`, pull requests only) the same replay runs against the PR's base
branch on a generated fake database (`--synthetic`: `tools/replay/make_synthetic_db.py`, 30 fake users, 3 channels, 90
days of history, deterministic). The job summary says IDENTICAL or shows the diff, and the full output is uploaded as
the `replay-output` artifact. Changed posts don't fail the job, because a reviewer judges whether they were intended.
New errors in the PR's version, or a broken harness, do. If the base predates manual test mode the job reports SKIPPED.
The local real-data run (above) is still worth doing before deploys and for risky changes.

## Test-weakening guard
```bash
python -I tools/agent/check_test_weakening.py --base develop      # merge-base(develop, HEAD) vs the working tree
```
Exit 0 = clean, 1 = findings, 2 = error. Lists removed or rewritten assertions (moved or renamed ones don't count),
new `[Ignore]`/`Assert.Inconclusive` (including `[TestMethod, Ignore]`), net-removed test methods/data rows, deleted
test files, and re-approved or deleted snapshots. Untracked new test files are included. The `test-guard` CI job runs it on every PR and only warns: a finding can be
intended (quarantining a known bug, an intended output change), but the PR description must say why. It is a text
heuristic, so it can't see a weakened fixture or a widened tolerance in a helper. Review those by hand.

## Writing tests
- **Static state:** DAOs are static and the temp DB is shared across the run, so tests must not run in parallel
  (MSTest is sequential by default; don't add `[Parallelize]`; E2E classes are `[DoNotParallelize]`) and must **clean up
  what they insert** (use `try/finally`).
- **Seed before constructing the program.** `BaseValorantProgram` loads users in its constructor and caches channel
  ids on first read.
- **Fixtures are old.** The poller drops matches older than 3 days, so rewrite a fixture's start time before serving
  it (or fix the clock). Prefer the non-competitive Swiftplay fixture (`Matches_10_31_2023.json`) for poll-tick tests:
  competitive matches also need an mmr-history response (see `CompetitiveE2ETests`) and enter the heatmap code path (skipped while `SqlServerEnabled` is `false`). The
  daily report only counts **competitive** matches, so its tests use the competitive fixture seeded straight into SQLite.
- **Time:** inject a `FixedTimeProvider` instead of relying on the real date.
- **E2E recipe** (copy `PollTickE2ETests`): seed via DAOs, build the program with `RecordingNotifier` and a
  `Mock<IHttpClientFactory>` returning an `HttpClient` over a stub handler (route by path; unknown endpoints return
  404, which `HenrikApi` tolerates), call `RunPollTickAsync()`, assert, then clean up in `finally`
  (`DevToolsExtension.DeleteMatchEverywhere` + remove the seeded user/channel).
- A "does not happen" assertion (e.g. no duplicate post) must also prove the action was attempted (e.g. the second
  tick really polled), or it passes trivially. Mutation-check new tests: break the production behavior in a
  throwaway worktree and confirm the test fails.
- Don't "fix" a characterization test to what you think is right; fix the code (and the issue), then update it.

## Manual validation on the dev bot (until more is automated)
Run in `Development` (the default when `VALORANTAPP_ENV` is unset, using `dotnet user-secrets` + local SQLite DB;
attach a debugger if pausing at breakpoints). Never run with `VALORANTAPP_ENV=Production` or prod secrets from a dev machine.
1. Start the bot. Expect `ShameBotDevelop is connected!` and `Registered global commands: ...` in `logs.txt`
   (next to the binary), then `Poll tick finished in ...` one minute later and every ~30 s.
2. `/devdeletematch` (bot owner only, dev only) forgets your latest stored match in SQLite (and SQL Server if enabled); the
   poller re-posts it on the next tick if it is still your latest match and under 3 days old.

## Not covered yet
- `/heatmap` and the other heatmap commands (unfinished, owner-only, still inside `DiscordBotSlashCommands`).
- Slash-command wiring itself (option parsing, embed building in `DiscordBotSlashCommands`): bots can't trigger slash
  commands, so only the logic behind them is tested (`LinkCommandService`, `MmrCommandService`). Check on the dev bot.
- Two tracked players in the same match in the replay: `fake_henrik.py` gives each user their own match, so combined
  recaps are only covered in-process (`RoutingE2ETests`, `EmbedSnapshotTests`).
- Whatever the `[Ignore]`d tests pin (see Commands above).
