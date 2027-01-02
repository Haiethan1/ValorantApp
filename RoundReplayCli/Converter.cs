using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using ValorantApp.HenrikJson;
using ValorantApp.Valorant.Helpers;
using ValorantApp.Valorant.Enums;
using ValorantAppTests;

namespace RoundReplayCli
{
    internal sealed class ContractException(string code) : Exception
    {
        public string Code { get; } = code;
    }

    internal static class Converter
    {
        private static ContractException Bad() => new("invalid_input");
        private static JsonElement Object(JsonElement e) => e.ValueKind == JsonValueKind.Object ? e : throw Bad();
        private static JsonElement Get(JsonElement e, string key)
        {
            if (e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return default;
            if (e.ValueKind != JsonValueKind.Object)
                throw Bad();
            return e.TryGetProperty(key, out var v) ? v : default;
        }

        private static string? Str(JsonElement e)
        {
            if (e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return null;
            if (e.ValueKind != JsonValueKind.String)
                throw Bad();
            return e.GetString();
        }

        private static long? Num(JsonElement e, bool nonnegative = false)
        {
            if (e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return null;
            if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt64(out var n) || nonnegative && n < 0)
                throw Bad();
            return n;
        }

        private static bool? Bool(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Bad()
        };
        private static IEnumerable<JsonElement> Arr(JsonElement e, bool required = false)
        {
            if (!required && e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return [];
            if (e.ValueKind != JsonValueKind.Array)
                throw Bad();
            return e.EnumerateArray().ToArray();
        }

        private static object? Pos(JsonElement e)
        {
            if (e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return null;
            return D(("x", Num(Get(e, "x")) ?? throw Bad()), ("y", Num(Get(e, "y")) ?? throw Bad()));
        }

        private static Dictionary<string, object?> D(params (string, object?)[] pairs) => pairs.ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
        private static string? Asset(JsonElement e, string key, bool id = false)
        {
            var s = Str(Get(e, key));
            if (s == "")
                return null;
            return id && s != null ? string.Concat(s.Select(c => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c)) : s;
        }

        private static int RefIndex(string? r) => r == null ? int.MaxValue : int.Parse(r.AsSpan(1));
        private static byte[] Json(object? value)
        {
            using var stream = new MemoryStream();
            using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                Write(w, value);
            return stream.ToArray();
        }

        private static void Write(Utf8JsonWriter w, object? v)
        {
            switch (v)
            {
                case null:
                    w.WriteNullValue();
                    break;
                case string s:
                    w.WriteStringValue(s);
                    break;
                case bool b:
                    w.WriteBooleanValue(b);
                    break;
                case int n:
                    w.WriteNumberValue(n);
                    break;
                case long n:
                    w.WriteNumberValue(n);
                    break;
                case Dictionary<string, object?> d:
                    w.WriteStartObject();
                    foreach (var p in d.OrderBy(p => p.Key, StringComparer.Ordinal))
                    {
                        w.WritePropertyName(p.Key);
                        Write(w, p.Value);
                    }

                    w.WriteEndObject();
                    break;
                case System.Collections.IEnumerable a:
                    w.WriteStartArray();
                    foreach (var x in a)
                        Write(w, x);
                    w.WriteEndArray();
                    break;
                default:
                    throw Bad();
            }
        }

        public static byte[] Convert(string json, int matchIndex, int roundNumber, bool analyze)
        {
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(json);
            }
            catch (JsonException)
            {
                throw new ContractException("invalid_json");
            }

            using (doc)
                return ConvertParsed(doc.RootElement, matchIndex, roundNumber, analyze, false);
        }

        internal static byte[] ConvertParsed(JsonElement root, int matchIndex, int roundNumber, bool analyze, bool uncheckedCanonical)
        {
            var data = Arr(Get(root, "data"), true).ToArray();
            if (matchIndex < 0 || matchIndex >= data.Length)
                throw Bad();
            var match = data[matchIndex];
            var roster = ReadRoster(match);
            var refs = roster.Select((p, i) => (p.id!, r: "p" + i)).ToDictionary(p => p.Item1, p => p.r, StringComparer.Ordinal);
            string? Ref(string? id, bool required = false)
            {
                if (string.IsNullOrEmpty(id))
                {
                    if (required)
                        throw Bad();
                    return null;
                }

                return refs.TryGetValue(id, out var r) ? r : throw new ContractException("unknown_player");
            }

            var rounds = Arr(Get(match, "rounds"), true).ToArray();
            if (roundNumber < 1 || roundNumber > rounds.Length)
                throw new ContractException("round_not_found");
            var round = rounds[roundNumber - 1];
            var stats = Arr(Get(round, "player_stats"), true).ToArray();
            var statsById = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var s in stats)
            {
                Object(s);
                var id = Str(Get(s, "player_puuid"));
                if (string.IsNullOrEmpty(id))
                    throw Bad();
                Ref(id);
                if (!statsById.TryAdd(id, s))
                    throw Bad();
            }

            var winning = Str(Get(round, "winning_team"));
            if (winning != null && !string.Equals(winning, "blue", StringComparison.OrdinalIgnoreCase) && !string.Equals(winning, "red", StringComparison.OrdinalIgnoreCase))
                throw Bad();
            var end = Str(Get(round, "end_type"));
            var planted = Bool(Get(round, "bomb_planted"));
            var defused = Bool(Get(round, "bomb_defused"));
            var economy = ReadEconomy(roster, refs, statsById);
            var (events, modelStats, plant, defuse) = ReadEvents(round, stats, planted, defused, analyze, refs);
            if (analyze)
                return Analyze(match, roundNumber, winning, end, planted, defused, plant, defuse, modelStats, roster, refs);
            var ordered = events.OrderBy(e => e["timeMs"] == null ? 1 : 0).ThenBy(e => (long?)e["timeMs"]).ThenBy(e => (string)e["type"]! switch
            {
                "kill" => 0,
                "plant" => 1,
                _ => 2
            }).ThenBy(e => RefIndex((string?)e["actor"])).ThenBy(e => RefIndex((string?)e["victim"])).ToArray();
            var replay = D(("schemaVersion", 1),
                ("map", Str(Get(Get(match, "metadata"), "map"))),
                ("roundNumber", roundNumber),
                ("players", roster.Select(p => D(("ref", refs[p.id!]),
                ("team", p.team!.ToLowerInvariant()),
                ("agent", p.agent))).ToArray()),
                ("outcome", D(("winningTeam", winning?.ToLowerInvariant()),
                ("endType", end switch
            {
                null => null,
                "Eliminated" => "eliminated",
                "Bomb defused" => "defused",
                "Bomb detonated" => "detonated",
                "Round timer expired" => "time_expired",
                _ => "unknown"
            }), ("bombPlanted", planted), ("bombDefused", defused))), ("economy", economy), ("events", ordered));
            var text = Encoding.UTF8.GetString(Json(replay));
            return uncheckedCanonical ? RoundReplayContract.CanonicalizeUnchecked(text) : RoundReplayContract.Canonicalize(text);
        }

        private static List<(string? id, string? team, string? agent)> ReadRoster(JsonElement match)
        {
            var roster = Arr(Get(Get(match, "players"), "all_players"), true).Select(p => (id: Str(Get(Object(p), "puuid")), team: Str(Get(p, "team")), agent: Str(Get(p, "character")))).ToList();
            if (roster.Any(p => string.IsNullOrEmpty(p.id) || !(string.Equals(p.team, "blue", StringComparison.OrdinalIgnoreCase) || string.Equals(p.team, "red", StringComparison.OrdinalIgnoreCase))) || roster.Select(p => p.id).Distinct(StringComparer.Ordinal).Count() != roster.Count)
                throw Bad();
            roster = roster.OrderBy(p => p.team, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.agent == null ? 1 : 0)
                .ThenBy(p => p.agent, StringComparer.Ordinal)
                .ThenBy(p => p.id, StringComparer.Ordinal).ToList();
            return roster;
        }

        private static Dictionary<string, object?>[] ReadEconomy(List<(string? id, string? team, string? agent)> roster, Dictionary<string, string> refs, Dictionary<string, JsonElement> statsById)
        {
            return roster.Select(p =>
            {
                statsById.TryGetValue(p.id!, out var s);
                var e = Get(s, "economy");
                var weapon = Get(e, "weapon");
                var armor = Get(e, "armor");
                return D(("player", refs[p.id!]),
                    ("loadoutValue", Num(Get(e, "loadout_value"))),
                    ("spent", Num(Get(e, "spent"))),
                    ("remaining", Num(Get(e, "remaining"))),
                    ("weaponId", Asset(weapon, "id", true)),
                    ("weaponName", Asset(weapon, "name")),
                    ("armorId", Asset(armor, "id", true)),
                    ("armorName", Asset(armor, "name")));
            }).ToArray();
        }

        private static byte[] Analyze(JsonElement match, int roundNumber, string? winning, string? end, bool? planted, bool? defused, JsonElement plant, JsonElement defuse, List<MatchRoundPlayerStatsJson> modelStats,
            List<(string? id, string? team, string? agent)> roster,
            Dictionary<string, string> refs)
        {
            string? Ref(string? id) => string.IsNullOrEmpty(id) ? null : refs.TryGetValue(id, out var value) ? value : throw new ContractException("unknown_player");
            var mode = Str(Get(Get(match, "metadata"), "mode"));
            var parsedMode = ModesExtension.ModeFromString(mode ?? "");
            bool dm = parsedMode == Modes.Deathmatch;
            bool excluded = parsedMode is Modes.Deathmatch or Modes.TeamDeathmatch or Modes.Escalation or Modes.SnowBallFight;
            var model = new MatchRoundsJson
            {
                Winning_Team = winning,
                End_Type = end,
                Bomb_Planted = planted,
                Bomb_Defused = defused,
                Plant_Events = new()
                {
                    Plant_Time_In_Round = ToInt(Num(Get(plant, "plant_time_in_round"), true))
                },
                Defuse_Events = new()
                {
                    Defuse_Time_In_Round = ToInt(Num(Get(defuse, "defuse_time_in_round"), true))
                },
                Player_Stats = modelStats.ToArray()
            };
            var opening = dm ? null : RoundRules.OpeningKill(model);
            var clutches = roster.Select(p => RoundRules.Clutched(model, p.team, p.id!)).ToArray();
            object? cs = excluded || clutches.All(c => c == null) ? null : roster.Where((p, i) => clutches[i] == true).Select(p => refs[p.id!]).ToArray();
            return Json(D(("schemaVersion", 1),
                ("roundNumber", roundNumber),
                ("clutches", cs),
                ("openingDuel", opening == null ? null : D(("actor", Ref(opening.Killer_Puuid)),
                ("victim", Ref(opening.Victim_Puuid)),
                ("timeMs", opening.Kill_Time_In_Round)))));
        }

        private static (List<Dictionary<string, object?>> events, List<MatchRoundPlayerStatsJson> modelStats, JsonElement plant, JsonElement defuse) ReadEvents(JsonElement round, JsonElement[] stats, bool? planted, bool? defused, bool analyze,
            Dictionary<string, string> refs)
        {
            string? Ref(string? id, bool required = false)
            {
                if (string.IsNullOrEmpty(id))
                {
                    if (required)
                        throw Bad();
                    return null;
                }

                return refs.TryGetValue(id, out var value) ? value : throw new ContractException("unknown_player");
            }

            object? Snapshots(JsonElement a)
            {
                if (a.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    return null;
                return Arr(a, true).Select(s =>
                {
                    Object(s);
                    var angle = Get(s, "view_radians");
                    long? facing = null;
                    if (angle.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    {
                        if (angle.ValueKind != JsonValueKind.Number || !angle.TryGetDouble(out var d) || !double.IsFinite(d) || !double.IsFinite(d *= 1000) || d >= 9223372036854775808.0 || d < -9223372036854775808.0)
                            throw Bad();
                        facing = checked((long)Math.Round(d, MidpointRounding.AwayFromZero));
                    }

                    return D(("player", Ref(Str(Get(s, "player_puuid")), true)), ("position", Pos(Get(s, "location"))), ("facingMilliRad", facing));
                }).OrderBy(s => RefIndex((string?)s["player"])).ToArray();
            }

            var events = new List<Dictionary<string, object?>>();
            var modelStats = new List<MatchRoundPlayerStatsJson>();
            foreach (var s in stats)
            {
                var kills = new List<RoundKillEventsJson>();
                foreach (var k in Arr(Get(s, "kill_events")))
                {
                    Object(k);
                    var time = Num(Get(k, "kill_time_in_round"), true);
                    var actorId = Str(Get(k, "killer_puuid"));
                    var victimId = Str(Get(k, "victim_puuid"));
                    var locs = Get(k, "player_locations_on_kill");
                    var ev = D(("type", "kill"),
                        ("timeMs", time),
                        ("actor", Ref(actorId)),
                        ("victim", Ref(victimId)),
                        ("assistants", Arr(Get(k, "assistants")).Select(a => Ref(Str(Get(Object(a), "assistant_puuid")), true)).OrderBy(RefIndex).ToArray()),
                        ("weapon", D(("id", Asset(k, "damage_weapon_id", true)),
                        ("name", Asset(k, "damage_weapon_name")))),
                        ("secondaryFire", Bool(Get(k, "secondary_fire_mode"))),
                        ("site", null),
                        ("position", Pos(Get(k, "victim_death_location"))),
                        ("snapshots", Snapshots(locs)));
                    events.Add(ev);
                    if (analyze)
                        kills.Add(new RoundKillEventsJson { Kill_Time_In_Round = ToInt(time),
                            Killer_Puuid = actorId,
                            Victim_Puuid = victimId,
                            Killer_Team = Str(Get(k, "killer_team")),
                            Victim_Team = Str(Get(k, "victim_team")),
                            Player_Locations_On_kill = locs.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : Arr(locs, true).Select(l => new RoundPlayerLocationOnEventJson { Player_Puuid = Str(Get(l, "player_puuid")), Player_Team = Str(Get(l, "player_team")) }).ToArray() });
                }

                modelStats.Add(new MatchRoundPlayerStatsJson { Kill_Events = kills.ToArray() });
            }

            var plant = Get(round, "plant_events");
            var defuse = Get(round, "defuse_events");
            void Spike(JsonElement e, string type, bool? flag)
            {
                var time = Num(Get(e, type + "_time_in_round"), true);
                var site = type == "plant" ? Str(Get(e, "plant_site")) : null;
                var by = Get(e, type == "plant" ? "planted_by" : "defused_by");
                var id = Str(Get(by, "puuid"));
                var position = Pos(Get(e, type + "_location"));
                var snaps = Snapshots(Get(e, "player_locations_on_" + type));
                var actor = Ref(id);
                if (flag == true || time != null || site != null || by.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) || position != null)
                    events.Add(D(("type", type),
                        ("timeMs", time),
                        ("actor", actor),
                        ("victim", null),
                        ("assistants", Array.Empty<object>()),
                        ("weapon", null),
                        ("secondaryFire", null),
                        ("site", site),
                        ("position", position),
                        ("snapshots", snaps)));
            }

            Spike(plant, "plant", planted);
            Spike(defuse, "defuse", defused);
            return (events, modelStats, plant, defuse);
        }

        private static int? ToInt(long? n) => n == null ? null : n < int.MinValue || n > int.MaxValue ? throw Bad() : (int)n.Value;
    }
}
