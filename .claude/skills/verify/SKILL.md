---
name: verify
description: Verify a ValorantApp change before calling it done or opening a PR - build, tests, test-weakening guard, old-vs-new replay - and produce the verdict block for the PR description. Use after any code change, before saying work is complete, and when the user asks whether a change is safe.
---

# Verify a change

One command runs every machine check and prints a markdown verdict block:

```bash
python -I tools/agent/verify.py                      # full tier vs origin/develop (use --base for stacked branches)
python -I tools/agent/verify.py --tier quick         # build + tests without the Docker SQL Server category (~35 s)
```

## Prerequisites
- .NET 8 SDK, Python 3.10+ (stdlib only), git.
- **Docker** (Docker Desktop on Windows, running) for the `SqlServer` test category in the full tier. Without it the
  verdict says those tests were *not run*. That is not a pass: CI runs them, or ask the user to start Docker.
- The replay needs both the base and head to build. If the base predates manual test mode it reports SKIPPED.

## Tiers: what each proves
| Tier | Checks | Use for |
| --- | --- | --- |
| quick | build, tests minus SqlServer | Iterating. The Stop hook runs this automatically. |
| full | build, all tests, test-weakening guard vs base, replay on the synthetic DB if `ValorantApp/` code changed | Before saying done, and in every PR description |
| container | `python -I tools/agent/smoke_container.py`: builds the image, runs the bot against the **dev** bot with `valorantapp.env`, checks login, a poll tick, Prometheus and the Shamebot dashboard, always tears down. INCOMPLETE (exit 3) if Docker or the env files are missing | Changes to the Dockerfile, `compose.yaml`, metrics or `monitoring/`. Opt-in: needs the dev env files (docs/hosting.md#local-container-check-dev-pc) |
| owner | replay on a real DB copy (`tools/replay/replay.py --db`), dev-bot run in Discord | Risky changes and visible behavior changes. Ask the user and give exact steps. Never fetch prod data yourself. |

## Reading the verdict
- **PASS** (exit 0): every check that applies ran and passed.
- **FAIL** (exit 1: build, tests, replay harness error): not done. Fix it without weakening tests.
- **INCOMPLETE** (exit 3): something that should have run didn't (SqlServer tests without Docker, guard error, base
  not found, `--no-replay`). Not done. Fix the cause, or say plainly in the PR what wasn't run and why.
- **ERROR** (exit 2): harness problem, e.g. no dotnet.
- **Guard findings**: each needs a reason in the PR description (an intended behavior change, or a known bug quarantined
  with an issue link). Otherwise restore the test. Re-approved or deleted snapshots count as findings.
- **Replay DIFFERENT**: list every changed post in the PR and say why it's intended. A refactor must be IDENTICAL.
- Paste the whole block into the PR description. Don't summarize it as "tests pass".

## Stop hook
`.claude/settings.json` runs `verify.py --hook` when Claude stops:
- It allows the stop instantly when no code file differs from `merge-base(<base>, HEAD)` (base: `origin/develop`
  unless overridden, see below), or when the exact code state already passed. The state is a fingerprint of every tracked
  and untracked code file, so commits, branch switches and fresh clones can't make unverified code look verified.
- Otherwise it runs the quick tier. A failure blocks the stop and shows you the failures. Unchanged code isn't rebuilt
  or retested within a turn: the same result is repeated.
- If only the owner can unblock you, end your message with `NEEDS-OWNER: <what you need>` on its own line. The hook
  still runs its check. If the check fails, the stop is allowed and the owner is told the change is NOT verified
  (AGENTS.md: Agent loop rules). It never excuses unexplained test weakening, and it isn't needed when Docker is just off.
- Stacked branch? Set its base once so the guard doesn't flag the parent PR's changes:
  `git config branch.<branch>.verifyBase <parent-branch>` (or the `VERIFY_BASE` env var). `verify.py` uses it too.
- Tests that pass while the suite got weaker (guard findings) block once per set of findings and ask for a justification.
- At most 3 blocks per user turn. After that it allows the stop with a "NOT verified" warning. On a later turn the same
  failing state is re-checked once (a flake goes green) but never blocks again.
- Build and test time limits stay under the hook's 600 s budget. A timeout counts as a failure.
- State lives in the worktree's git dir (`verify-hook.json`). Delete it to reset.
- Regression tests for the hook and the guard: `python -I -m unittest discover -s tools/agent -p "test_*.py"` (CI runs them).
