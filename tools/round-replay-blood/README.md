# Round replay converter, Blood candidate (#464)

Reads one local HenrikDev v3 match fixture and writes one round in the
[round replay format](../../docs/round-replay-format.md). It is a self-contained Blood package: it is not part of
`ValorantApp.sln`, and CI does not build or test it. Conversion needs no network, secrets, database or running bot.

## Toolchain

Blood 0.0.28 (pinned in `package.blood`) and Clang 16 or newer. The Linux build needs an x86-64-v3 CPU.

| Platform | Archive | SHA-256 |
| --- | --- | --- |
| macOS 15+ arm64 | `blood-0.0.28-macos-arm64.tar.gz` | `67037f4b13d6e8eacfd9f320dac2a02f9f6fe393263bed06d02ba281db2d9ee1` |
| Linux x86-64-v3 | `blood-0.0.28-linux-x86_64.tar.gz` | `6722f48ec0407017595c0539682077132385607710f1657e3766884a6483365b` |

Install once (this is the only step that uses the network). Linux shown; on macOS use the macOS archive and hash, and
`shasum -a 256 -c` in place of `sha256sum -c`.

```sh
a=blood-0.0.28-linux-x86_64.tar.gz
curl -fsSLO https://github.com/anomalyco/blood/releases/download/v0.0.28/$a
echo "6722f48ec0407017595c0539682077132385607710f1657e3766884a6483365b  $a" | sha256sum -c -
mkdir -p ~/.local/blood-0.0.28 && tar -xzf $a -C ~/.local/blood-0.0.28   # keep blood and std-store together
export PATH="$HOME/.local/blood-0.0.28:$PATH"
```

## Build, test, convert

From this directory. The commands are the same on both platforms.

```sh
./test.sh                                              # all tests, then CLI stdout and exit codes
blood build round_replay.main -o /tmp/round-replay     # the binary to time (#475)
/tmp/round-replay convert ../../ValorantAppTests/MockJsonResponse/Matches_10_31_2023.json 3 5
```

`dotnet test` does not need Blood. It runs `RoundReplayAnalysisTests`, which checks `cases/analysis.json` against the
bot's own rules.

## Commands

| Command | Result on stdout |
| --- | --- |
| `convert <input> <matchIndex, 0-based> <round, 1-based>` | the replay: canonical JSON, no trailing newline |
| `validate <replay>` | nothing |
| `compare <expected> <actual>` | nothing; exit 1 if unequal or either is invalid |
| `analyze <replay>` | `{"clutchers":[refs]\|null,"opener":ref\|null,"victim":ref\|null}` |
| `report <input>...` | one JSON line per match (see below) |
| `batch <passes> <listfile>` | every round of every listed file, one replay per line; `pass_ns <n>` per pass on stderr |

Exit codes are stable:

| Code | Meaning |
| --- | --- |
| 0 | ok |
| 1 | `compare`: unequal or invalid |
| 2 | usage, including a non-integer index or round |
| 3 | cannot read a file or write stdout |
| 10 | `invalid_json` |
| 11 | `invalid_input` |
| 12 | `round_not_found` |
| 13 | `unknown_player` |
| 14 | `unsupported_schema_version` |
| 15 | `invalid_replay` |

For 10-15 stdout is exactly `{"error":"<code>"}`. The replay is built in full before the first byte is written.
Diagnostics go to stderr and never include ids or input text. A caller writing to a file should check the exit code
(or write to a temporary file and rename), because a shell redirect creates the file before the program runs.

## Size and position coverage

`report ../../ValorantAppTests/MockJsonResponse/*_202*.json`. Sizes are sums over per-round replays, each gzipped on its
own with Blood's `std.compress.gzip` at its default level (6). "Positions" counts events, and snapshots, whose
`position` is not null.

| Fixture | Match | Rounds converted | Canonical bytes | Gzip bytes | Events with position | Snapshots with position |
| --- | --- | --- | --- | --- | --- | --- |
| `Matches_10_31_2023.json` | 0 | 8/8 | 61576 | 12186 | 65/65 | 373/373 |
| `Matches_10_31_2023.json` | 1 | 9/9 | 71510 | 13800 | 80/80 | 435/435 |
| `Matches_10_31_2023.json` | 2 | 4/4 | 17657 | 2992 | 36/36 | 0/0 |
| `Matches_10_31_2023.json` | 3 | 16/16 | 118497 | 24069 | 122/122 | 715/715 |
| `Matches_11_2_2023.json` | 0 | 21/21 | 161469 | 31602 | 170/170 | 969/969 |
| `Matches_11_2_2023.json` | 1 | 16/16 | 123717 | 24237 | 132/132 | 743/743 |
| `Matches_11_2_2023.json` | 2 | 21/21 | 166806 | 32539 | 179/179 | 1012/1012 |
| `Matches_11_2_2023.json` | 3 | 23/23 | 175755 | 34372 | 186/186 | 1064/1064 |
| `Matches_11_2_2023.json` | 4 | 23/23 | 173090 | 33616 | 179/179 | 1042/1042 |
| `Matches_11_4_2023.json` | 0 | 21/21 | 161496 | 31876 | 171/171 | 980/980 |
| `synthetic-partial-positions.input.json` | 0 | 1/1 | 1196 | 394 | 3/3 | 1/2 |

- The synthetic contract input is the one case with a missing position (hand-counted in `test.sh`).
- Match 2 of `Matches_10_31_2023.json` (Spike Rush) has no snapshots in the source, so there are none to place.
- The Deathmatch fixture converts nothing (`invalid_input`): its players are not on Red or Blue, which the contract rejects.
- macOS arm64 and Linux x86-64 produced byte-identical `report` output for the `Matches_*` fixtures.

## Opening duel and clutch

Neither is part of the replay format. `analyze` derives them from a finished replay, following
`MatchStatsExtension` (first bloods and `CountClutches`). `cases/analysis.json` holds five hand-checked rounds, tested
here and in C#. Opening duel and clutchers also matched the C# result on all 162 rounds of the `Matches_*` fixtures
(a one-off run, not a committed test).

Where this can differ from the bot, although no recorded round does:

- The replay has no game mode, so the bot's mode exclusions (Deathmatch and others) cannot be applied.
- Events at the same millisecond are ordered by actor and victim ref; the bot keeps source order.
- Teams come from the roster; the bot reads the team fields on each event and snapshot, which the replay does not carry.
- The round-timer cutoff applies to `time_expired`, which maps only the exact text `Round timer expired`; the bot
  ignores case.

## Choices where the contract is silent

The C# candidate (#474) may choose differently; #476 should compare.

- A `player_stats` entry with no or an empty `player_puuid` is `invalid_input`. An empty killer, victim, planter or
  defuser puuid is null.
- A wrong JSON type in a field the converter reads is `invalid_input`. Fields it does not read are not checked.
- An unpaired surrogate escape or a leading byte order mark is `invalid_json`. Nesting is limited to 64.
- With a duplicate key in the source, the last one wins, as in .NET.
- `report` stops with an error on a file that is not a match list, and counts per-round failures otherwise.

`batch` is what the [benchmark](../round-replay-bench/README.md) times.
