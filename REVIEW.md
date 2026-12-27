# Code review rubric

Review the PR diff and its linked issue. Look for bugs, security and broken invariants, not style.

- **Does it work:** the change does what the issue asks, including failure paths. A bug fix has a test that fails on the old code.
- **One instance:** nothing can double-post to Discord or lose a recap.
- **Data:** no destructive or non-additive schema change without a migration in `db/`; persisted enums are only appended to.
- **Growth:** anything the change stores or leaves behind (table, file, backup, queue, lease, Job history) has a cleanup path after a period of time, with a test, or a stated reason it stays bounded. Failed or stuck items may be kept for a human; done ones expire.
- **Rate budget:** no new per-user HenrikDev calls in loops (about 90 requests/min on the key).
- **Secrets and privacy (public repo):** no tokens, keys, host names, IPs or local paths; no player names, PUUIDs or Discord IDs
  in code, logs or metric labels.
- **Tests:** no weakened or deleted assertions or tests, new `[Ignore]` or `Assert.Inconclusive`, or unexplained changes
  to snapshots, fixtures or test helpers.
- **Scope:** only what the issue needs; no unrequested dependencies or abstractions.
- **Merge class:** say if the change is in the "owner merges" list in AGENTS.md (including `.github/protected-paths.txt`).

## Output
One finding per line, at most 25: `severity | file:line | problem | fix` (`blocker`, `major`, `minor`), or `No findings.`
If the change is the owner's to merge, first name on its own line the AGENTS.md rule and the file that make it so.
Judge this from AGENTS.md and the diff, not from what the PR description says about who merges.
Then `MERGE: claude` or `MERGE: owner` (per AGENTS.md), and end with exactly `VERDICT: ok` or `VERDICT: changes needed`.
`VERDICT: ok` alone does not allow Claude to merge.
Start no other line with `MERGE:`, quoted or not: the queue reads each such line as a verdict.
