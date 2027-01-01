# Round replay contract v1

A round replay is unrelated to `tools/replay`. The versioned manifest at `contracts/round-replay/v1/manifest.json` is the language-independent conformance suite. Its paths are relative to the repository root. `caseSetVersion` is 1; conversion cases specify input path, zero-based `matchIndex`, one-based `round`, and either expected replay path or error code. Read cases specify a replay and error; reject cases specify a conversion case and an actual replay that must compare unequal.

## Conversion

Input is raw HenrikDev v3 JSON `{"data":[match,...]}`, matchIndex and round number. Read raw JSON, not C# models: those turn missing numbers into zero and drop weapon id/name. A replay describes exactly one round. Every key shown below is required, even when its value is null; missing is never zero. Arrays are never null except snapshots. All numbers are integers.

`roundNumber` is the 1-based position in `match.rounds`. Event `timeMs` is integer milliseconds since the start of the round.

Conversion checks errors in this order:

1. Unparseable JSON: `invalid_json`.
2. Missing or non-array `data`, `matchIndex` outside `data`, missing or non-array `players.all_players`, a team other than Red or Blue (ignoring case), a roster entry without a puuid or with a duplicate puuid, or missing or non-array `rounds`: `invalid_input`.
3. Round number less than 1 or greater than the number of rounds: `round_not_found`.
4. Within the selected round, missing or non-array `player_stats`, duplicate `player_stats` puuid, an assistant or snapshot with a null, absent or empty puuid, an invalid `winning_team`, wrong JSON types, negative time, or non-integer coordinate or time: `invalid_input`. A non-empty unknown puuid anywhere, including `player_stats.player_puuid`, is `unknown_player`. Precedence among multiple defects within one round is unspecified; each error case has exactly one defect.

Null or absent `kill_events` and `assistants` mean empty arrays. Null or absent `secondary_fire_mode`, `metadata`, and `metadata.map` mean null. Coordinates may be negative.

```json
{"schemaVersion":1,"map":"Synthetic","roundNumber":1,"players":[{"ref":"p0","team":"blue","agent":null}],"outcome":{"winningTeam":null,"endType":null,"bombPlanted":null,"bombDefused":null},"economy":[{"player":"p0","loadoutValue":0,"spent":null,"remaining":null,"weaponId":null,"weaponName":null,"armorId":null,"armorName":null}],"events":[{"type":"kill","timeMs":null,"actor":"p0","victim":null,"assistants":[],"weapon":{"id":null,"name":null},"secondaryFire":null,"site":null,"position":null,"snapshots":null}]}
```

Roster: take all `players.all_players`, require team Red or Blue ignoring case, and sort by team (blue first), then character ordinal (null last), then puuid ordinal. Assign `p0`, `p1`, ... in that order; never emit the puuid. Agent is character, map is metadata.map. A null or absent killer, victim, planter or defuser puuid maps to null; nonempty puuid outside the roster is `unknown_player`. Assistants and snapshots require a puuid. Economy has one entry per player in ref order, from round `player_stats[].economy`: loadout_value, spent, remaining, weapon.id/name, armor.id/name. Missing entry means all null values. The converter maps empty weapon/armor id or name to null and lowercases ids in ASCII. Never copy asset URLs.

Outcome comes from winning_team, bomb_planted and bomb_defused. Map winning_team Red or Blue ignoring case to `red` or `blue`, null or absent to null, and anything else to `invalid_input`. Map end_type `Eliminated` to `eliminated`, `Bomb defused` to `defused`, `Bomb detonated` to `detonated`, `Round timer expired` to `time_expired`, other strings to `unknown`, and null to null.

Kills come from each player_stats kill_events: killer_puuid, victim_puuid, victim_death_location, kill_time_in_round, secondary_fire_mode, assistants[].assistant_puuid, damage_weapon_id/name, and player_locations_on_kill become actor, victim, position, timeMs, secondaryFire, assistants, weapon and snapshots. Kill weapon is always an object, even if both fields are null; site is null. Sort assistants by numeric ref.

Emit a plant if bomb_planted is true or any plant_events plant_time_in_round, plant_site, planted_by or plant_location is non-null. Use planted_by.puuid, plant_site, plant_location, plant_time_in_round, player_locations_on_plant for actor, site, position, timeMs, snapshots. Emit a defuse under the same rule using bomb_defused, defuse_events and defuse_time_in_round, defused_by, defuse_location, player_locations_on_defuse; site is null. Both have null victim, weapon and secondaryFire, and empty assistants. A source plant object whose relevant fields are all null does not itself imply a plant.

Snapshots absent or null become null; an empty array stays empty. Each contains player, position from location, and facingMilliRad from view_radians multiplied by 1000 in IEEE double and rounded half away from zero (1.0625 becomes 1063). Sort snapshots by numeric ref. Preserve duplicate assistants and snapshots; never deduplicate them. Positions are `{x,y}` integer pairs; a position object with missing or null x or y is `invalid_input`. Coordinates and angle retain source values; no axis or direction convention is implied. Negative times and non-integer coordinates or times are `invalid_input`. Missing timestamps remain null; do not drop, infer, or zero events.

Sort events by timeMs ascending, null last; then type kill, plant, defuse; then actor numeric ref (null last), victim numeric ref (null last); then source order (player_stats index, kill_events index). Preserve all events, including ties.

## Validation and comparison

Canonical form is RFC 8785 JSON restricted to integers: UTF-8 without BOM, object keys ordinal, minimal string escaping with literal non-ASCII, no whitespace or final newline. Arrays remain unchanged: the canonicalizer must never sort, deduplicate, or drop elements. Validate both documents before comparing canonical bytes: exact key sets and types, no duplicate keys or floats, known refs, and non-decreasing event order by time/null-last/type/actor/victim. Validate checks structure only; id/name normalization is a converter rule. Committed files may be pretty-printed. A different event count, order, value, or null value must compare unequal.

Write numbers from their Int64 values, so `-0` becomes `0`. Escape only quotation marks, backslashes and control characters; use `\b`, `\t`, `\n`, `\f` and `\r` where applicable and lowercase `\u00xx` for other controls. Emit all other characters literally, including U+2028 and non-BMP characters.

Stable error codes are `invalid_json`, `invalid_input`, `round_not_found`, `unknown_player`, `unsupported_schema_version`, and `invalid_replay`. Only the code is compared; messages must not echo identifiers. Conversion failure yields exactly `{"error":"<code>"}` and no partial replay. An unsupported present schemaVersion returns `unsupported_schema_version`; absent schemaVersion is `invalid_replay`.

Local viewer: [Round replay viewer](../tools/round-replay-viewer/README.md).
