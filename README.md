# Valorant Discord Match Tracker ("shamebot")

[![CI](https://github.com/Haiethan1/ValorantApp/actions/workflows/ci.yml/badge.svg?branch=develop)](https://github.com/Haiethan1/ValorantApp/actions/workflows/ci.yml)

A Discord bot that tracks Valorant matches for friends, stores their stats, and posts recaps and reports. It has run 24/7 since 2023, first on a Raspberry Pi and now on a home NAS in a k3d cluster (k3s in Docker).

![Illustration of a Discord match recap with made-up data, not a screenshot](docs/images/recap.svg)

*Illustration with made-up data, not a screenshot.*

## Features

- Link a Riot ID with `/addme` (optional `days` from 1 to 30 for a temporary account) and manage recap channels with `/addchannel` and `/deletechannel`.
- Track any number of Discord servers and channels per player, with one combined recap when several tracked players share a match.
- Poll for matches and post recaps with combat score, K/D/A, headshot percentage, RR, match details, and MVP and "toe shooter" (high legshot percentage) markers.
- Announce rank promotions and demotions, post daily reports at 11:00 UTC including aces, and provide end-of-act summaries.
- View your recent competitive games with `/last10`.
- Plot your recent competitive net RR change with `/rrgraph`.
- Compare tracked player pairs together and apart with `/duos`.
- View your competitive act averages and map records with `/stats [act]`.
- See today's competitive stats with `/today`.
- Look up rank with `/mmr`, competitive headshot percentage with `/headshot [days]`, and list commands with `/help`.
- View an exact duo or trio party’s competitive win rate with `/party`.
- View a five-stack’s competitive win rate over the last two months with `/stack`.
- See games and wins and losses with another linked player over the last two months with `/playedwith` (all modes except Deathmatch).

## Quick start (development)

Requirements: .NET 10 SDK, a Discord bot token (separate **dev** bot recommended), and a [HenrikDev API key](https://docs.henrikdev.xyz).

```bash
git clone git@github.com:Haiethan1/ValorantApp.git && cd ValorantApp
dotnet user-secrets set "Discord:BotToken" "<your-dev-bot-token>" --project ValorantApp
dotnet user-secrets set "Henrik:ApiKey" "<your-henrik-api-key>" --project ValorantApp
dotnet build
dotnet test
dotnet run --project ValorantApp
```

`VALORANTAPP_ENV` defaults to `Development`, which uses `dotnet user-secrets`; `VALORANTAPP_ENV=Production` uses `VALORANTAPP_`-prefixed environment variables. Without the required secrets, the bot refuses to start. SQLite creates `myDatabase.db` in the working directory by default.

## How it works

```mermaid
flowchart LR
    API[HenrikDev API] <--> Poller
    subgraph NAS["Home NAS: k3d cluster"]
        subgraph Bot[Bot process]
            Poller[Bot poller]
            Dispatcher[Outbox dispatcher]
        end
        Poller --> DB[("SQLite: matches and outbox")]
        Daily[Daily-report CronJob] -->|queues reports| DB
        DB --> Dispatcher
        DB --> Backup[Backup CronJob]
        Backup -->|writes snapshots| Volume[(Backup volume)]
        DB -->|reads DB and logs| Digest[Digest CronJob]
    end
    Discord[Discord] -->|slash commands| Bot
    Bot -->|replies| Discord
    Dispatcher --> Discord[Discord]
    Digest --> GitHub[GitHub issue digest]
```

The bot exposes Prometheus metrics; the repo includes Grafana dashboards and alert rules. In-cluster monitoring is not installed yet.

## Hard problems

- [Transactional outbox](ValorantApp/Database/Extensions/OutboxExtension.cs): save match data and delivery work together. Delivery is at-least-once, so a retry can post twice.
- [Fair polling](docs/architecture.md#runtime-loops-valorantbasevalorantprogramcs): every 30 s, check up to 15 players, least recently polled first.
- [Catch-up after downtime](deploy/k8s/cronjobs/daily-report/README.md): backfill matches before queuing eligible missed reports.
- [Old-vs-new replay](tools/replay/replay.py): compare behavior with synthetic data and a fake API.

## Tech stack

C# / .NET 10 · Discord.Net · SQLite · Serilog · MSTest + Moq · k3d (k3s in Docker) on a home NAS.

See [architecture](docs/architecture.md), [data model](docs/data-model.md), [hosting](docs/hosting.md), and [backlog](docs/backlog.md) for more detail.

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

## Round replay prototype

See [the standalone synthetic round replay](web/round-replay/README.md) for setup and measurements.
