#!/usr/bin/env python3
"""Unit tests for tools/fixtures/scrub_henrik_fixtures.py."""
import json
import os
import subprocess
import sys
import tempfile
import unittest

SCRUBBER = os.path.join(os.path.dirname(os.path.abspath(__file__)), "scrub_henrik_fixtures.py")

OWNER_PUUID = "11111111-2222-4333-8444-555555555551"
ALLY_PUUID = "11111111-2222-4333-8444-555555555552"
OBS_PUUID = "11111111-2222-4333-8444-555555555553"
COACH_PUUID = "11111111-2222-4333-8444-555555555554"
KILL_ONLY_PUUID = "11111111-2222-4333-8444-555555555555"

MATCH_UUID = "99999999-8888-4777-8666-555555555551"
PARTY1_UUID = "88888888-7777-4666-8555-444444444441"
PARTY2_UUID = "88888888-7777-4666-8555-444444444442"
PARTY3_UUID = "88888888-7777-4666-8555-444444444443"
ROSTER1_UUID = "77777777-6666-4555-8444-333333333331"
ROSTER2_UUID = "77777777-6666-4555-8444-333333333332"


def player_ref(puuid, name, tag, team):
    return {"puuid": puuid, "name": name, "tag": tag, "team": team}


def build_v4_fixtures():
    owner = player_ref(OWNER_PUUID, "OwnerSecretName", "OWN1", "Red")
    ally = player_ref(ALLY_PUUID, "AllySecretName", "ALY2", "Red")
    kill_only = player_ref(KILL_ONLY_PUUID, "KillOnlySecret", "KTAG", "Blue")

    account_v2 = {
        "status": 200,
        "data": {
            "puuid": OWNER_PUUID,
            "region": "na",
            "account_level": 250,
            "name": "OwnerSecretName",
            "tag": "OWN1",
            "card": "card-asset-1",
            "title": "title-asset-1",
            "platforms": ["pc"],
            "updated_at": "2026-12-20T00:00:00Z",
        },
    }
    mmr_v3 = {
        "status": 200,
        "data": {
            "account": {"name": "OwnerSecretName", "tag": "OWN1", "puuid": OWNER_PUUID},
            "current": {"tier": {"id": 19, "name": "Diamond 2"}, "rr": 55},
            "latest_update": {
                "match_id": MATCH_UUID,
                "tier": {"id": 19, "name": "Diamond 2"},
                "map": {"id": "map-bind-id", "name": "Bind"},
                "season": {"id": "season-id-1", "short": "e9a3"},
                "rr": 55,
                "last_change": 18,
                "elo": 1655,
                "refunded_rr": 0,
                "was_derank_protected": False,
                "date": "2026-12-20T00:00:00Z",
            },
            "seasonal": [],
        },
    }
    mmr_history_v2 = {
        "status": 200,
        "data": {
            "account": {"name": "OwnerSecretName", "tag": "OWN1", "puuid": OWNER_PUUID},
            "history": [
                {
                    "match_id": MATCH_UUID,
                    "tier": {"id": 19, "name": "Diamond 2"},
                    "map": {"id": "map-bind-id", "name": "Bind"},
                    "season": {"id": "season-id-1", "short": "e9a3"},
                    "rr": 55,
                    "last_change": 18,
                    "elo": 1655,
                    "refunded_rr": 0,
                    "was_derank_protected": False,
                    "date": "2026-12-20T00:00:00Z",
                }
            ],
        },
    }
    matches_v4_premier = {
        "status": 200,
        "data": [
            {
                "metadata": {
                    "match_id": MATCH_UUID,
                    "map": {"id": "map-bind-id", "name": "Bind"},
                    "game_version": "release-12.0",
                    "game_length_in_ms": 1800000,
                    "started_at": "2026-12-20T00:00:00Z",
                    "is_completed": True,
                    "queue": {"id": "premier", "mode_type": "Premier", "name": "Premier"},
                    "season": {"id": "season-id-1", "short": "e9a3"},
                    "platform": "pc",
                    "party_rr_penaltys": [{"party_id": PARTY1_UUID, "penalty": 0.25}],
                    "mvp": owner,
                    "premier": None,
                },
                "players": [
                    {
                        "puuid": OWNER_PUUID,
                        "name": "OwnerSecretName",
                        "tag": "OWN1",
                        "team_id": "Red",
                        "platform": "pc",
                        "party_id": PARTY1_UUID,
                        "agent": {"id": "agent-id-1", "name": "Jett"},
                        "stats": {"score": 5000, "kills": 20, "deaths": 10, "assists": 5, "headshots": 10, "bodyshots": 20, "legshots": 2, "damage": {"dealt": 3000, "received": 1500}},
                        "ability_casts": {"ability1": 1, "ability2": 2, "grenade": 3, "ultimate": 1},
                        "tier": {"id": 19, "name": "Diamond 2"},
                        "customization": {"card": "card-1", "title": "title-1"},
                        "account_level": 250,
                        "session_playtime_in_ms": 1800000,
                        "behavior": {"afk_rounds": 0.0, "friendly_fire": {"incoming": 0.0, "outgoing": 0.0}, "rounds_in_spawn": 0.0},
                        "economy": {"spent": {"overall": 40000, "average": 2000.0}, "loadout_value": {"overall": 45000, "average": 2250.0}},
                    },
                    {
                        "puuid": ALLY_PUUID,
                        "name": "AllySecretName",
                        "tag": "ALY2",
                        "team_id": "Red",
                        "platform": "pc",
                        "party_id": PARTY2_UUID,
                        "agent": {"id": "agent-id-2", "name": "Sova"},
                        "stats": {"score": 4000, "kills": 15, "deaths": 12, "assists": 8, "headshots": 7, "bodyshots": 15, "legshots": 1, "damage": {"dealt": 2200, "received": 1800}},
                        "ability_casts": {"ability1": 2, "ability2": 3, "grenade": 4, "ultimate": 2},
                        "tier": {"id": 18, "name": "Diamond 1"},
                        "customization": {"card": "card-2", "title": "title-2"},
                        "account_level": 180,
                        "session_playtime_in_ms": 1800000,
                        "behavior": {"afk_rounds": 0.0, "friendly_fire": {"incoming": 0.0, "outgoing": 0.0}, "rounds_in_spawn": 0.0},
                        "economy": {"spent": {"overall": 38000, "average": 1900.0}, "loadout_value": {"overall": 42000, "average": 2100.0}},
                    },
                ],
                "observers": [
                    {
                        "puuid": OBS_PUUID,
                        "name": "ObserverSecret",
                        "tag": "OBS1",
                        "party_id": PARTY3_UUID,
                        "account_level": 50,
                        "session_playtime_in_ms": 1800000,
                        "card_id": "card-3",
                        "title_id": "title-3",
                    }
                ],
                "coaches": [
                    {"puuid": COACH_PUUID, "team_id": "Red"}
                ],
                "teams": [
                    {
                        "team_id": "Red",
                        "team_number": 0,
                        "won": True,
                        "rounds": {"won": 13, "lost": 5},
                        "mvp": owner,
                        "premier_roster": {
                            "id": ROSTER1_UUID,
                            "name": "SecretPremierAlpha",
                            "tag": "ALFA",
                            "members": [OWNER_PUUID, ALLY_PUUID],
                            "customization": {
                                "icon": "1dfac46c-438c-2401-11b1-28ad9258fea3",
                                "image": "https://cdn.henrikdev.xyz/valorant/v1/premier/team-icon/1dfac46c-438c-2401-11b1-28ad9258fea3",
                                "primary_color": "#ece8e1",
                                "secondary_color": "#113c63",
                                "tertiary_color": "#c9fffc",
                            },
                        },
                    },
                    {
                        "team_id": "Blue",
                        "team_number": 1,
                        "won": False,
                        "rounds": {"won": 5, "lost": 13},
                        "mvp": kill_only,
                        "premier_roster": {
                            "id": ROSTER2_UUID,
                            "name": "SecretPremierBeta",
                            "tag": "BETA",
                            "members": [KILL_ONLY_PUUID],
                            "customization": {
                                "icon": "f6d91668-4605-d6fa-d450-77bb4baf6bbc",
                                "image": "https://cdn.henrikdev.xyz/valorant/v1/premier/team-icon/f6d91668-4605-d6fa-d450-77bb4baf6bbc",
                                "primary_color": "#f4d433",
                                "secondary_color": "#ece8e1",
                                "tertiary_color": "#ece8e1",
                            },
                        },
                    },
                ],
                "rounds": [
                    {
                        "id": 0,
                        "result": "Bomb defused",
                        "ceremony": "CeremonyDefault",
                        "winning_team": "Red",
                        "ceremony_player": owner,
                        "first_blood": ally,
                        "plant": {
                            "round_time_in_ms": 25000,
                            "site": "A",
                            "location": {"x": 100, "y": 200},
                            "player": kill_only,
                            "player_locations": [
                                {"player": owner, "view_radians": 1.0, "location": {"x": 10, "y": 20}},
                            ],
                        },
                        "defuse": {
                            "round_time_in_ms": 40000,
                            "location": {"x": 100, "y": 200},
                            "player": owner,
                            "player_locations": [
                                {"player": ally, "view_radians": 0.5, "location": {"x": 15, "y": 25}},
                            ],
                        },
                        "stats": [
                            {
                                "player": owner,
                                "ability_casts": {"ability_1": 1, "ability_2": 0, "grenade": 1, "ultimate": 0},
                                "damage_events": [
                                    {"player": kill_only, "bodyshots": 2, "headshots": 1, "legshots": 0, "damage": 150}
                                ],
                                "economy": {"loadout_value": 3900, "remaining": 100},
                                "stats": {"score": 250, "kills": 1, "headshots": 1, "bodyshots": 2, "legshots": 0},
                                "was_afk": False,
                                "received_penalty": False,
                                "stayed_in_spawn": False,
                            }
                        ],
                    }
                ],
                "kills": [
                    {
                        "round": 0,
                        "time_in_round_in_ms": 15000,
                        "time_in_match_in_ms": 15000,
                        "killer": kill_only,
                        "victim": owner,
                        "assistants": [ally],
                        "location": {"x": 100, "y": 200},
                        "weapon": {"id": "weapon-1", "name": "Vandal", "type": "Rifle"},
                        "secondary_fire_mode": False,
                        "player_locations": [
                            {"player": kill_only, "view_radians": 0.2, "location": {"x": 90, "y": 190}},
                            {"player": owner, "view_radians": 1.2, "location": {"x": 100, "y": 200}},
                        ],
                    }
                ],
            }
        ],
    }
    return {
        "account_v2.json": account_v2,
        "mmr_v3.json": mmr_v3,
        "mmr_history_v2.json": mmr_history_v2,
        "matches_v4_premier.json": matches_v4_premier,
        "matches_v4_empty.json": {"status": 200, "data": []},
        "matches_v4_unavailable.json": {
            "status": 200,
            "data": [{"is_available": False, "metadata": None, "players": None, "observers": [], "coaches": [], "teams": None, "rounds": [], "kills": []}],
        },
    }


def run_scrubber(raw_dir, out_dir, owner_puuid, extra_args=()):
    return subprocess.run(
        [sys.executable, "-I", SCRUBBER, raw_dir, out_dir, "--owner-puuid", owner_puuid, *extra_args],
        capture_output=True,
        text=True,
    )


class ScrubHenrikFixturesTests(unittest.TestCase):
    def test_v4_and_nested_accounts_scrubbed_with_nothing_original_surviving(self):
        secrets = [
            OWNER_PUUID, ALLY_PUUID, OBS_PUUID, COACH_PUUID, KILL_ONLY_PUUID,
            MATCH_UUID, PARTY1_UUID, PARTY2_UUID, PARTY3_UUID, ROSTER1_UUID, ROSTER2_UUID,
            "OwnerSecretName", "OWN1",
            "AllySecretName", "ALY2",
            "ObserverSecret", "OBS1",
            "KillOnlySecret", "KTAG",
            "SecretPremierAlpha", "ALFA",
            "SecretPremierBeta", "BETA",
        ]
        with tempfile.TemporaryDirectory() as tmp:
            raw_dir = os.path.join(tmp, "raw")
            out_dir = os.path.join(tmp, "out")
            os.makedirs(raw_dir)
            for name, payload in build_v4_fixtures().items():
                with open(os.path.join(raw_dir, name), "w", encoding="utf-8") as f:
                    json.dump(payload, f)

            res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
            self.assertEqual(res.returncode, 0, msg=res.stderr + res.stdout)

            scrubbed_texts = {}
            for name in os.listdir(raw_dir):
                out_path = os.path.join(out_dir, name)
                self.assertTrue(os.path.exists(out_path), f"missing {name}")
                with open(out_path, encoding="utf-8") as f:
                    scrubbed_texts[name] = f.read()

            combined_lower = "\n".join(scrubbed_texts.values()).lower()
            for secret in secrets:
                self.assertNotIn(secret.lower(), combined_lower, f"original identifier leaked: {secret}")

            # Cross-references and structure remain intact
            acc = json.loads(scrubbed_texts["account_v2.json"])["data"]
            mmr = json.loads(scrubbed_texts["mmr_v3.json"])["data"]
            hist = json.loads(scrubbed_texts["mmr_history_v2.json"])["data"]
            match = json.loads(scrubbed_texts["matches_v4_premier.json"])["data"][0]

            self.assertEqual(acc["puuid"], "aaaaaaaa-0000-4000-8000-000000000001")
            self.assertEqual(acc["name"], "Player01")
            self.assertEqual(acc["tag"], "TAG01")
            self.assertEqual(mmr["account"], {"name": "Player01", "tag": "TAG01", "puuid": acc["puuid"]})
            self.assertEqual(hist["account"], {"name": "Player01", "tag": "TAG01", "puuid": acc["puuid"]})

            fake_match_id = match["metadata"]["match_id"]
            self.assertTrue(fake_match_id.startswith("bbbbbbbb-"))
            self.assertEqual(mmr["latest_update"]["match_id"], fake_match_id)
            self.assertEqual(hist["history"][0]["match_id"], fake_match_id)

            kill_only_fake = match["kills"][0]["killer"]
            self.assertTrue(kill_only_fake["puuid"].startswith("aaaaaaaa-"))
            self.assertTrue(kill_only_fake["name"].startswith("Player"))
            self.assertTrue(kill_only_fake["tag"].startswith("TAG"))
            self.assertEqual(match["teams"][1]["mvp"], kill_only_fake)
            self.assertIn(kill_only_fake["puuid"], match["teams"][1]["premier_roster"]["members"])
            self.assertEqual(match["teams"][0]["premier_roster"]["name"], "Team01")
            self.assertEqual(match["teams"][0]["premier_roster"]["tag"], "TM")
            self.assertEqual(match["metadata"]["map"]["name"], "Bind")

    def test_match_file_yielding_no_players_exits_1_and_writes_nothing(self):
        with tempfile.TemporaryDirectory() as tmp:
            raw_dir = os.path.join(tmp, "raw")
            out_dir = os.path.join(tmp, "out")
            os.makedirs(raw_dir)
            with open(os.path.join(raw_dir, "account.json"), "w", encoding="utf-8") as f:
                json.dump(build_v4_fixtures()["account_v2.json"], f)
            with open(os.path.join(raw_dir, "matches_v4_unknown.json"), "w", encoding="utf-8") as f:
                json.dump(
                    {
                        "status": 200,
                        "data": [
                            {
                                "metadata": {"match_id": MATCH_UUID},
                                "unknown_roster_shape": [{"id": ALLY_PUUID, "handle": "HiddenName"}],
                            }
                        ],
                    },
                    f,
                )

            res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
            self.assertEqual(res.returncode, 1, msg=res.stderr + res.stdout)
            self.assertFalse(os.path.exists(out_dir), "out_dir must not be created when match yields no players")

    def test_v3_legacy_shapes_still_scrubbed(self):
        secrets = [
            OWNER_PUUID, ALLY_PUUID, MATCH_UUID, PARTY1_UUID, ROSTER1_UUID,
            "OwnerSecretName", "OWN1", "AllySecretName", "ALY2", "LegacyPremierTeam", "LGPY",
        ]
        with tempfile.TemporaryDirectory() as tmp:
            raw_dir = os.path.join(tmp, "raw")
            out_dir = os.path.join(tmp, "out")
            os.makedirs(raw_dir)
            files = {
                "account.json": {
                    "status": 200,
                    "data": {"puuid": OWNER_PUUID, "name": "OwnerSecretName", "tag": "OWN1", "region": "na", "account_level": 100},
                },
                "mmr.json": {
                    "status": 200,
                    "data": {"puuid": OWNER_PUUID, "name": "OwnerSecretName", "tag": "OWN1"},
                },
                "mmr_history.json": {
                    "status": 200,
                    "name": "OwnerSecretName",
                    "tag": "OWN1",
                    "data": [{"match_id": MATCH_UUID, "currenttier": 19}],
                },
                "matches_premier.json": {
                    "status": 200,
                    "data": [
                        {
                            "is_available": True,
                            "metadata": {"matchid": MATCH_UUID, "map": "Bind"},
                            "players": {
                                "all_players": [
                                    {"puuid": OWNER_PUUID, "name": "OwnerSecretName", "tag": "OWN1", "party_id": PARTY1_UUID, "team": "Red"},
                                    {"puuid": ALLY_PUUID, "name": "AllySecretName", "tag": "ALY2", "party_id": PARTY1_UUID, "team": "Blue"},
                                ],
                                "red": [{"puuid": OWNER_PUUID, "name": "OwnerSecretName", "tag": "OWN1", "party_id": PARTY1_UUID, "team": "Red"}],
                                "blue": [{"puuid": ALLY_PUUID, "name": "AllySecretName", "tag": "ALY2", "party_id": PARTY1_UUID, "team": "Blue"}],
                            },
                            "teams": {
                                "red": {
                                    "has_won": True,
                                    "rounds_won": 13,
                                    "rounds_lost": 5,
                                    "roster": {
                                        "id": ROSTER1_UUID,
                                        "name": "LegacyPremierTeam",
                                        "tag": "LGPY",
                                        "members": [OWNER_PUUID],
                                    },
                                }
                            },
                            "rounds": [],
                            "kills": [
                                {
                                    "killer_puuid": OWNER_PUUID,
                                    "killer_display_name": "OwnerSecretName#OWN1",
                                    "victim_puuid": ALLY_PUUID,
                                    "victim_display_name": "AllySecretName#ALY2",
                                }
                            ],
                        }
                    ],
                },
                "matches_empty.json": {"status": 200, "data": []},
                "matches_unavailable.json": {"status": 200, "data": [{"is_available": False, "metadata": None, "players": None}]},
                "account_notfound.json": {"errors": [{"code": 22, "message": "Account not found", "status": 404}]},
            }
            for name, payload in files.items():
                with open(os.path.join(raw_dir, name), "w", encoding="utf-8") as f:
                    json.dump(payload, f)

            res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
            self.assertEqual(res.returncode, 0, msg=res.stderr + res.stdout)

            parts = []
            for n in files:
                with open(os.path.join(out_dir, n), encoding="utf-8") as f:
                    parts.append(f.read())
            combined = "\n".join(parts).lower()
            for secret in secrets:
                self.assertNotIn(secret.lower(), combined, f"legacy secret leaked: {secret}")

    def test_v4_deathmatch_team_puuids_scrubbed(self):
        with tempfile.TemporaryDirectory() as tmp:
            raw_dir = os.path.join(tmp, "raw")
            out_dir = os.path.join(tmp, "out")
            os.makedirs(raw_dir)
            dm_match = {
                "status": 200,
                "data": [
                    {
                        "metadata": {"match_id": MATCH_UUID, "map": {"id": "m1", "name": "Ascent"}},
                        "players": [
                            {"puuid": OWNER_PUUID, "name": "OwnerSecretName", "tag": "OWN1", "team_id": OWNER_PUUID, "party_id": PARTY1_UUID}
                        ],
                        "teams": [{"team_id": OWNER_PUUID, "won": True, "rounds": {"won": 1, "lost": 0}}],
                        "rounds": [{"id": 0, "winning_team": OWNER_PUUID, "stats": []}],
                        "kills": [{"killer": player_ref(OWNER_PUUID, "OwnerSecretName", "OWN1", OWNER_PUUID)}],
                    }
                ],
            }
            with open(os.path.join(raw_dir, "matches_v4_deathmatch.json"), "w", encoding="utf-8") as f:
                json.dump(dm_match, f)

            res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
            self.assertEqual(res.returncode, 0, msg=res.stderr + res.stdout)
            with open(os.path.join(out_dir, "matches_v4_deathmatch.json"), encoding="utf-8") as f:
                text = f.read().lower()
            self.assertNotIn(OWNER_PUUID.lower(), text)
            self.assertNotIn("ownersecretname", text)


if __name__ == "__main__":
    unittest.main()
