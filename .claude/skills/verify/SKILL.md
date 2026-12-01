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
| owner | replay on a real DB copy (`tools/replay/replay.py --db`), dev-bot run in Discord | Risky changes and visible behavior changes. Ask the user and give exact steps. Never fetch prod data yourself. |

## Reading the verdict
- **FAIL** (build, tests, replay harness error): not done. Fix it without weakening tests.
- **Guard findings**: each needs a reason in the PR description (an intended behavior change, or a known bug quarantined
  with an issue link). Otherwise restore the test.
- **Replay DIFFERENT**: list every changed post in the PR and say why it's intended. A refactor must be IDENTICAL.
- Paste the whole block into the PR description. Don't summarize it as "tests pass".

## Stop hook
`.claude/settings.json` runs `verify.py --hook` when Claude stops. It skips instantly when no code changed since the
last green run. Otherwise it runs the quick tier and blocks the stop with the failures (up to 3 attempts on the same
state, then it lets you stop and says the change is NOT verified). Tests that pass while the suite was weakened block
once and ask for a justification. State lives in `.git/verify-hook.json` (per worktree). Delete it to reset.
