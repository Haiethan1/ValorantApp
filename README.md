# Valorant Discord Match Tracker ("shamebot")

A Discord bot that tracks Valorant matches for a group of friends, stores their stats, and posts
match recaps, rank changes, and daily summaries to Discord servers. It's been running 24/7 since 2023,
on a Raspberry Pi and now in Docker on a home NAS.

## Features
- `/addme` links your Riot ID; `/addchannel` subscribes a channel to your matches
- Automatic match polling (HenrikDev API) with recap embeds: K/D/A, headshot %, multikills, RR change,
  and roast-worthy stats
- Rank promotion/demotion announcements and daily reports (11:00 UTC)
- `/help` lists available commands and their descriptions
- `/mmr` for current rank
- Multi-server support: any number of Discord servers and channels per player
- (WIP) `/heatmap`: per-round kill positions

## Quick start (development)
Requirements: .NET 10 SDK, a Discord bot token (separate **dev** bot recommended), a
[HenrikDev API key](https://docs.henrikdev.xyz).

```bash
git clone git@github.com:Haiethan1/ValorantApp.git && cd ValorantApp
dotnet user-secrets set "Discord:BotToken" "<your-dev-bot-token>" --project ValorantApp
dotnet user-secrets set "Henrik:ApiKey" "<your-henrik-api-key>" --project ValorantApp
dotnet build
dotnet test
dotnet run --project ValorantApp
```
`VALORANTAPP_ENV` defaults to `Development` when unset (using `dotnet user-secrets`); `VALORANTAPP_ENV=Production`
selects prod via `VALORANTAPP_`-prefixed environment variables. With no secrets set, `dotnet run` refuses to start.
The SQLite database (`myDatabase.db`) is created automatically in the working directory.

## How it works
```
Discord ◄──► ValorantApp (.NET 10 in Docker on a NAS) ──► HenrikDev Valorant API
                 └─► SQLite
```
Every 30 s the poller checks 15 tracked players (round-robin) for new matches. That keeps it
inside HenrikDev's rate limit while leaving headroom for slash commands. With ~30 players, a match
is usually posted within about 2 minutes of ending.

More detail:
- [docs/architecture.md](docs/architecture.md): components, runtime loops, commands, API usage
- [docs/data-model.md](docs/data-model.md): database schema and migrations (`db/`)
- [docs/hosting.md](docs/hosting.md): dev/prod environments, deploying to the NAS, logs, backups
- [docs/backlog.md](docs/backlog.md): known issues and tech debt

## Tech stack
C# / .NET 10 · Discord.Net · Microsoft.Data.Sqlite · Serilog ·
OpenTelemetry · MSTest + Moq · deployed as a `linux-x64` Docker image to a home NAS.

## Working on this repo with AI
Agent instructions live in [AGENTS.md](AGENTS.md) (imported by `CLAUDE.md`). Repeatable workflows are
skills in `.claude/skills/`: `update-game-content` (new agents/maps/modes/acts) and `deploy-nas`.

## Contributing
Branches and commits are prefixed with the GitHub issue: `VAL-<issue#>` (e.g. `VAL-64: Added ...`).
Feature branches → PR into `develop` → `develop` merged into `main` for releases.

## Notes
I definitely learned a lot with this. From database table design choices to setting up a service
from scratch, it was a fun ride. The community we've built around Valorant and this match tracker
really fueled me to work hard on it and keep improving it. The hype around Valorant has died down
for our group, but this match tracker will (hopefully) remain in the hearts of many.

The original codebase (2023–2025) was written without AI. Since late 2026 the project has been
revived with AI-assisted development.
