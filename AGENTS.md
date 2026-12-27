# AGENTS.md: ValorantApp ("shamebot")

Instructions for AI coding agents (Claude Code, Antigravity/Gemini, etc.). `CLAUDE.md` imports this file.
Read the linked docs before non-trivial changes. They hold the context that isn't obvious from the code.

## What this is
A 24/7 .NET 10 console app that polls the HenrikDev Valorant API for tracked players, stores match
stats, and posts match recaps and daily reports to Discord channels. It's a personal project for a
small friend group (~30 tracked players). It runs in **production in Docker on a home NAS** and is live,
so treat prod data and deploys with care.

- Architecture & runtime flow: [docs/architecture.md](docs/architecture.md)
- Databases, schema, migration history: [docs/data-model.md](docs/data-model.md)
- Dev/prod hosting, deploy, logs, backups: [docs/hosting.md](docs/hosting.md)
- Testing and validation (what exists, safety rules, how to write tests): [docs/testing.md](docs/testing.md)
- Known issues, half-finished features, tech debt, planned work: [docs/backlog.md](docs/backlog.md)
- Design plans for upcoming work: [docs/plans/](docs/plans/)

## Commands
```bash
dotnet build                      # from repo root (ValorantApp.sln)
dotnet test                       # MSTest + Moq; some tests are [Ignore]d on purpose (see docs/testing.md)
dotnet run --project ValorantApp  # uses Development env + dotnet user-secrets; connects to Discord!
dotnet publish ValorantApp -p:PublishProfile=FolderProfile   # linux-arm64 build for the retired Pi (prod is the Docker image)
```
Running the app logs into Discord with a real bot token and starts polling. `Development` is the default
(`VALORANTAPP_ENV=Production` selects prod); never run with prod secrets or `VALORANTAPP_ENV=Production`
from a dev machine (two instances would double-post). Dev vs prod selection is explained below.

## Layout
```
ValorantApp/
  Program.cs                 entry point, DI wiring, Discord login, slash-command registration
  Valorant/BaseValorantProgram.cs   core engine: polling loop, match processing, daily reports
  Valorant/BaseValorantUser.cs      a tracked player (wraps HenrikApi)
  Valorant/Enums/            Agents, Maps, Modes, ranks, emojis (game content lives here)
  Valorant/Helpers/          EpisodeActInfos (hardcoded episode/act dates), constants
  HenrikApi.cs, HenrikJson/  HenrikDev API client + JSON models
  DiscordBot/                DiscordBotSlashCommands.cs, command services, outbox dispatcher
  Database/Tables/           row models; Database/Extensions/ static DAO classes (raw ADO.NET SQL)
  GenericExtensions/, GenericUtils/  helpers (SQL retry, HTTP logging, timers)
ValorantAppTests/            MSTest: unit, component, and end-to-end tests; JSON fixtures in MockJsonResponse/
db/                          SQLite migration history and queries, applied by hand
docs/                        project knowledge for humans and agents
```

## Critical rules / gotchas
- **No direct prod access.** Never SSH to the NAS or the Pi, or connect to the NAS SQL Server yourself. When you
  need prod logs, data, or state, give the user exact commands to run and ask for the output. Work on
  copies (e.g. a downloaded `myDatabase.db`), never live data.
- **Host-specific values** (IPs, paths, ports, aliases) are in `docs/hosting.local.md`, which is
  gitignored and exists only on the owner's machine. `docs/hosting.md` uses `<placeholders>` for them.
  Never copy those values into committed files (public repo). Cloud agents won't have the file and
  don't need it.
- **Dev vs prod is `VALORANTAPP_ENV`.** Defaults to `Development` when unset; `VALORANTAPP_ENV=Production`
  selects prod. (`Debugger.IsAttached` is only used by the poll watchdog in `BaseValorantProgram` so
  breakpoints don't trigger a restart.)
- **Secrets live outside the repo.** Dev uses `dotnet user-secrets` (keys `Discord:BotToken`,
  `Henrik:ApiKey`, optional `ConnectionStrings:Sqlite`, loaded only in `Development`). Prod uses
  `VALORANTAPP_`-prefixed environment variables (`VALORANTAPP_Discord__BotToken`,
  `VALORANTAPP_Henrik__ApiKey`) from a `chmod 600` systemd `EnvironmentFile`. With no secrets set,
  `dotnet run` refuses to start (logs missing key names, never values). In `Production`, any
  `VALORANTAPP_TESTMODE`-family variable also refuses startup. **Never commit real values, and never
  print them.** (`App.config` was removed in #212; old copies in build output or release backups may hold
  secrets, so don't open any `*.dll.config`.)
- **Enums are persisted as integers** (e.g. `Agents` → `MatchPlayers.agent TINYINT`, `TeamEnum`,
  `EventTypeEnum`). **Only append new members at the end, before nothing else. Never reorder,
  insert, or delete.** (`Maps` and `Modes` are stored as text, but keep the same discipline.)
- **SQLite-only.** SQLite (`myDatabase.db`, next to the binary) is the only database (SQL Server support and heatmap collection were removed in #195). Schema changes only need SQLite DDL, a `db/sqlite/` migration script, and model and DAO updates. See [docs/data-model.md](docs/data-model.md).
- **Everything stored needs a cleanup path.** A new table, file, backup, queue or Job history says how it is pruned after a period of time (and has a test), or why it stays bounded. Found late on the outbox table (#272).
- **HenrikDev rate limit** (~90 req/min on the key). The poller does 15 users per 30s tick. Don't add
  per-user API calls inside loops without accounting for the budget.
- **Slash commands are registered globally** on every startup (`BulkOverwriteGlobalApplicationCommandsAsync`).
  Global command changes can take time to propagate in Discord.
- Timezone handling: stored match times are UTC. Daily report fires at 11:00 UTC.

## Agent loop rules
These keep autonomous work honest. A passing check only means the outputs matched. It doesn't mean the fix is good enough to ship.
- **Never weaken the suite to get green.** Don't delete or loosen an assertion, add `[Ignore]`/`Assert.Inconclusive`, or
  re-approve a snapshot unless the issue calls for that behavior change, and say why in the PR description.
  `python -I tools/agent/check_test_weakening.py --base develop` lists every such change (CI runs it on PRs).
- **A bug fix ships with a test that fails on the old code.** Prefer extending an existing E2E/snapshot/contract test.
- **Preserve current behavior unless the issue says otherwise.** Don't guess at intended behavior. If the code and the
  issue disagree, stop and ask in the PR/issue rather than picking one.
- **No hardcoded stand-ins for missing plumbing** (copied data, magic IDs, special cases keyed to a fixture). If the
  right fix needs something that doesn't exist yet, say so and stop.
- **Definition of done:** `python -I tools/agent/verify.py` (skill `verify`) says PASS, every guard finding and replay
  difference is explained, and its verdict block is in the PR description. A Stop hook runs the quick tier automatically when code changed.
- **Blocked on the owner? Say so in one line.** (During a release run, see "Release runs" below: label the PR `needs-owner` and keep going on other issues instead of stopping.) If only the owner can unblock you (an upload, a decision, access you
  don't have), stop, explain what you need and why, and end your message with `NEEDS-OWNER: <exactly what you need>`.
  The Stop hook still runs its check. If the check fails, it lets you stop and tells the owner the change is not
  verified. Never use it to skip a failure you could fix.
- **Turn corrections into checks.** When the owner corrects you, propose where that lesson belongs: a rule here, a test,
  or an analyzer/CI check. Prefer the check.

## Planning
- **All work belongs to a planned release.** Umbrella issue #179 (`Umbrella: ValorantApp roadmap`) lists releases under `## Releases`;
  each release issue (`Roadmap: vX.Y.Z`) has a `Goal:` line and lists work issues under `## Up next`. Under both headings every list
  line is `1. #123 short note`. A work issue has a `## Done when` checklist.
- An open issue in no release is **backlog**. Add backlog to upcoming releases only, never the active one (the first open release)
  unless the owner says so.
  Don't start backlog work unless the owner asks.
- **Exception:** urgent prod bugs (the owner labels them `bug` + `urgent`) don't wait for a release.
- **New issues:** search open and closed issues first. Write the problem, then `## Done when`; where the owner must decide something,
  make that an item. Then place it:
  - The owner asked for the work: add it to the release they name (the active one only if they say so). If they named none, propose an upcoming one and ask.
  - You found it yourself (follow-up, bug, idea): leave it in the backlog and tell the owner which release it would fit.
    Unattended workers do the same in their report.
  - If it looks like an urgent prod bug, say so at once and ask the owner to label it.
  - A new release (next minor version, listed on #179) only when the owner agrees. Closing a release is the owner's.
  - Never add the `urgent` label. `agent:ready` is the owner's approval: add it only through the owner's `ready-release` skill,
    after they approve the list.

## Release runs
When the owner names a release scope (an ordered list of issues, normally a release issue listed on #179), work through it without waiting for them.
- **Per issue:** branch `VAL-<n>` from `develop` (from an unmerged branch only when stacking, below), implement, run
  `python -I tools/agent/verify.py`, open the PR, review it per [REVIEW.md](REVIEW.md) (the owner's `ship-issue` skill runs the loop).
  Merge only what the "Who merges" rules below allow.
- **Stacked PRs (at most three in a stack):** stack when the owner asks, or when the lower PR has passed CI and its reviews and only
  waits for the owner's merge. Without the owner asking, don't stack on a PR that still needs a decision, has failing checks,
  may change in review or came from another contributor. Base the PR on the lower branch and never merge it while its base is not `develop`.
  `linked-issue` runs once it points at `develop`; then close and reopen it so CI runs against `develop`. A change lower down
  must be merged up, and needs both reviews again.
- **Blocked on the owner** (owner-merge files, a decision, a secret, an upload, QA only they can do): label the PR `needs-owner`, add a
  "Needs the owner" section saying exactly what is needed, and **keep working on the next issue**. Never use `--admin` or change rules to get past it.
  If the next issue depends on the blocked one, stack on it if the rule above allows; otherwise say so on the PR and pick an independent issue.
- **Status:** keep one running comment on #179 (done / in review / needs-owner with PR links / next).
- **Releases stay the owner's:** never merge the `develop` to `main` PR; the owner does a final QA pass first. Only the user-triggered `deploy-nas` skill opens it (never on your own).

## Conventions
- Branches & commits: `VAL-<github issue #>` (e.g. branch `VAL-64`, commit `VAL-64: Added ...`).
  Every change to the repo has an issue: if none exists, create one first with the context and decisions behind it.
- Every PR into `develop` links the issue and closes it (`Closes #N` in the description). CI checks this (`linked-issue`).
- Flow: feature branch → PR into `develop` → `develop` merged into `main` for releases.
- **Releases are batched, not one per issue.** Merged issues accumulate on `develop`; the owner asks for a release when a useful batch
  is there. Cut one early only for a prod bug or a change with a deploy step the owner wants soon. Agents open the
  `develop` → `main` PR only when the owner runs `/deploy-nas`, and never merge it.
- **Who merges** (rubric: [REVIEW.md](REVIEW.md)). **Only the owner merges into `main`**, after manual QA:
  a merge there publishes the image prod pulls.
  - Claude may merge into `develop` (merge commit) any PR where **all** of these hold, whatever files or kind of change:
    - every CI job on the PR finished green (`build-and-test`, `linked-issue`, `docker`, `digest-tools`, `test-guard`, `replay`);
    - the test-weakening guard has no findings, and the replay is IDENTICAL, DIFFERENT with every difference
      explained by the issue and the PR, or not needed because no app code changed. SKIPPED never counts
      (**CI is green either way, so read both results**);
    - two reviewers other than the authoring session both posted `VERDICT: ok` for the PR's current head commit. One exception:
      when the queue script reports Gemini is out, one fresh Claude review is enough for a PR that isn't high-impact
      (the `high-impact` label, or a file in `.github/high-impact-paths.txt`). A high-impact PR waits for both.
      Workers never decide that Gemini is out, and until `queue merge` supports this path every merge needs both;
    - nothing in the list below applies. A bug fix also has a test that failed before (say so in the PR).
  - **The owner merges** a PR that touches a file in `.github/protected-paths.txt` (CI, agent rules, the checks and
    what they compare against) or does either of these to files the list misses:
    - changes what an agent may do, or what CI or the checks verify;
    - weakens tests: changed or removed assertions, snapshots, test helpers or fixtures, and any `*.csproj` or setting
      change that excludes or skips tests. One exception, to this bullet and the one above: adding the name of a new slash
      command that the linked issue asks for to the exact expected name list in `SlashCommandHandlerTests`, with the
      assertion and every existing entry unchanged, is not weakening.
  - Everything else may merge into `develop`, because the owner checks it before it reaches `main`. A change to visible
    Discord behavior, the database schema, data deletion, persisted enums, secrets, startup checks, rate limits or
    deploy files needs a `## Check before release` section in its PR: what changed, how to check it, any deploy step.
  - The release PR is the owner's first look at what Claude merged: it lists each merged change and copies every
    `## Check before release` section (add them if one is open, otherwise to the #179 status comment).
- C# style: existing code uses file-scoped classes in block namespaces, `PascalCase` public members,
  static extension classes for DAO and enum helpers. Match the surrounding style. No reformatting churn.
- Backlog lives in GitHub issues (`gh issue list`).

## Common workflows
- New agent / map / game mode / episode-act → skill `update-game-content` (`.claude/skills/`).
- Deploying to prod (NAS) → skill `deploy-nas` (user-triggered only, never deploy on your own).
- Validating a change: build, `dotnet test`, then (for behavior changes) run against the **dev** bot/Discord server
  (`Development` is the default; attach a debugger if pausing at breakpoints so the poll watchdog doesn't restart)
  (see docs/hosting.md#development). How tests are organized, the safety rules (tests can
  never reach SQL Server or prod), and how to write them: [docs/testing.md](docs/testing.md).
- Refactors and other changes that shouldn't alter output: run the old-vs-new replay (`tools/replay/replay.py`, see
  docs/testing.md) with a DB copy the owner provides, and report whether it's IDENTICAL.
- Re-triggering a recap on the dev bot: the dev-only slash command `/devdeletematch` (registered only in
  `Development`, bot-owner only) deletes your latest stored match from SQLite so the poller re-posts it on the next tick. Logic lives in `Database/Extensions/DevToolsExtension.cs`.