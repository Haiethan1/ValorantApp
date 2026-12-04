#!/usr/bin/env python3
"""Build a synthetic SQLite database matching ValorantApp's schema for digest/privacy tests.

Python 3.9+ compatible, stdlib only.
"""

import argparse
import json
import sqlite3
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Dict, List

FIXTURES_DIR = Path(__file__).resolve().parent
IDENTITIES_PATH = FIXTURES_DIR / "fake_identities.json"

# Mirror DDL from ValorantUsersExtension.cs, MatchesExtension.cs, MatchStatsExtension.cs
SCHEMA_SQL = """
CREATE TABLE IF NOT EXISTS ValorantUsers (
    val_username TEXT NOT NULL,
    val_tagname TEXT NOT NULL,
    val_affinity TEXT NOT NULL,
    val_puuid TEXT NOT NULL,
    disc_id INTEGER NOT NULL,
    PRIMARY KEY (val_puuid)
);

CREATE TABLE IF NOT EXISTS Matches (
    match_index INTEGER PRIMARY KEY AUTOINCREMENT,
    match_id TEXT UNIQUE,
    map TEXT,
    mode TEXT,
    mode_id TEXT,
    game_length INTEGER NOT NULL DEFAULT 0 CHECK(game_length >= 0),
    game_start INTEGER,
    game_start_patched_utc INTEGER,
    rounds_played INTEGER,
    blue_team_rounds_won INTEGER,
    red_team_rounds_won INTEGER,
    blue_team_average_rank INTEGER,
    red_team_average_rank INTEGER,
    blue_team_win BOOLEAN,
    season_id TEXT
);

CREATE TABLE IF NOT EXISTS MatchStats (
    match_id TEXT NOT NULL,
    val_puuid TEXT NOT NULL,
    map TEXT NOT NULL,
    mode TEXT NOT NULL,
    rounds TINYTINT NOT NULL,
    character TEXT NOT NULL,
    rr_change TINYINT,
    double_kills TINYINT NOT NULL,
    triple_kills TINYINT NOT NULL,
    quad_kills TINYINT NOT NULL,
    aces TINYINT NOT NULL,
    kills TINYINT NOT NULL,
    knife_kills TINYINT NOT NULL,
    deaths TINYINT NOT NULL,
    knife_deaths TINYINT NOT NULL,
    assists TINYINT NOT NULL,
    bodyshots REAL NOT NULL,
    headshots REAL NOT NULL,
    score SMALLINT NOT NULL,
    damage SMALLINT NOT NULL,
    c_casts TINYINT NOT NULL,
    q_casts TINYINT NOT NULL,
    e_casts TINYINT NOT NULL,
    x_casts TINYINT NOT NULL,
    damage_to_allies SMALLINT NOT NULL,
    damage_from_allies SMALLINT NOT NULL,
    game_length INTEGER NOT NULL DEFAULT 0 CHECK(game_length >= 0),
    game_start_patched TEXT,
    mvp INTEGER NOT NULL DEFAULT 0,
    current_tier TINYINT,
    team TEXT,
    new_tier TINYINT,
    PRIMARY KEY (match_id, val_puuid)
);
"""


def _load_identities() -> Dict[str, List[str]]:
    with IDENTITIES_PATH.open("r", encoding="utf-8") as fh:
        return json.load(fh)


def build(path: str) -> None:
    """Create a fresh synthetic SQLite DB at `path` populated with fake identities and matches."""
    out_path = Path(path)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    if out_path.exists():
        out_path.unlink()

    identities = _load_identities()
    usernames = identities["usernames"]
    tags = identities["tags"]
    puuids = identities["puuids"]
    snowflakes = identities["discord_snowflakes"]

    conn = sqlite3.connect(str(out_path))
    try:
        conn.executescript(SCHEMA_SQL)

        user_rows = []
        for idx, username in enumerate(usernames):
            puuid = (
                puuids[idx]
                if idx < len(puuids)
                else f"11111111-2222-3333-4444-55555555555{idx + 1}"
            )
            tag = tags[idx % len(tags)]
            disc_id = int(snowflakes[idx % len(snowflakes)])
            user_rows.append((username, tag, "na", puuid, disc_id))

        conn.executemany(
            "INSERT INTO ValorantUsers (val_username, val_tagname, val_affinity, val_puuid, disc_id) "
            "VALUES (?, ?, ?, ?, ?)",
            user_rows,
        )

        # Fixture window: 2026-11-30 10:00 to 2026-12-01 12:00 -05:00
        # (2026-11-30 15:00 UTC to 2026-12-01 17:00 UTC)
        matches: List[Dict[str, Any]] = [
            {
                "match_id": "fake-match-before-window",
                "map": "Bind",
                "mode": "Competitive",
                "mode_id": "competitive",
                "dt": datetime(2026, 11, 29, 12, 0, 0, tzinfo=timezone.utc),
                "agent": "Sage",
                "puuid": puuids[0],
            },
            {
                "match_id": "fake-match-window-1",
                "map": "Ascent",
                "mode": "Competitive",
                "mode_id": "competitive",
                "dt": datetime(2026, 11, 30, 18, 0, 0, tzinfo=timezone.utc),
                "agent": "Jett",
                "puuid": puuids[0],
            },
            {
                "match_id": "fake-match-window-2",
                "map": "Haven",
                "mode": "Unrated",
                "mode_id": "unrated",
                "dt": datetime(2026, 12, 1, 2, 30, 0, tzinfo=timezone.utc),
                "agent": "Omen",
                "puuid": puuids[1],
            },
            {
                "match_id": "fake-match-window-unknown-content",
                "map": "FakeMapX",
                "mode": "Competitive",
                "mode_id": "competitive",
                "dt": datetime(2026, 12, 1, 14, 0, 0, tzinfo=timezone.utc),
                "agent": "FakeAgentX",
                "puuid": puuids[2],
            },
        ]

        for m in matches:
            ts = int(m["dt"].timestamp())
            iso_utc = m["dt"].strftime("%Y-%m-%d %H:%M:%S")
            conn.execute(
                "INSERT INTO Matches ("
                "match_id, map, mode, mode_id, game_length, game_start, game_start_patched_utc, "
                "rounds_played, blue_team_rounds_won, red_team_rounds_won, "
                "blue_team_average_rank, red_team_average_rank, blue_team_win, season_id"
                ") VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
                (
                    m["match_id"],
                    m["map"],
                    m["mode"],
                    m["mode_id"],
                    1800,
                    ts,
                    iso_utc,
                    24,
                    13,
                    11,
                    15,
                    14,
                    1,
                    "fake-season-1",
                ),
            )
            conn.execute(
                "INSERT INTO MatchStats ("
                "match_id, val_puuid, map, mode, rounds, character, rr_change, "
                "double_kills, triple_kills, quad_kills, aces, kills, knife_kills, "
                "deaths, knife_deaths, assists, bodyshots, headshots, score, damage, "
                "c_casts, q_casts, e_casts, x_casts, damage_to_allies, damage_from_allies, "
                "game_length, game_start_patched, mvp, current_tier, team, new_tier"
                ") VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
                (
                    m["match_id"],
                    m["puuid"],
                    m["map"],
                    m["mode"],
                    24,
                    m["agent"],
                    18,
                    2,
                    1,
                    0,
                    0,
                    20,
                    0,
                    14,
                    0,
                    5,
                    30.0,
                    15.0,
                    4800,
                    3200,
                    4,
                    6,
                    8,
                    2,
                    0,
                    0,
                    1800,
                    iso_utc,
                    1,
                    15,
                    "Blue",
                    15,
                ),
            )

        conn.commit()
    finally:
        conn.close()


def main() -> int:
    parser = argparse.ArgumentParser(description="Create a synthetic ValorantApp SQLite DB.")
    parser.add_argument("out_db", help="Output SQLite database path")
    args = parser.parse_args()
    build(args.out_db)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
