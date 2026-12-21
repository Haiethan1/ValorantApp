#!/usr/bin/env python3
"""
Scrub raw HenrikDev API responses into committable test fixtures.

Replaces every player identity (puuid, name, tag, "Name#Tag" display names, party ids), match ids and Premier
roster ids/names with consistent fakes across ALL input files, so cross references (kill feed -> player,
mmr-history -> match) still line up. Game asset ids (maps, weapons, seasons, cards) are kept: the bot uses them.

The tracked player (--owner-puuid) becomes "Player01#TAG01" with puuid aaaaaaaa-0000-4000-8000-000000000001.

Ends with a leak scan: if any original identifier survives anywhere in the output, nothing is kept and it exits 1.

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
NAME_KEYS = {"name", "tag"}  # only replaced inside player / account / roster objects (see collect_*)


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

    def fake_id(self, kind, real):
        m = self.maps[kind]
        if real not in m:
            m[real] = f"{self.prefix[kind]}-0000-4000-8000-{self.id_base + len(m) + 1:012d}"
        return m[real]

    def add_player(self, puuid, name, tag):
        self.fake_id("puuid", puuid.lower())
        if name is not None:
            low_name = name.lower()
            if low_name not in self.names_ci:
                self.names_ci[low_name] = f"Player{len(self.names_ci) + 1:02d}"
            self.names[name] = self.names_ci[low_name]
            if tag is not None:
                low_tag = tag.lower()
                if (low_name, low_tag) not in self.tags_ci:
                    self.tags_ci[(low_name, low_tag)] = f"TAG{len(self.tags_ci) + 1:02d}"
                self.tags[(name, tag)] = self.tags_ci[(low_name, low_tag)]

    def add_roster_name(self, name):
        if isinstance(name, str) and name:
            low = name.lower()
            if low not in self.roster_names_ci:
                self.roster_names_ci[low] = f"Team{len(self.roster_names_ci) + 1:02d}"
            self.roster_names[name] = self.roster_names_ci[low]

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


def iter_identities(o):
    """Yield (puuid, name, tag) from any dict carrying puuid plus name/tag anywhere in the tree."""
    if isinstance(o, dict):
        puuid = o.get("puuid")
        if isinstance(puuid, str) and puuid and ("name" in o or "tag" in o):
            name = o.get("name")
            tag = o.get("tag")
            yield puuid, (name if isinstance(name, str) else None), (tag if isinstance(tag, str) else None)
        for v in o.values():
            yield from iter_identities(v)
    elif isinstance(o, list):
        for v in o:
            yield from iter_identities(v)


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
    if isinstance(d, dict) and ("players" in d or "metadata" in d):
        return [d]
    return []


def collect_ids(o, faker, parent_key=None):
    """Walk an arbitrary JSON tree and register every player/party/match/roster id."""
    if isinstance(o, dict):
        if parent_key in ROSTER_KEYS:
            faker.add_roster_name(o.get("name"))
        for k, v in o.items():
            if isinstance(v, str) and v:
                if k == "puuid" or k.endswith("puuid"):
                    faker.fake_id("puuid", v.lower())
                elif k == "party_id":
                    faker.fake_id("party", v.lower())
                elif k in ("matchid", "match_id"):
                    faker.fake_id("match", v.lower())
                elif k == "id" and (parent_key in ROSTER_KEYS or (parent_key in ROSTER_PARENT_KEYS and UUID_RE.match(v))):
                    faker.fake_id("roster", v.lower())
                elif k in UUID_IDENTITY_KEYS and UUID_RE.match(v):
                    faker.fake_id("puuid", v.lower())
            elif k == "members" and isinstance(v, list):
                for member in v:
                    if isinstance(member, str) and member:
                        faker.fake_id("puuid", member.lower())
            collect_ids(v, faker, k)
    elif isinstance(o, list):
        for v in o:
            collect_ids(v, faker, parent_key)


def collect(docs, faker, owner_puuid, tracked=()):
    """First pass: learn every identity, owner first so they get index 01."""
    owner_name = owner_tag = None
    for doc in docs.values():
        for puuid, name, tag in iter_identities(doc):
            if puuid.lower() == owner_puuid and name is not None:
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
                    ((name, tag) for puuid, name, tag in iter_identities(m) if puuid.lower() == extra),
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
                if p.get("puuid"):
                    faker.add_player(p["puuid"].lower(), p.get("name"), p.get("tag"))
        for puuid, name, tag in iter_identities(doc):
            faker.add_player(puuid.lower(), name, tag)
        collect_ids(doc, faker)


def scrub_value(v, faker, id_lookup, display_lookup):
    if isinstance(v, str):
        low = v.lower()
        if low in id_lookup:
            return id_lookup[low]
        if low in display_lookup:
            return display_lookup[low]
    return v


def scrub(o, faker, id_lookup, display_lookup):
    if isinstance(o, dict):
        # Objects that carry a player identity (player rows, account) get name/tag replaced.
        # (mmr-history puts name/tag at the top level without a puuid, so a known player name also counts.)
        raw_name = o.get("name")
        identity = ("puuid" in o and ("name" in o or "tag" in o)) or (
            "tag" in o and isinstance(raw_name, str) and raw_name.lower() in faker.names_ci)
        name_key = raw_name.lower() if (identity and isinstance(raw_name, str)) else None
        out = {}
        for k, v in o.items():
            if identity and k == "name" and isinstance(v, str):
                out[k] = faker.names_ci.get(v.lower(), "PlayerX")
            elif identity and k == "tag" and isinstance(v, str):
                out[k] = faker.tags_ci.get((name_key, v.lower()), "TAGX") if name_key else "TAGX"
            elif k in ROSTER_KEYS and isinstance(v, dict):
                r = dict(v)
                if isinstance(r.get("name"), str):
                    r["name"] = faker.roster_names_ci.get(r["name"].lower(), "TeamX")
                if isinstance(r.get("tag"), str):
                    r["tag"] = "TM"
                out[k] = {
                    rk: rv if rk in ("name", "tag") else scrub(rv, faker, id_lookup, display_lookup)
                    for rk, rv in r.items()
                }
            elif k.endswith("display_name") and isinstance(v, str):
                out[k] = display_lookup.get(v.lower(), "PlayerX#TAGX")
            else:
                out[k] = scrub(v, faker, id_lookup, display_lookup)
        return out
    if isinstance(o, list):
        return [scrub(v, faker, id_lookup, display_lookup) for v in o]
    return scrub_value(o, faker, id_lookup, display_lookup)


STRICT_IDENTITY_KEYS = {"puuid", "members", "party_id", "matchid", "match_id"}
UUID_IDENTITY_KEYS = {"team_id", "team", "winning_team"}
ROSTER_KEYS = {"roster", "premier_roster"}
ROSTER_PARENT_KEYS = {"roster", "premier_roster", "team", "teams"}
FAKE_ID_RE = re.compile(r"^(aaaaaaaa|bbbbbbbb|cccccccc|dddddddd)-0000-4000-8000-[0-9]{12}$")


def is_strict_identity_key(key, parent_key=None):
    if not key:
        return False
    return (
        key in STRICT_IDENTITY_KEYS
        or key.endswith("puuid")
        or (key == "id" and parent_key in ROSTER_KEYS)
    )


def is_uuid_identity_key(key, parent_key=None):
    if not key:
        return False
    return key in UUID_IDENTITY_KEYS or (key == "id" and parent_key in ROSTER_PARENT_KEYS)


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


def strings(o):
    if isinstance(o, dict):
        for k, v in o.items():
            yield from strings(v)
    elif isinstance(o, list):
        for v in o:
            yield from strings(v)
    elif isinstance(o, str):
        yield o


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

    docs = {f: load(os.path.join(args.raw_dir, f)) for f in sorted(os.listdir(args.raw_dir)) if f.endswith(".json")}
    faker = Faker(args.id_base)
    owner = args.owner_puuid.lower()
    collect(docs, faker, owner, [t.lower() for t in args.tracked])

    id_lookup = {real: fake for _, real, fake in faker.all_ids()}
    display_lookup = {}
    for (name, tag), fake_tag in faker.tags.items():
        if name and tag:
            display_lookup[f"{name}#{tag}".lower()] = f"{faker.names[name]}#{fake_tag}"

    scrubbed = {f: scrub(doc, faker, id_lookup, display_lookup) for f, doc in docs.items()}

    # Leak scan: no original identifier may survive as a value or inside a string.
    real_names = {n for n in faker.names if n and len(n) >= 3}
    real_tags = {t for (_, t) in faker.tags if t and len(t) >= 3}
    real_roster_names = {r for r in faker.roster_names if r and len(r) >= 3}
    base_secrets = set(id_lookup) | set(display_lookup) | real_names | set(faker.roster_names)
    exact_secrets = {s.lower() for s in base_secrets | real_tags}
    long_secrets = [s.lower() for s in base_secrets if len(s) >= 8]
    name_patterns = [(n, re.compile(r"(?<!\w)" + re.escape(n) + r"(?!\w)", re.I)) for n in (real_names | real_roster_names)]

    leaks = []
    for f, doc in scrubbed.items():
        for s in strings(doc):
            low = s.lower()
            if low in exact_secrets:
                leaks.append((f, s[:3] + "..."))
                continue
            hit = next((ls for ls in long_secrets if ls in low), None)
            if hit:
                leaks.append((f, hit[:3] + "..."))
                continue
            hit_name = next((n for n, pat in name_patterns if pat.search(s)), None)
            if hit_name:
                leaks.append((f, hit_name[:3] + "..."))
    # Structural check: identity fields must hold fakes, even for ids the scan above never learned.
    for f, doc in scrubbed.items():
        for key, parent_key, value in identity_values(doc):
            if is_strict_identity_key(key, parent_key):
                if value and not FAKE_ID_RE.match(value):
                    leaks.append((f, f"{key}={value[:3]}..."))
            elif is_uuid_identity_key(key, parent_key):
                if UUID_RE.match(value) and not FAKE_ID_RE.match(value):
                    leaks.append((f, f"{key}={value[:3]}..."))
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
    print(f"Owner -> Player01#TAG01, puuid {faker.fake_id('puuid', owner)}")


if __name__ == "__main__":
    main()
