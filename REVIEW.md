# Code review rubric

Review the PR diff and its linked issue. Look for bugs, security and broken invariants, not style.

- **Does it work:** the change does what the issue asks, including failure paths. A bug fix has a test that fails on the old code.
- **One instance:** nothing can double-post to Discord or lose a recap.
- **Data:** no destructive or non-additive schema change without a migration in `db/`; persisted enums are only appended to.
- **Rate budget:** no new per-user HenrikDev calls in loops (about 90 requests/min on the key).
- **Secrets and privacy (public repo):** no tokens, keys, host names, IPs or local paths; no player names, PUUIDs or Discord IDs
  in code, logs or metric labels.
- **Tests:** no weakened or deleted assertions, new `[Ignore]`, or unexplained snapshot changes.
- **Scope:** only what the issue needs; no unrequested dependencies or abstractions.
- **Merge class:** say if the change is in the "owner merges" list in AGENTS.md.

## Output
One finding per line, at most 25: `severity | file:line | problem | fix` (`blocker`, `major`, `minor`), or `No findings.`
End with exactly `VERDICT: ok` or `VERDICT: changes needed`.
