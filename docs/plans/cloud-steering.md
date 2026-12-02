# Plan: starting and steering agents from anywhere (cloud sessions)

Status: **approved design; the Claude GitHub App is installed (this repo only, owner-confirmed); the environment and labels are not created yet.** Part of the agent-loop roadmap
(phase 3, "steering wheel"). Facts below come from Claude Code's docs as read on 2026-12-02; items marked
**unverified** need a check before we rely on them.

## Why
Anthropic's engineers started agents from Slack and steered them by replying in the thread. The goal here is the
same on a solo budget: start work on an issue from the phone or laptop, leave it running with the PC off, and steer
by replying, with PR comments as the audit trail.

## Which GitHub thing is which
You asked about GitHub Desktop and the phone app. Those are GitHub's own clients and aren't involved.
We need three separate things:
| Thing | What it is | Needed? |
|---|---|---|
| GitHub Desktop, GitHub mobile app | Your own clients for browsing/committing | No. Keep using them |
| **Claude GitHub App** (github.com/apps/claude) | Lets cloud sessions clone this repo, push branches, open PRs, and is required for PR auto-fix | **Yes, the one permanent change** |
| **Claude mobile app, Code tab** | Where you watch and steer cloud sessions from the phone | Yes (you may already have the Claude app) |
The docs didn't list the App's exact permission scopes (**unverified**): we read them on GitHub's install screen
before approving. `/install-github-app` is **not** confirmed to exist in your build; the browser install is the documented route.

## Requirements
- Cloud sessions need a claude.ai login (not an API key) on a plan that includes them. Usage counts against your normal limits.
- Scheduled cloud tasks are labelled research preview in the docs.

## Design

### 1. Cloud environment "valorantapp-ci" (created at claude.ai/code, owner)
- **Network: Limited, package managers allowed.** Enough for NuGet, pip and GitHub. No full internet.
- **No secrets.** The suite is hermetic (tests mock HTTP, SQL Server tests excluded), so the environment needs none.
  Env vars in an environment are readable by anyone who uses it, so we don't put anything there anyway.
- **Setup script** (Claude writes it, runs as root on Ubuntu 24.04, must finish in about 5 min and exit 0 so it is cached):
  `apt-get install dotnet-sdk-8.0` (Ubuntu's own package, so it works under Limited network; Microsoft's install script may be blocked), confirm `python3`, `dotnet restore`. Kept in the repo as `tools/cloud/setup.sh` so it's reviewed like code.
- **What the session runs:** `python -I tools/agent/verify.py` in the quick tier. The Stop hook already does this when code changes.
  The SqlServer tests and the dev-bot step are skipped (no Docker, no Discord). The PR description says so, per the existing INCOMPLETE-verdict rule.
- **Never in the cloud:** the real `App.config`, tokens, deploys, anything touching the Pi/NAS. `deploy-pi` stays user-triggered and local.

### 2. Starting work
Three ways, in the order we'll try them (the `--cloud`, `--teleport` and `/autofix-pr` commands come from the docs and are **unverified** for your build until we run them):
1. **Phone/web:** claude.ai/code or the app's Code tab, pick the repo and environment, prompt:
   "Work issue #N per AGENTS.md. Branch `VAL-N`, PR into `develop`. Stop and say NEEDS-OWNER if blocked."
2. **Terminal:** `claude --cloud "<same prompt>"`. `--teleport` pulls a running session into the local terminal.
3. **Later, optional:** an `@claude` GitHub Action for issue-comment starts. Skipped for now: each comment is a new run, not a
   reply into a live one, and it needs a secret and extra permissions. Revisit only if 1 and 2 aren't enough.
Only issues labelled `agent:ready` (once the labels exist) are started this way. The issue is the spec and names its verifier.

### 3. Steering
- **Live:** open the session in the Code tab and reply to redirect it. From a terminal, `claude -p "..." --cloud <session-id>` queues a message.
- **After the PR opens:** turn on **Auto-fix** for the PR (the PR menu in the session's Changes card, `/autofix-pr`, or just ask in the session).
  The agent watches CI and review comments, pushes clear fixes, and brings ambiguous ones back to you. It can't handle merge
  conflicts; ask it to rebase. It may reply to review threads **as your GitHub account**, labelled as Claude Code.
- **Notifications:** the docs only document push notifications for Remote Control. Whether cloud sessions push to the phone is **unverified**.
  We test it on the first run and, if not, rely on GitHub's own PR notifications (the GitHub mobile app you already have).
- **Ground rules for steering:** corrections go in PR comments, not chat, so they become data the memory loop can mine later (roadmap phase 5).

### 4. Guardrails (the existing ones still apply)
- AGENTS.md "Agent loop rules" and the test-weakening guard run in cloud sessions exactly as locally. CI's `test-guard` and `replay` jobs gate the PR.
- **Rulesets today (read via `gh api repos/.../rulesets`, 2026-12-02):** `develop-1`/`main-1` block deletion and force pushes. `develop-2` requires a PR, a status check, and
  blocks direct updates (lock). `main-2` adds signed commits, linear history and required deployments. Both `-2` rulesets let the repository **admin role bypass always**,
  so anything acting as the owner's admin identity could push directly. Which identity cloud sessions use is still unverified (first supervised run). Note for later: signed commits and
  required deployments on `main` may stop an agent from touching `main`, which is what we want. I did not read which status checks `develop-2` requires; confirm it names `build-and-test`.
- Branch protection, in general. Be realistic about what CI enforces today: `test-guard` only **warns** and `replay` does not fail on changed posts, so
  only `build-and-test` can block a merge. Require that check. "Require review" on a one-person repo blocks you, because you can't approve your own PR,
  unless admin bypass is on, and bypass would also cover an agent acting as your account. On the first supervised run we check **which identity pushes and opens the PR**
  and tighten from there. Agents never merge regardless; the real stop is that you do the merge click. **Owner action:** list what's set today (**unverified**).
- Cloud sessions push to `claude/`-prefixed branches by default (docs). Our convention is `VAL-<n>`; we state the branch name in the prompt
  and check that it is honoured on the first run.
- Agents never merge and never deploy. The owner reviews at the seam.

## Rollout (nothing permanent without your say-so)
| Step | Who | Reversible? |
|---|---|---|
| 0. Review this doc and answer the questions below | you | n/a |
| 1. Add `tools/cloud/setup.sh` to the repo (PR) | Claude | yes |
| 2. Install the Claude GitHub App on **only this repo** | you | yes (uninstall in GitHub settings) |
| 3. Create the `valorantapp-ci` environment | you, with the script | yes (delete it) |
| 4. One supervised cloud run on a small tier-A issue; check branch name, verify output, notifications | both | yes (close the PR) |
| 5. Turn on auto-fix for that PR, leave a deliberately small review comment, watch it respond | you | yes |
| 6. Create the `agent:*` labels (and `prod-fingerprint`, `prod-health` if the digest goes ahead) and use them to queue work | you / Claude | yes |

The prod digest's coordinator ([prod-digest.md](prod-digest.md)) depends on steps 2, 3 and 6 here.

## Questions for you
1. ~~Claude app on your phone~~ Confirmed signed in. The Claude GitHub App is installed (scope: this repo only, or all repos? Please tell me).
2. ~~App on this repo only~~ Confirmed. Rulesets on `develop` and `main` are the safety net (see Guardrails).
3. Is the repo's public visibility staying? It affects what we let a cloud agent see: the repo has no secrets committed, so a fresh clone is safe, but the real `App.config` is never available to it.
4. Do you want the `@claude` issue-comment route later, or is the Code tab enough?
5. Which issue is the first supervised run? (#116 was deleted.) We'll pick a small tier-A issue from the open list together.

## Not doing
Slack/Claude Tag (needs a Team or Enterprise plan), secrets in the cloud environment, unattended multi-agent fan-out in the cloud, anything that deploys.
