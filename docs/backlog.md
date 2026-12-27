# Backlog: known issues & tech debt

Feature requests live in GitHub issues (`gh issue list`).
This file covers code-level debt. When an item gets an issue, link it and remove it here.

## Next up (planned)

- [ ] **Validation, remaining pieces:**
  - Seed a local dev DB with a test user and channel mapping without touching prod.
  - Exercise slash commands end to end safely; the notifier renders embeds in test mode, but slash commands need a real user.
  - Add HenrikDev JSON fixtures for new modes and content as needed.

## Bugs / broken

- **Quarantined test:** `MatchTest_Premier_Success` in `ValorantAppTests/HenrikApiTests.cs` expects `mode=Premier`, but `HenrikApi.Match` lower-cases the mode. Resolve the expectation and remove the ignore.
- **Game content maintenance:** keep the agent, map, mode and act mappings current as new content arrives; unknown values fall back to `Unknown`.
- Rank tiers 0–2 (unranked) have no name mapping; see the ignored test in `GameContentGuardTests`.

## Tech debt

- Obsolete `MatchStats` columns for map, mode, rounds, length and start time remain in `ValorantApp/Database/Tables/MatchStats.cs`.
- **Backups (#194):** a tested restore and the off-box rclone copy remain open; [the backup README](../deploy/k8s/cronjobs/backup/README.md) covers both procedures. The owner's export of the old SQL Server data is tracked in issue #194.
- Misc TODOs: `ITable.cs`, `MatchStatsExtension.cs`, `BaseValorantProgram.cs`, `RankEmojisEnum.cs`, `StringExtensions.cs`, `HenrikApiTests.cs`.
