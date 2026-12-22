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

    def test_dict_keys_collected_scrubbed_and_leak_scanned(self):
        unseen_puuid = "11111111-2222-4333-8444-555555555599"
        with tempfile.TemporaryDirectory() as tmp:
            raw_dir = os.path.join(tmp, "raw")
            out_dir = os.path.join(tmp, "out")
            os.makedirs(raw_dir)
            fixtures = build_v4_fixtures()
            fixtures["keyed.json"] = {
                "teams": {unseen_puuid: {"won": True}},
                "stats_by_player": {"KeyOnlySecret#KEY1": {"kills": 5}},
            }
            for name, payload in fixtures.items():
                with open(os.path.join(raw_dir, name), "w", encoding="utf-8") as f:
                    json.dump(payload, f)

            res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
            self.assertEqual(res.returncode, 0, msg=res.stderr + res.stdout)
            with open(os.path.join(out_dir, "keyed.json"), encoding="utf-8") as f:
                keyed = json.load(f)
            team_keys = list(keyed["teams"].keys())
            self.assertTrue(team_keys[0].startswith("aaaaaaaa-"))
            stat_keys = list(keyed["stats_by_player"].keys())
            self.assertRegex(stat_keys[0], r"^Player\d+#TAG\d+$")

            # A dict key that still contains a secret substring must fail closed.
            raw_leak = os.path.join(tmp, "raw_leak")
            out_leak = os.path.join(tmp, "out_leak")
            os.makedirs(raw_leak)
            fixtures["keyed.json"] = {"prefix_OwnerSecretName": {"ok": 1}}
            for name, payload in fixtures.items():
                with open(os.path.join(raw_leak, name), "w", encoding="utf-8") as f:
                    json.dump(payload, f)
            res_leak = run_scrubber(raw_leak, out_leak, OWNER_PUUID)
            self.assertEqual(res_leak.returncode, 1)
            self.assertFalse(os.path.exists(out_leak))

    def test_name_tag_without_puuid_allocated_and_scrubbed(self):
        with tempfile.TemporaryDirectory() as tmp:
            raw_dir = os.path.join(tmp, "raw")
            out_dir = os.path.join(tmp, "out")
            os.makedirs(raw_dir)
            fixtures = build_v4_fixtures()
            fixtures["mmr_history_renamed.json"] = {
                "status": 200,
                "name": "RenamedSecret",
                "tag": "REN1",
                "data": [],
            }
            fixtures["matches_v4_premier.json"]["data"][0]["metadata"]["mvp"] = {
                "name": "MvpNoPuuid",
                "tag": "MVP1",
            }
            for name, payload in fixtures.items():
                with open(os.path.join(raw_dir, name), "w", encoding="utf-8") as f:
                    json.dump(payload, f)

            res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
            self.assertEqual(res.returncode, 0, msg=res.stderr + res.stdout)
            combined = ""
            for name in fixtures:
                with open(os.path.join(out_dir, name), encoding="utf-8") as f:
                    combined += f.read().lower()
            for secret in ("renamedsecret", "ren1", "mvpnopuuid", "mvp1"):
                self.assertNotIn(secret, combined)

    def test_alternate_identity_keys_and_fail_closed_uuids(self):
        unseen_dm_puuid = "11111111-2222-4333-8444-555555555577"
        unseen_subj = "11111111-2222-4333-8444-555555555578"
        alt_match = "99999999-8888-4777-8666-555555555579"
        alt_party = "88888888-7777-4666-8555-444444444479"
        prem_id = "77777777-6666-4555-8444-333333333379"
        with tempfile.TemporaryDirectory() as tmp:
            raw_dir = os.path.join(tmp, "raw")
            out_dir = os.path.join(tmp, "out")
            os.makedirs(raw_dir)
            fixtures = build_v4_fixtures()
            fixtures["alt_shapes.json"] = {
                "subject": unseen_subj,
                "player_id": ALLY_PUUID,
                "matchId": alt_match,
                "partyId": alt_party,
                "player_name": "AltPlayerName",
                "game_name": "AltGameName",
                "tag_line": "ALT1",
                "riot_id": "AltRiotName#ALT2",
                "match": {"id": alt_match},
                "party": {"id": alt_party},
                "player": {"id": unseen_subj},
                "metadata": {
                    "premier": {"id": prem_id, "name": "PremSecret", "tag": "PRM", "members": [unseen_subj]}
                },
                "dm": {
                    "player_team": unseen_dm_puuid,
                    "killer_team": unseen_dm_puuid,
                    "victim_team": unseen_dm_puuid,
                    "assistant_team": unseen_dm_puuid,
                    "receiver_team": unseen_dm_puuid,
                },
            }
            for name, payload in fixtures.items():
                with open(os.path.join(raw_dir, name), "w", encoding="utf-8") as f:
                    json.dump(payload, f)

            res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
            self.assertEqual(res.returncode, 0, msg=res.stderr + res.stdout)
            with open(os.path.join(out_dir, "alt_shapes.json"), encoding="utf-8") as f:
                text = f.read().lower()
            for secret in (
                unseen_dm_puuid, unseen_subj, alt_match, alt_party, prem_id,
                "altplayername", "altgamename", "alt1", "altriotname", "alt2", "premsecret", "prm",
            ):
                self.assertNotIn(secret.lower(), text)

            # A UUID outside the asset allowlist must fail closed.
            raw_bad = os.path.join(tmp, "raw_bad")
            out_bad = os.path.join(tmp, "out_bad")
            os.makedirs(raw_bad)
            fixtures["alt_shapes.json"]["unexpected_field"] = "https://example.com/12345678-1234-4123-8123-1234567890ab"
            for name, payload in fixtures.items():
                with open(os.path.join(raw_bad, name), "w", encoding="utf-8") as f:
                    json.dump(payload, f)
            res_bad = run_scrubber(raw_bad, out_bad, OWNER_PUUID)
            self.assertEqual(res_bad.returncode, 1)
            self.assertFalse(os.path.exists(out_bad))

    def test_short_and_substring_leaks_caught(self):
        for leak_note in ("Al", "NA", "ZR", "team_Alice", "Ace#NA1"):
            with self.subTest(leak_note=leak_note), tempfile.TemporaryDirectory() as tmp:
                raw_dir = os.path.join(tmp, "raw")
                out_dir = os.path.join(tmp, "out")
                os.makedirs(raw_dir)
                fixtures = build_v4_fixtures()
                fixtures["matches_v4_premier.json"]["data"][0]["players"].append(
                    {
                        "puuid": "11111111-2222-4333-8444-555555555588",
                        "name": "Alice",
                        "tag": "NA1",
                        "team_id": "Blue",
                    }
                )
                fixtures["matches_v4_premier.json"]["data"][0]["players"].append(
                    {
                        "puuid": "11111111-2222-4333-8444-555555555589",
                        "name": "Al",
                        "tag": "NA",
                        "team_id": "Blue",
                    }
                )
                fixtures["matches_v4_premier.json"]["data"][0]["teams"][0]["premier_roster"]["tag"] = "ZR"
                fixtures["extra.json"] = {"note": leak_note}
                for name, payload in fixtures.items():
                    with open(os.path.join(raw_dir, name), "w", encoding="utf-8") as f:
                        json.dump(payload, f)
                res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
                self.assertEqual(res.returncode, 1, msg=f"expected fail for {leak_note}")
                self.assertFalse(os.path.exists(out_dir))

    def test_stranger_names_matching_scrubber_output_are_not_leaks(self):
        with tempfile.TemporaryDirectory() as tmp:
            raw_dir = os.path.join(tmp, "raw")
            out_dir = os.path.join(tmp, "out")
            os.makedirs(raw_dir)
            fixtures = build_v4_fixtures()
            # "0000" is a segment of every fake id; "Red" is also a team colour.
            fixtures["matches_v4_premier.json"]["data"][0]["players"].append(
                {"puuid": "11111111-2222-4333-8444-555555555590", "name": "Red", "tag": "0000", "team_id": "Red"}
            )
            # A stranger named like a JSON field, and bloomline cosmetic ids (all-zero when unset).
            fixtures["matches_v4_premier.json"]["data"][0]["players"].append(
                {"puuid": "11111111-2222-4333-8444-555555555591", "name": "metadata", "tag": "won",
                 "customization": {"bloomline": {
                     "hype_id": "00000000-0000-0000-0000-000000000000",
                     "plank_background_id": "12345678-1234-4123-8123-1234567890ab",
                     "clip_id": "12345678-1234-4123-8123-1234567890ac"}}}
            )
            fixtures["matches_v4_premier.json"]["data"][0]["teams"][0]["won"] = True
            for name, payload in fixtures.items():
                with open(os.path.join(raw_dir, name), "w", encoding="utf-8") as f:
                    json.dump(payload, f)
            res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
            self.assertEqual(res.returncode, 0, msg=res.stderr + res.stdout)

    def test_leaks_that_resemble_scrubber_text_or_field_names_are_caught(self):
        cases = (
            {"note": "Sentinels TM"},       # real name containing our roster tag
            {"by": {"johnwick": 1}},        # lowercase name used as a key
            {"nickname": "Red"},            # colour outside a team field
            {"clip_id": "99999999-2222-4333-8444-555555555599"},  # cosmetic id outside bloomline
        )
        for extra in cases:
            with self.subTest(extra=extra), tempfile.TemporaryDirectory() as tmp:
                raw_dir = os.path.join(tmp, "raw")
                out_dir = os.path.join(tmp, "out")
                os.makedirs(raw_dir)
                fixtures = build_v4_fixtures()
                for i, (name, tag) in enumerate((("Sentinels TM", "AAA1"), ("johnwick", "BBB2"), ("Red", "CCC3"))):
                    fixtures["matches_v4_premier.json"]["data"][0]["players"].append(
                        {"puuid": f"11111111-2222-4333-8444-55555555559{i}", "name": name, "tag": tag}
                    )
                fixtures["extra.json"] = extra
                for name, payload in fixtures.items():
                    with open(os.path.join(raw_dir, name), "w", encoding="utf-8") as f:
                        json.dump(payload, f)
                res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
                self.assertEqual(res.returncode, 1, msg=res.stderr + res.stdout)
                self.assertFalse(os.path.exists(out_dir))

    def test_bloomline_ids_zeroed_in_output(self):
        hype = "12345678-1234-4123-8123-1234567890aa"
        plank = "12345678-1234-4123-8123-1234567890ab"
        clip = "12345678-1234-4123-8123-1234567890ac"
        with tempfile.TemporaryDirectory() as tmp:
            raw_dir = os.path.join(tmp, "raw")
            out_dir = os.path.join(tmp, "out")
            os.makedirs(raw_dir)
            fixtures = build_v4_fixtures()
            fixtures["matches_v4_premier.json"]["data"][0]["players"][0]["customization"]["bloomline"] = {
                "hype_id": hype,
                "plank_background_id": plank,
                "clip_id": clip,
                "level": 3,
            }
            for name, payload in fixtures.items():
                with open(os.path.join(raw_dir, name), "w", encoding="utf-8") as f:
                    json.dump(payload, f)
            res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
            self.assertEqual(res.returncode, 0, msg=res.stderr + res.stdout)
            combined = ""
            for name in fixtures:
                with open(os.path.join(out_dir, name), encoding="utf-8") as f:
                    combined += f.read().lower()
            for original in (hype, plank, clip):
                self.assertNotIn(original, combined)
            with open(os.path.join(out_dir, "matches_v4_premier.json"), encoding="utf-8") as f:
                match = json.load(f)
            bloom = match["data"][0]["players"][0]["customization"]["bloomline"]
            self.assertEqual(bloom["hype_id"], "00000000-0000-0000-0000-000000000000")
            self.assertEqual(bloom["plank_background_id"], "00000000-0000-0000-0000-000000000000")
            self.assertEqual(bloom["clip_id"], "00000000-0000-0000-0000-000000000000")

    def test_parent_aware_field_keys_catch_killer_in_wrong_or_unknown_parent(self):
        cases = (
            ("unknown_parent", {"unknown_parent": {"killer": 1}}),
            ("wrong_parent", {"players": {"killer": 1}}),
        )
        for label, extra in cases:
            with self.subTest(case=label), tempfile.TemporaryDirectory() as tmp:
                raw_dir = os.path.join(tmp, "raw")
                out_dir = os.path.join(tmp, "out")
                os.makedirs(raw_dir)
                fixtures = build_v4_fixtures()
                fixtures["matches_v4_premier.json"]["data"][0]["players"].append(
                    {"puuid": "11111111-2222-4333-8444-555555555595", "name": "killer", "tag": "KLR1"}
                )
                fixtures["extra.json"] = extra
                for name, payload in fixtures.items():
                    with open(os.path.join(raw_dir, name), "w", encoding="utf-8") as f:
                        json.dump(payload, f)
                res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
                self.assertEqual(res.returncode, 1, msg=res.stderr + res.stdout)
                self.assertIn("extra.json", res.stderr)
                self.assertFalse(os.path.exists(out_dir))

    def test_stranger_named_player07_caught_by_provenance(self):
        with tempfile.TemporaryDirectory() as tmp:
            raw_dir = os.path.join(tmp, "raw")
            out_dir = os.path.join(tmp, "out")
            os.makedirs(raw_dir)
            fixtures = build_v4_fixtures()
            fixtures["matches_v4_premier.json"]["data"][0]["players"].append(
                {"puuid": "11111111-2222-4333-8444-555555555596", "name": "Player07", "tag": "P7T1"}
            )
            fixtures["extra.json"] = {"nickname": "Player07"}
            for name, payload in fixtures.items():
                with open(os.path.join(raw_dir, name), "w", encoding="utf-8") as f:
                    json.dump(payload, f)
            res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
            self.assertEqual(res.returncode, 1, msg=res.stderr + res.stdout)
            self.assertIn("extra.json", res.stderr)
            self.assertFalse(os.path.exists(out_dir))

    def test_stranger_tagged_tm_or_0000_without_stray_copy_passes(self):
        for tag in ("TM", "0000"):
            with self.subTest(tag=tag), tempfile.TemporaryDirectory() as tmp:
                raw_dir = os.path.join(tmp, "raw")
                out_dir = os.path.join(tmp, "out")
                os.makedirs(raw_dir)
                fixtures = build_v4_fixtures()
                fixtures["matches_v4_premier.json"]["data"][0]["players"].append(
                    {"puuid": "11111111-2222-4333-8444-555555555597", "name": "OrdinaryName", "tag": tag}
                )
                for name, payload in fixtures.items():
                    with open(os.path.join(raw_dir, name), "w", encoding="utf-8") as f:
                        json.dump(payload, f)
                res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
                self.assertEqual(res.returncode, 0, msg=res.stderr + res.stdout)

    def test_ceremony_team_colour_is_not_a_leak(self):
        with tempfile.TemporaryDirectory() as tmp:
            raw_dir = os.path.join(tmp, "raw")
            out_dir = os.path.join(tmp, "out")
            os.makedirs(raw_dir)
            fixtures = build_v4_fixtures()
            fixtures["matches_v4_premier.json"]["data"][0]["players"].append(
                {"puuid": "11111111-2222-4333-8444-555555555599", "name": "Red", "tag": "RED1"}
            )
            fixtures["extra.json"] = {"rounds": [{"ceremony_team": "Red"}]}
            for name, payload in fixtures.items():
                with open(os.path.join(raw_dir, name), "w", encoding="utf-8") as f:
                    json.dump(payload, f)
            res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
            self.assertEqual(res.returncode, 0, msg=res.stderr + res.stdout)

    def test_rival_team_colour_caught(self):
        with tempfile.TemporaryDirectory() as tmp:
            raw_dir = os.path.join(tmp, "raw")
            out_dir = os.path.join(tmp, "out")
            os.makedirs(raw_dir)
            fixtures = build_v4_fixtures()
            fixtures["matches_v4_premier.json"]["data"][0]["players"].append(
                {"puuid": "11111111-2222-4333-8444-555555555598", "name": "Red", "tag": "RED1"}
            )
            fixtures["extra.json"] = {"rival_team": "Red"}
            for name, payload in fixtures.items():
                with open(os.path.join(raw_dir, name), "w", encoding="utf-8") as f:
                    json.dump(payload, f)
            res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
            self.assertEqual(res.returncode, 1, msg=res.stderr + res.stdout)
            self.assertIn("extra.json", res.stderr)
            self.assertFalse(os.path.exists(out_dir))

    def test_nested_match_list_without_players_fails_closed(self):
        with tempfile.TemporaryDirectory() as tmp:
            raw_dir = os.path.join(tmp, "raw")
            out_dir = os.path.join(tmp, "out")
            os.makedirs(raw_dir)
            with open(os.path.join(raw_dir, "account.json"), "w", encoding="utf-8") as f:
                json.dump(build_v4_fixtures()["account_v2.json"], f)
            with open(os.path.join(raw_dir, "mmr_history_v2.json"), "w", encoding="utf-8") as f:
                json.dump(
                    {
                        "status": 200,
                        "data": {
                            "history": [
                                {"metadata": {"match_id": MATCH_UUID}, "unknown_players": []}
                            ]
                        },
                    },
                    f,
                )
            res = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
            self.assertEqual(res.returncode, 1)
            self.assertFalse(os.path.exists(out_dir))

    def test_out_dir_guards_and_id_base_offsets_names(self):
        repo_root = os.path.abspath(os.path.join(os.path.dirname(SCRUBBER), "..", ".."))
        with tempfile.TemporaryDirectory() as tmp:
            raw_dir = os.path.join(tmp, "raw")
            out_dir = os.path.join(tmp, "out")
            os.makedirs(raw_dir)
            for name, payload in build_v4_fixtures().items():
                with open(os.path.join(raw_dir, name), "w", encoding="utf-8") as f:
                    json.dump(payload, f)

            # In-repo out_dir refused
            in_repo_out = os.path.join(repo_root, "tmp_scrub_out_test")
            res_repo = run_scrubber(raw_dir, in_repo_out, OWNER_PUUID)
            self.assertNotEqual(res_repo.returncode, 0)
            self.assertFalse(os.path.exists(in_repo_out))

            # Non-empty out_dir refused
            os.makedirs(out_dir)
            with open(os.path.join(out_dir, "stale.json"), "w", encoding="utf-8") as f:
                f.write("{}")
            res_nonempty = run_scrubber(raw_dir, out_dir, OWNER_PUUID)
            self.assertNotEqual(res_nonempty.returncode, 0)

            # --id-base offsets PlayerNN, TAGNN, TeamNN, TMNN, allowing re-scrub of scrubbed output
            out_first = os.path.join(tmp, "out_first")
            res_first = run_scrubber(raw_dir, out_first, OWNER_PUUID)
            self.assertEqual(res_first.returncode, 0, msg=res_first.stderr)

            out_second = os.path.join(tmp, "out_second")
            res_second = run_scrubber(
                out_first, out_second, "aaaaaaaa-0000-4000-8000-000000000001", ("--id-base", "200")
            )
            self.assertEqual(res_second.returncode, 0, msg=res_second.stderr + res_second.stdout)
            with open(os.path.join(out_second, "account_v2.json"), encoding="utf-8") as f:
                acc2 = json.load(f)["data"]
            self.assertEqual(acc2["name"], "Player201")
            self.assertEqual(acc2["tag"], "TAG201")

    def test_fetch_script_encodes_name_tag_uses_curl_config_and_refuses_nonempty_dir(self):
        script = os.path.join(os.path.dirname(SCRUBBER), "fetch_henrik_fixtures.sh")
        syntax = subprocess.run(["bash", "-n", script], capture_output=True, text=True)
        self.assertEqual(syntax.returncode, 0, msg=syntax.stderr)

        with tempfile.TemporaryDirectory() as tmp:
            fake_home = os.path.join(tmp, "home")
            raw_dir = os.path.join(fake_home, "henrik-fixtures-raw")
            os.makedirs(raw_dir)
            with open(os.path.join(raw_dir, "old.json"), "w", encoding="utf-8") as f:
                f.write("{}")
            env = {**os.environ, "HOME": fake_home}
            res = subprocess.run(["bash", script, "A B#?", "T 1", OWNER_PUUID], env=env, capture_output=True, text=True)
            self.assertEqual(res.returncode, 1)
            self.assertIn("not empty", res.stdout + res.stderr)

            # Clean raw_dir + stub curl & sleep to verify URL encoding and -K - Authorization header
            os.remove(os.path.join(raw_dir, "old.json"))
            os.rmdir(raw_dir)
            bin_dir = os.path.join(tmp, "bin")
            os.makedirs(bin_dir)
            log_path = os.path.join(tmp, "curl.log")
            curl_stub = os.path.join(bin_dir, "curl")
            with open(curl_stub, "w", encoding="utf-8") as f:
                f.write(
                    f"#!/usr/bin/env bash\n"
                    f"cfg=$(cat)\n"
                    f"printf '%s | %s\\n' \"$*\" \"$cfg\" >> {json.dumps(log_path)}\n"
                    f"printf '200'\n"
                )
            sleep_stub = os.path.join(bin_dir, "sleep")
            with open(sleep_stub, "w", encoding="utf-8") as f:
                f.write("#!/usr/bin/env bash\nexit 0\n")
            os.chmod(curl_stub, 0o755)
            os.chmod(sleep_stub, 0o755)

            env["PATH"] = f"{bin_dir}:{os.environ.get('PATH', '')}"
            res2 = subprocess.run(
                ["bash", script, "My Name#1?", "N A", OWNER_PUUID],
                input="secret-key-123\n",
                env=env,
                capture_output=True,
                text=True,
            )
            self.assertEqual(res2.returncode, 0, msg=res2.stderr + res2.stdout)
            with open(log_path, encoding="utf-8") as f:
                calls = f.read()
            self.assertIn("v1/account/My%20Name%231%3F/N%20A", calls)
            self.assertIn("v2/account/My%20Name%231%3F/N%20A", calls)
            self.assertIn('header = "Authorization: secret-key-123"', calls)
            self.assertNotIn(" -H ", calls)


if __name__ == "__main__":
    unittest.main()
