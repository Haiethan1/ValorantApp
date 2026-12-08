# Synthetic Log Fixtures

All data in this directory is 100% synthetic/fake for testing a future log-digest script.

- `logs.txt`: ~26h synthetic main application log (`-05:00`), thinned poll ticks with a 25+ min gap, daily report, errors/stack traces, and 3 unmatched library lines.
- `apilogs.txt`: Matching ~26h synthetic HenrikDev HTTP API log (`ApiLog` scope) with 200s, 429, 404 (`errors[].code`), and 5xx responses.
- `fake_identities.json`: Manifest of all fake usernames, tags, PUUIDs, Discord snowflakes, and token-like strings used in the fixtures.

Message formats were taken from `Program.cs`, `BaseValorantProgram.cs`, `BaseValorantMatch.cs`, `HenrikApi.cs`, `MinimalHttpLogger.cs`, `LoggerExtensions.cs`, and `DiscordExtensions.cs`.
