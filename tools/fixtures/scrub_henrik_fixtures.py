#!/usr/bin/env python3
"""
Scrub raw HenrikDev API responses into committable test fixtures.

Replaces every player identity (puuid, name, tag, "Name#Tag" display names, party ids), match ids and Premier
roster ids/names with consistent fakes across ALL input files, so cross references (kill feed -> player,
mmr-history -> match) still line up. Game asset ids (maps, weapons, seasons, cards) are kept: the bot uses them.
Player-specific bloomline cosmetic ids (hype_id, plank_background_id, clip_id) are zeroed out.

The tracked player (--owner-puuid) becomes "Player01#TAG01" with puuid aaaaaaaa-0000-4000-8000-000000000001.

Ends with a leak scan: if any original identifier survives anywhere in the output (as a value, non-field dict key,
or substring), nothing is kept and it exits 1. Scrubber-written strings are tracked by provenance (Fake) rather
than regex, dict keys are only exempt for known (parent, key) pairs, and team colours only under explicit team keys.

Usage (raw files must live OUTSIDE the repo):
  python -I tools/fixtures/scrub_henrik_fixtures.py <raw_dir> <out_dir> --owner-puuid <puuid>
Fetch the raw files with tools/fixtures/fetch_henrik_fixtures.sh. See docs/testing.md "Recorded API fixtures".
"""
import argparse
import json
import os
import re
import shutil
import sys
import tempfile

UUID_RE = re.compile(r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", re.I)
UUID_SEARCH_RE = re.compile(r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", re.I)
NAME_KEYS = {"name", "tag"}  # only replaced inside player / account / roster objects (see collect_*)


ZERO_UUID = "00000000-0000-0000-0000-000000000000"


class Fake(str):
    """A string written by the scrubber itself, so the leak scan skips it by provenance."""


class Faker:
    def __init__(self, id_base=0):
        self.id_base = id_base
        self.maps = {"puuid": {}, "match": {}, "party": {}, "roster": {}}
        self.prefix = {"puuid": "aaaaaaaa", "match": "bbbbbbbb", "party": "cccccccc", "roster": "dddddddd"}
        self.names = {}       # real name -> fake name
        self.names_ci = {}    # real name (lower) -> fake name
        self.tags = {}        # real (name, tag) -> fake tag
        self.tags_ci = {}     # real (name.lower(), tag.lower()) -> fake tag
        self.roster_names = {}
        self.roster_names_ci = {}
        self.roster_tags = {}
        self.roster_tags_ci = {}

    def has_id(self, real):
        return any(real in m for m in self.maps.values())

    def fake_id(self, kind, real):
        m = self.maps[kind]
        if real not in m:
            m[real] = Fake(f"{self.prefix[kind]}-0000-4000-8000-{self.id_base + len(m) + 1:012d}")
        return m[real]

    def add_player(self, puuid, name, tag):
        if puuid:
            self.fake_id("puuid", puuid.lower())
        low_name = name.lower() if isinstance(name, str) and name else None
        if low_name is not None:
            if low_name not in self.names_ci:
                self.names_ci[low_name] = Fake(f"Player{self.id_base + len(self.names_ci) + 1:02d}")
            self.names[name] = self.names_ci[low_name]
        if isinstance(tag, str) and tag:
            low_tag = tag.lower()
            key_ci = (low_name or "", low_tag)
            if key_ci not in self.tags_ci:
                self.tags_ci[key_ci] = Fake(f"TAG{self.id_base + len(self.tags_ci) + 1:02d}")
            self.tags[(name or "", tag)] = self.tags_ci[key_ci]

    def add_roster_name(self, name):
        if isinstance(name, str) and name:
            low = name.lower()
            if low not in self.roster_names_ci:
                self.roster_names_ci[low] = Fake(f"Team{self.id_base + len(self.roster_names_ci) + 1:02d}")
            self.roster_names[name] = self.roster_names_ci[low]

    def add_roster_tag(self, tag):
        if isinstance(tag, str) and tag:
            low = tag.lower()
            if low not in self.roster_tags_ci:
                self.roster_tags_ci[low] = Fake(
                    "TM" if self.id_base == 0 else f"TM{self.id_base + len(self.roster_tags_ci) + 1:02d}"
                )
            self.roster_tags[tag] = self.roster_tags_ci[low]

    def all_ids(self):
        for kind, m in self.maps.items():
            for real, fake in m.items():
                yield kind, real, fake


def load(path):
    with open(path, encoding="utf-8-sig") as f:
        return json.load(f)


def players_of(match):
    p = (match or {}).get("players")
    if isinstance(p, list):
        return [x for x in p if isinstance(x, dict)]
    if isinstance(p, dict):
        return p.get("all_players") or []
    return []


def _player_id_of(o, parent_key=None):
    for pk in ("puuid", "subject", "player_id", "playerId"):
        v = o.get(pk)
        if isinstance(v, str) and v:
            return v
    if parent_key and parent_key.lower() in PLAYER_PARENT_KEYS:
        v = o.get("id")
        if isinstance(v, str) and v:
            return v
    return None


def _player_name_of(o):
    for k in ("name", "game_name"):
        v = o.get(k)
        if isinstance(v, str):
            return v
    v = o.get("player_name")
    if isinstance(v, str) and "#" not in v:
        return v
    return None


def _player_tag_of(o):
    for k in ("tag", "tag_line"):
        v = o.get(k)
        if isinstance(v, str):
            return v
    return None


def iter_identities(o, parent_key=None):
    """Yield (puuid, name, tag) from any player identity dict anywhere in the tree."""
    if isinstance(o, dict):
        pkl = parent_key.lower() if parent_key else None
        if pkl not in ROSTER_KEYS:
            puuid = _player_id_of(o, parent_key)
            has_name_key = any(k in o for k in ("name", "game_name", "player_name"))
            has_tag_key = any(k in o for k in ("tag", "tag_line"))
            has_any_id_field = has_name_key or has_tag_key or any(k in o for k in ("riot_id", "display_name"))
            if (puuid and has_any_id_field) or (has_name_key and has_tag_key) or ("game_name" in o or "player_name" in o):
                name = _player_name_of(o)
                tag = _player_tag_of(o)
                yield puuid, name, tag
        for k, v in o.items():
            yield from iter_identities(v, k)
    elif isinstance(o, list):
        for v in o:
            yield from iter_identities(v, parent_key)


def is_unavailable_match(m):
    if m.get("is_available") is False:
        return True
    return "metadata" in m and m["metadata"] is None and "players" in m and m["players"] is None


def match_entries(filename, doc):
    d = doc.get("data") if isinstance(doc, dict) else None
    if isinstance(d, list):
        if filename.startswith("matches"):
            return [m for m in d if isinstance(m, dict)]
        return [m for m in d if isinstance(m, dict) and ("players" in m or "metadata" in m)]
    if isinstance(d, dict):
        for key in ("matches", "history"):
            nested = d.get(key)
            if isinstance(nested, list):
                if key == "matches" and filename.startswith("matches"):
                    return [m for m in nested if isinstance(m, dict)]
                hits = [m for m in nested if isinstance(m, dict) and ("players" in m or "metadata" in m)]
                if hits:
                    return hits
        if "players" in d or "metadata" in d:
            return [d]
    return []


def collect_ids(o, faker, parent_key=None):
    """Walk an arbitrary JSON tree and register every player/party/match/roster id from values."""
    if isinstance(o, dict):
        pkl = parent_key.lower() if parent_key else None
        if pkl in ROSTER_KEYS:
            faker.add_roster_name(o.get("name"))
            faker.add_roster_tag(o.get("tag"))
        for k, v in o.items():
            kl = k.lower()
            if isinstance(v, str) and v:
                if kl in ("puuid", "subject", "player_id", "playerid") or kl.endswith("puuid"):
                    faker.fake_id("puuid", v.lower())
                elif kl in ("party_id", "partyid"):
                    faker.fake_id("party", v.lower())
                elif kl in ("matchid", "match_id", "matchup_id", "tournament_id"):
                    faker.fake_id("match", v.lower())
                elif kl == "roster_id":
                    faker.fake_id("roster", v.lower())
                elif kl == "id":
                    if pkl in ROSTER_KEYS or (pkl in ROSTER_PARENT_KEYS and UUID_RE.match(v)):
                        faker.fake_id("roster", v.lower())
                    elif pkl in MATCH_PARENT_KEYS:
                        faker.fake_id("match", v.lower())
                    elif pkl in PARTY_PARENT_KEYS:
                        faker.fake_id("party", v.lower())
                    elif pkl in PLAYER_PARENT_KEYS:
                        faker.fake_id("puuid", v.lower())
                elif kl in UUID_IDENTITY_KEYS and UUID_RE.match(v):
                    faker.fake_id("puuid", v.lower())
                elif kl == "riot_id":
                    if "#" in v:
                        n, t = v.rsplit("#", 1)
                        if n and t:
                            faker.add_player(None, n, t)
                    elif UUID_RE.match(v):
                        faker.fake_id("puuid", v.lower())
                    else:
                        faker.add_player(None, v, None)
                elif kl == "player_name":
                    if "#" in v:
                        n, t = v.rsplit("#", 1)
                        if n and t:
                            faker.add_player(None, n, t)
                    else:
                        faker.add_player(None, v, None)
                elif (kl == "display_name" or kl.endswith("display_name")) and "#" in v:
                    n, t = v.rsplit("#", 1)
                    if n and t:
                        faker.add_player(None, n, t)
            elif kl == "members" and isinstance(v, list):
                for member in v:
                    if isinstance(member, str) and member:
                        faker.fake_id("puuid", member.lower())
            collect_ids(v, faker, k)
    elif isinstance(o, list):
        for v in o:
            collect_ids(v, faker, parent_key)


def collect_key_ids(o, faker, parent_key=None):
    """Second-pass key scan so UUID keys inherit known types first, defaulting to puuid."""
    if isinstance(o, dict):
        pkl = parent_key.lower() if parent_key else None
        for k, v in o.items():
            if isinstance(k, str) and k:
                if UUID_RE.match(k) and not faker.has_id(k.lower()):
                    if pkl in MATCH_PARENT_KEYS:
                        faker.fake_id("match", k.lower())
                    elif pkl in PARTY_PARENT_KEYS:
                        faker.fake_id("party", k.lower())
                    elif pkl in ROSTER_KEYS:
                        faker.fake_id("roster", k.lower())
                    else:
                        faker.fake_id("puuid", k.lower())
                elif "#" in k and not k.startswith("http"):
                    n, t = k.rsplit("#", 1)
                    if n and t:
                        faker.add_player(None, n, t)
            collect_key_ids(v, faker, k)
    elif isinstance(o, list):
        for v in o:
            collect_key_ids(v, faker, parent_key)


def collect(docs, faker, owner_puuid, tracked=()):
    """First pass: learn every identity, owner first so they get index 01."""
    owner_name = owner_tag = None
    for doc in docs.values():
        for puuid, name, tag in iter_identities(doc):
            if puuid and puuid.lower() == owner_puuid and name is not None:
                if owner_name is None or (name and not owner_name):
                    owner_name, owner_tag = name, tag
    if owner_name is None:
        sys.exit(f"Owner puuid {owner_puuid} not found in any match or account file")
    faker.add_player(owner_puuid, owner_name, owner_tag)

    # Extra tracked players get the next fixed indexes (Player02, Player03, ...) so tests can name them.
    for extra in tracked:
        hit = None
        for filename, doc in docs.items():
            for m in match_entries(filename, doc):
                hit = next(
                    ((name, tag) for puuid, name, tag in iter_identities(m) if puuid and puuid.lower() == extra),
                    None,
                )
                if hit is not None:
                    break
            if hit is not None:
                break
        if hit is None:
            sys.exit(f"Tracked puuid {extra} not found in any match file")
        faker.add_player(extra, hit[0], hit[1])

    for filename, doc in docs.items():
        for m in match_entries(filename, doc):
            m_players = players_of(m)
            m_identities = list(iter_identities(m))
            if not is_unavailable_match(m) and not m_players and not m_identities:
                sys.exit(f"{filename}: match yielded no players; refusing to write.")
            for p in m_players:
                pid = _player_id_of(p, "players")
                if pid:
                    faker.add_player(pid.lower(), _player_name_of(p), _player_tag_of(p))
        for puuid, name, tag in iter_identities(doc):
            faker.add_player(puuid.lower() if puuid else None, name, tag)
        collect_ids(doc, faker)
    for doc in docs.values():
        collect_key_ids(doc, faker)


def scrub_value(v, faker, id_lookup, display_lookup):
    if isinstance(v, str):
        low = v.lower()
        if low in id_lookup:
            return id_lookup[low]
        if low in display_lookup:
            return display_lookup[low]
    return v


def scrub(o, faker, id_lookup, display_lookup, parent_key=None):
    if isinstance(o, dict):
        pkl = parent_key.lower() if parent_key else None
        is_roster = pkl in ROSTER_KEYS
        has_pid = _player_id_of(o, parent_key) is not None
        has_name_key = any(k in o for k in ("name", "game_name", "player_name"))
        has_tag_key = any(k in o for k in ("tag", "tag_line"))
        identity = (not is_roster) and (
            (has_pid and (has_name_key or has_tag_key or any(k in o for k in ("riot_id", "display_name"))))
            or (has_name_key and has_tag_key)
            or ("game_name" in o or "player_name" in o)
        )
        raw_name = _player_name_of(o) if identity else None
        name_key = raw_name.lower() if (isinstance(raw_name, str) and raw_name) else None
        out = {}
        for k, v in o.items():
            nk = scrub_value(k, faker, id_lookup, display_lookup) if isinstance(k, str) else k
            kl = k.lower() if isinstance(k, str) else ""
            if kl in ROSTER_KEYS and isinstance(v, dict):
                r = dict(v)
                if isinstance(r.get("name"), str) and r["name"]:
                    r["name"] = faker.roster_names_ci.get(r["name"].lower(), Fake("TeamX"))
                if isinstance(r.get("tag"), str) and r["tag"]:
                    default_tm = Fake("TM" if faker.id_base == 0 else f"TM{faker.id_base}")
                    r["tag"] = faker.roster_tags_ci.get(r["tag"].lower(), default_tm)
                out[nk] = {
                    (scrub_value(rk, faker, id_lookup, display_lookup) if isinstance(rk, str) else rk): (
                        rv if (isinstance(rk, str) and rk.lower() in ("name", "tag"))
                        else scrub(rv, faker, id_lookup, display_lookup, k)
                    )
                    for rk, rv in r.items()
                }
            elif pkl == "bloomline" and kl in ("hype_id", "plank_background_id", "clip_id") and isinstance(v, str) and v:
                out[nk] = ZERO_UUID
            elif identity and kl in ("name", "game_name") and isinstance(v, str):
                out[nk] = faker.names_ci.get(v.lower(), Fake("PlayerX")) if v else ""
            elif identity and kl in ("tag", "tag_line") and isinstance(v, str):
                out[nk] = faker.tags_ci.get((name_key or "", v.lower()), Fake("TAGX")) if v else ""
            elif kl == "player_name" and isinstance(v, str):
                if not v:
                    out[nk] = ""
                elif "#" in v or v.lower() in display_lookup:
                    out[nk] = display_lookup.get(v.lower(), Fake("PlayerX#TAGX"))
                else:
                    out[nk] = faker.names_ci.get(v.lower(), Fake("PlayerX"))
            elif kl == "riot_id" and isinstance(v, str):
                if not v:
                    out[nk] = ""
                elif v.lower() in id_lookup:
                    out[nk] = id_lookup[v.lower()]
                elif "#" in v or v.lower() in display_lookup:
                    out[nk] = display_lookup.get(v.lower(), Fake("PlayerX#TAGX"))
                else:
                    out[nk] = faker.names_ci.get(v.lower(), Fake("PlayerX"))
            elif (kl == "display_name" or kl.endswith("display_name")) and isinstance(v, str):
                out[nk] = display_lookup.get(v.lower(), Fake("PlayerX#TAGX")) if v else ""
            else:
                out[nk] = scrub(v, faker, id_lookup, display_lookup, k)
        return out
    if isinstance(o, list):
        return [scrub(v, faker, id_lookup, display_lookup, parent_key) for v in o]
    return scrub_value(o, faker, id_lookup, display_lookup)


STRICT_IDENTITY_KEYS = {
    "puuid", "subject", "player_id", "playerid", "members",
    "party_id", "partyid", "matchid", "match_id", "matchup_id", "tournament_id", "roster_id",
}
UUID_IDENTITY_KEYS = {
    "team_id", "team", "winning_team",
    "player_team", "killer_team", "victim_team", "assistant_team", "receiver_team",
    "riot_id",
}
ROSTER_KEYS = {"roster", "premier_roster", "premier"}
ROSTER_PARENT_KEYS = ROSTER_KEYS | {"premier_info", "team", "teams"}
MATCH_PARENT_KEYS = {"match", "matches"}
PARTY_PARENT_KEYS = {"party", "parties"}
PLAYER_PARENT_KEYS = {
    "player", "players", "observer", "observers", "coach", "coaches",
    "mvp", "killer", "victim", "first_blood", "ceremony_player",
}
ASSET_ID_PARENTS = {"map", "agent", "weapon", "armor", "season", "card", "title", "tier"}
ASSET_FIELD_KEYS = {
    "season_id", "map_id", "agent_id", "weapon_id", "armor_id", "tier_id",
    "damage_weapon_id", "player_card", "player_title", "card_id", "title_id",
    "card", "title", "preferred_level_border",
}
ASSET_MEDIA_PARENTS = {
    "card", "agent", "images", "assets", "damage_weapon_assets",
    "customization", "tier", "weapon", "armor", "map", "season",
}
ASSET_MEDIA_KEYS = {
    "small", "large", "wide", "full", "bust", "killfeed",
    "triangle_up", "triangle_down", "display_icon", "killfeed_icon", "icon", "image",
}
FAKE_ID_RE = re.compile(r"^(aaaaaaaa|bbbbbbbb|cccccccc|dddddddd)-0000-4000-8000-[0-9]{12}$")


TEAM_COLOURS = {"red", "blue"}
# HenrikDev field names a stranger's name can equal, scoped by parent key (None = top level).
def _parse_fields_by_parent(spec):
    table = {}
    for line in spec.strip().splitlines():
        parent, keys = line.split(":", 1)
        table[None if parent == "None" else parent] = frozenset(keys.split())
    return table


FIELDS_BY_PARENT = _parse_fields_by_parent("""
None: data errors name status tag
ability_casts: c_cast c_casts e_cast e_casts grenade q_cast q_casts ultimate x_cast x_casts
account: name puuid tag
act_rank: id name
act_rank_wins: patched_tier tier
act_wins: id name
agent: bust full id killfeed name small
all_players: ability_casts assets behavior character currenttier currenttier_patched damage_made damage_received economy level name party_id platform player_card player_title puuid session_playtime stats tag team
armor: assets id name
assets: agent card display_icon killfeed_icon
assistants: assistant_display_name assistant_puuid assistant_team name puuid tag team
behavior: afk_rounds friendly_fire rounds_in_spawn
bloomline: clip_id hype_id level plank_background_id
blue: ability_casts assets behavior character currenttier currenttier_patched damage_made damage_received economy has_won level name party_id platform player_card player_title puuid roster rounds_lost rounds_won session_playtime stats tag team
breakdown: adjusted_deaths adjusted_kills assists damage defuses plants trades utility_usage
card: id large small wide
ceremony_player: name puuid tag team
combat: damage death_impact kill_impact trades
current: elo games_needed_for_leaderboard games_needed_for_rating is_at_rank_protected_tier last_change leaderboard_placement rank_protection_shields rank_protection_status rr tier
current_data: currenttier currenttierpatched elo games_needed_for_rating images mmr_change_to_last_game old ranking_in_tier
customization: bloomline card icon image preferred_level_border primary_color secondary_color tertiary_color title
damage: dealt received
damage_events: bodyshots damage headshots legshots player receiver_display_name receiver_puuid receiver_team
damage_weapon_assets: display_icon killfeed_icon
data: account account_level by_season card coaches current current_data currenttier currenttierpatched date date_raw elo highest_rank history images is_available kills last_update last_update_raw latest_update lifetime_prestige map match_id metadata mmr_change_to_last_game name observers peak platforms players puuid ranked_state ranking_in_tier region rounds season_id seasonal tag teams title updated_at
defuse: location player player_locations round_time_in_ms
defuse_events: defuse_location defuse_time_in_round defused_by player_locations_on_defuse
defuse_location: x y
defused_by: display_name puuid team
economy: armor loadout_value remaining spent weapon
end_tier: id name
errors: code details message status
first_blood: name puuid tag team
friendly_fire: incoming outgoing
highest_rank: old patched_tier season tier
history: afk_penalty competitive_movement date elo is_placement_match last_change map match_id match_length new_map_incentive_rr_forgiven queue_id refunded_rr rr rr_before_update rr_penalty rr_performance_bonus season tier tier_before_update was_derank_protected was_derank_protection_replenished
images: large small triangle_down triangle_up
kill_events: assistants damage_weapon_assets damage_weapon_id damage_weapon_name kill_time_in_match kill_time_in_round killer_display_name killer_puuid killer_team player_locations_on_kill secondary_fire_mode victim_death_location victim_display_name victim_puuid victim_team
killer: name puuid tag team
kills: assistants damage_weapon_assets damage_weapon_id damage_weapon_name kill_time_in_match kill_time_in_round killer killer_display_name killer_puuid killer_team location player_locations player_locations_on_kill round secondary_fire_mode time_in_match_in_ms time_in_round_in_ms victim victim_death_location victim_display_name victim_puuid victim_team weapon
latest_update: afk_penalty competitive_movement date elo is_placement_match last_change map match_id match_length new_map_incentive_rr_forgiven queue_id refunded_rr rr rr_before_update rr_penalty rr_performance_bonus season tier tier_before_update was_derank_protected was_derank_protection_replenished
loadout_value: average overall
location: x y
map: id name
metadata: cluster game_length game_length_in_ms game_start game_start_patched game_version is_completed map match_id matchid mode mode_id mvp party_rr_penaltys platform premier premier_info queue region rounds_played season season_id started_at
mvp: name puuid tag team
os: name version
party_rr_penaltys: party_id penalty
peak: ranking_schema rr season tier
performance: breakdown ratings score
plant: location player player_locations round_time_in_ms site
plant_events: plant_location plant_site plant_time_in_round planted_by player_locations_on_plant
plant_location: x y
planted_by: display_name puuid team
platform: os type
player: name puuid tag team
player_locations: location player view_radians
player_locations_on_defuse: location player_display_name player_puuid player_team view_radians
player_locations_on_kill: location player_display_name player_puuid player_team view_radians
player_locations_on_plant: location player_display_name player_puuid player_team view_radians
player_stats: ability_casts bodyshots damage damage_events economy headshots kill_events kills legshots player_display_name player_puuid player_team score stayed_in_spawn was_afk was_penalized
players: ability_casts account_level agent all_players behavior blue customization drafted_ability_casts economy name party_id performance platform puuid red session_playtime_in_ms stats tag team_id team_number tier
premier_info: matchup_id tournament_id
premier_roster: customization id members name tag
queue: id mode_type name
ranked_state: is_act_rank_badge_hidden is_leaderboard_anonymized
ratings: combat grade utility
red: ability_casts assets behavior character currenttier currenttier_patched damage_made damage_received economy has_won level name party_id platform player_card player_title puuid roster rounds_lost rounds_won session_playtime stats tag team
roster: customization id members name tag
rounds: bomb_defused bomb_planted ceremony ceremony_player ceremony_team defuse defuse_events end_type first_blood id lost plant plant_events player_stats result stats winning_team winning_team_role won
season: id short
seasonal: act_rank act_wins end_rr end_tier games games_needed_for_rating leaderboard_placement prestige ranking_schema season wins wins_with_placements
session_playtime: milliseconds minutes seconds
spent: average overall
stats: ability_casts assists bodyshots damage damage_events deaths economy headshots kills legshots player received_penalty score stats stayed_in_spawn was_afk
teams: blue health mvp placement premier_roster red rounds team_id team_number won
tier: id name
tier_before_update: id name
utility: assists defuses plants utility_usage
victim: name puuid tag team
victim_death_location: x y
weapon: assets id name type
""")
SEASON_KEY_RE = re.compile(r"^e\d+a[A-Za-z0-9]+$")
SEASON_FIELDS = frozenset("act_rank_wins error final_rank final_rank_patched number_of_games old wins".split())
RANK_PARENT_KEYS = frozenset({"PLATINUM", "DIAMOND", "ASCENDANT", "IMMORTAL"})
RANK_FIELDS = frozenset("count delta total".split())
TEAM_KEYS = {
    "team", "team_id", "winning_team",
    "player_team", "killer_team", "victim_team", "assistant_team", "receiver_team", "ceremony_team",
}


def is_known_field(parent, key):
    if parent in FIELDS_BY_PARENT:
        return key in FIELDS_BY_PARENT[parent]
    if isinstance(parent, str):
        if parent in RANK_PARENT_KEYS:
            return key in RANK_FIELDS
        if SEASON_KEY_RE.match(parent):
            return key in SEASON_FIELDS
    return False


def is_strict_identity_key(key, parent_key=None):
    if not key:
        return False
    kl = key.lower()
    pkl = parent_key.lower() if parent_key else None
    return (
        kl in STRICT_IDENTITY_KEYS
        or kl.endswith("puuid")
        or (kl == "id" and pkl in (ROSTER_KEYS | MATCH_PARENT_KEYS | PARTY_PARENT_KEYS | PLAYER_PARENT_KEYS))
    )


def is_uuid_identity_key(key, parent_key=None):
    if not key:
        return False
    kl = key.lower()
    pkl = parent_key.lower() if parent_key else None
    return kl in UUID_IDENTITY_KEYS or (kl == "id" and pkl in ROSTER_PARENT_KEYS)


def is_allowed_asset_uuid(key, parent_key=None):
    if not key:
        return False
    kl = key.lower()
    pkl = parent_key.lower() if parent_key else None
    if kl in ASSET_FIELD_KEYS:
        return True
    if kl == "id" and pkl in ASSET_ID_PARENTS:
        return True
    if kl in ASSET_MEDIA_KEYS and pkl in ASSET_MEDIA_PARENTS:
        return True
    return False


def identity_values(o, key=None, parent_key=None):
    """(key, parent_key, value) for every string under a key that holds a player, party, roster or match id."""
    if isinstance(o, dict):
        for k, v in o.items():
            yield from identity_values(v, k, key)
    elif isinstance(o, list):
        for v in o:
            yield from identity_values(v, key, parent_key)
    elif isinstance(o, str) and (is_strict_identity_key(key, parent_key) or is_uuid_identity_key(key, parent_key)):
        yield key, parent_key, o


def walk_uuids(o, key=None, parent_key=None):
    """Yield (kind, key, parent_key, uuid) for any non-fake UUID outside the asset allowlist."""
    if isinstance(o, dict):
        for k, v in o.items():
            if isinstance(k, str):
                for m in UUID_SEARCH_RE.findall(k):
                    if not FAKE_ID_RE.match(m):
                        yield "key", k, parent_key, m
            yield from walk_uuids(v, k, key)
    elif isinstance(o, list):
        for v in o:
            yield from walk_uuids(v, key, parent_key)
    elif isinstance(o, str):
        for m in UUID_SEARCH_RE.findall(o):
            if m.strip("0-") and not FAKE_ID_RE.match(m) and not is_allowed_asset_uuid(key, parent_key):
                yield "val", key, parent_key, m


def strings(o, key=None):
    """(parent key, string) for every value, plus (None, k) for dict keys that are not known (parent, key) pairs."""
    if isinstance(o, dict):
        for k, v in o.items():
            if isinstance(k, str) and not is_known_field(key, k):
                yield None, k
            yield from strings(v, k)
    elif isinstance(o, list):
        for v in o:
            yield from strings(v, key)
    elif isinstance(o, str):
        yield key, o


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("raw_dir")
    ap.add_argument("out_dir")
    ap.add_argument("--owner-puuid", required=True)
    ap.add_argument("--tracked", nargs="*", default=[], help="more puuids to pin as Player02, Player03, ...")
    ap.add_argument("--id-base", type=int, default=0, help="offset for fake ids, so separate fixture sets don't collide")
    args = ap.parse_args()

    repo = os.path.normcase(os.path.realpath(os.path.join(os.path.dirname(__file__), "..", "..")))
    raw_dir = os.path.normcase(os.path.realpath(args.raw_dir))
    if raw_dir == repo or raw_dir.startswith(repo.rstrip(os.sep) + os.sep):
        sys.exit("Raw files must live outside the repository.")
    out_dir = os.path.normcase(os.path.realpath(args.out_dir))
    if out_dir == repo or out_dir.startswith(repo.rstrip(os.sep) + os.sep):
        sys.exit("Output directory must live outside the repository.")
    if os.path.exists(args.out_dir):
        if not os.path.isdir(args.out_dir):
            sys.exit(f"Output path exists and is not a directory: {args.out_dir}")
        if os.listdir(args.out_dir):
            sys.exit(f"Output directory must be empty: {args.out_dir}")

    docs = {f: load(os.path.join(args.raw_dir, f)) for f in sorted(os.listdir(args.raw_dir)) if f.endswith(".json")}
    faker = Faker(args.id_base)
    owner = args.owner_puuid.lower()
    collect(docs, faker, owner, [t.lower() for t in args.tracked])

    id_lookup = {real: fake for _, real, fake in faker.all_ids()}
    display_lookup = {}
    for (name, tag), fake_tag in faker.tags.items():
        if name and tag:
            display_lookup[f"{name}#{tag}".lower()] = Fake(f"{faker.names[name]}#{fake_tag}")

    scrubbed = {f: scrub(doc, faker, id_lookup, display_lookup) for f, doc in docs.items()}

    # Leak scan: no original identifier may survive as a value, dict key, or inside a string.
    real_names = {n for n in faker.names if n}
    real_tags = {t for (_, t) in faker.tags if t}
    real_roster_names = {r for r in faker.roster_names if r}
    real_roster_tags = {t for t in faker.roster_tags if t}
    word_secrets = real_names | real_tags | real_roster_names | real_roster_tags | set(display_lookup)
    base_secrets = set(id_lookup) | word_secrets
    exact_secrets = {s.lower() for s in base_secrets}
    long_secrets = [s.lower() for s in base_secrets if len(s) >= 8]
    word_patterns = [
        (s, re.compile(r"(?<![A-Za-z0-9])" + re.escape(s) + r"(?![A-Za-z0-9])", re.I))
        for s in word_secrets
    ]

    leaks = []
    for f, doc in scrubbed.items():
        for key, s in strings(doc):
            if isinstance(s, Fake) or s == ZERO_UUID:
                continue
            low = s.lower()
            if low in TEAM_COLOURS and key in TEAM_KEYS:
                continue
            if low in exact_secrets:
                leaks.append((f, s[:3] + "..."))
                continue
            hit = next((ls for ls in long_secrets if ls in low), None)
            if hit:
                leaks.append((f, hit[:3] + "..."))
                continue
            hit_word = next((w for w, pat in word_patterns if pat.search(s)), None)
            if hit_word:
                leaks.append((f, hit_word[:3] + "..."))
                continue
    # Structural check: identity fields must hold fakes, and no non-fake UUID may sit outside asset keys.
    for f, doc in scrubbed.items():
        for key, parent_key, value in identity_values(doc):
            if is_strict_identity_key(key, parent_key):
                if value and not FAKE_ID_RE.match(value):
                    leaks.append((f, f"{key}={value[:3]}..."))
            elif is_uuid_identity_key(key, parent_key):
                if UUID_RE.match(value) and not FAKE_ID_RE.match(value):
                    leaks.append((f, f"{key}={value[:3]}..."))
        for kind, key, parent_key, value in walk_uuids(doc):
            leaks.append((f, f"{kind}:{key or parent_key}={value[:8]}..."))
    if leaks:
        print(f"LEAK SCAN FAILED: {len(leaks)} values still contain original identifiers, nothing written.", file=sys.stderr)
        for f, hint in leaks[:20]:
            print(f"  {f}: {hint}", file=sys.stderr)
        sys.exit(1)

    tmp = tempfile.mkdtemp()
    for f, doc in scrubbed.items():
        with open(os.path.join(tmp, f), "w", encoding="utf-8", newline="\n") as out:
            json.dump(doc, out, ensure_ascii=False, separators=(",", ":"))
    os.makedirs(args.out_dir, exist_ok=True)
    for f in scrubbed:
        shutil.move(os.path.join(tmp, f), os.path.join(args.out_dir, f))
    shutil.rmtree(tmp, ignore_errors=True)

    print(f"Scrubbed {len(scrubbed)} files: {len(faker.maps['puuid'])} players, {len(faker.maps['match'])} matches, "
          f"{len(faker.maps['party'])} parties, {len(faker.maps['roster'])} rosters. Leak scan passed.")
    print(f"Owner -> Player{faker.id_base + 1:02d}#TAG{faker.id_base + 1:02d}, puuid {faker.fake_id('puuid', owner)}")


if __name__ == "__main__":
    main()
