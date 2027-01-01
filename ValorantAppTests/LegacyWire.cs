using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

internal static class LegacyWire
{
    public static string Account(string body) => Convert(body, "account");
    public static string Mmr(string body) => Convert(body, "mmr");
    public static string History(string body) => Convert(body, "history");
    public static string Matches(string body) => Convert(body, "matches");

    private static string Convert(string body, string kind)
    {
        try
        {
            var root = JObject.Parse(body);
            var data = root["data"];
            if (data == null || data.Type == JTokenType.Null || (root["status"] != null && (int?)root["status"] != 200)) return body;
            if (kind == "history") { root.Remove("name"); root.Remove("tag"); }
            Transform(data, kind);
            return root.ToString(Newtonsoft.Json.Formatting.None);
        }
        catch (Newtonsoft.Json.JsonException) { return body; }
    }

    private static JToken? Copy(JToken? value) => value?.DeepClone();
    private static JObject Named(JToken? value) => new JObject { ["name"] = Copy(value) };
    private static JObject Tier(JToken? id, JToken? name) => new JObject { ["id"] = Copy(id), ["name"] = Copy(name) };
    private static JToken? Time(JToken? seconds) => seconds == null || seconds.Type == JTokenType.Null ? null : JToken.FromObject(System.DateTimeOffset.FromUnixTimeSeconds((long)seconds).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"));
    private static JObject? Abilities(JToken? a) => a is not JObject ? null : new JObject { ["grenade"] = Copy(a["c_cast"]), ["ability1"] = Copy(a["q_cast"]), ["ability2"] = Copy(a["e_cast"]), ["ultimate"] = Copy(a["x_cast"]) };
    private static JObject Person(JToken? id, JToken? display, JToken? team)
    {
        var parts = ((string?)display)?.Split(new[] { '#' }, 2);
        return new JObject { ["puuid"] = Copy(id), ["name"] = parts?[0], ["tag"] = parts?.Length > 1 ? parts[1] : null, ["team"] = Copy(team) };
    }
    private static JArray? Locations(JToken? locations) => locations is not JArray a ? null : new JArray(a.Select(x => new JObject { ["player"] = Person(x["player_puuid"], x["player_display_name"], x["player_team"]), ["location"] = Copy(x["location"]), ["view_radians"] = Copy(x["view_radians"]) }));
    private static JObject? Spike(JToken? e, string prefix) => e is not JObject || e[prefix == "plant" ? "planted_by" : "defused_by"] is not JObject ? null : new JObject { ["round_time_in_ms"] = Copy(e[prefix + "_time_in_round"]), ["location"] = Copy(e[prefix + "_location"]), ["player"] = e[prefix == "plant" ? "planted_by" : "defused_by"] is JObject p ? Person(p["puuid"], p["display_name"], p["team"]) : null, ["player_locations"] = Locations(e["player_locations_on_" + prefix]) };
    private static JObject? RoundAbilities(JToken? a) => a is not JObject ? null : new JObject { ["grenade"] = Copy(a["c_casts"]), ["ability_1"] = Copy(a["q_casts"]), ["ability_2"] = Copy(a["e_casts"]), ["ultimate"] = Copy(a["x_casts"]) };
    private static JObject? RoundEconomy(JToken? e) => e is not JObject ? null : new JObject { ["loadout_value"] = Copy(e["loadout_value"]), ["remaining"] = Copy(e["remaining"]), ["weapon"] = Equipment(e["weapon"]), ["armor"] = Equipment(e["armor"]) };
    private static JObject? Equipment(JToken? e) => e is not JObject || e["id"]?.Type == JTokenType.Null ? null : new JObject { ["id"] = Copy(e["id"]), ["name"] = Copy(e["name"]) };
    private static JObject Kill(JToken k, int round) => new JObject { ["round"] = round, ["time_in_round_in_ms"] = Copy(k["kill_time_in_round"]), ["time_in_match_in_ms"] = Copy(k["kill_time_in_match"]), ["killer"] = Person(k["killer_puuid"], k["killer_display_name"], k["killer_team"]), ["victim"] = Person(k["victim_puuid"], k["victim_display_name"], k["victim_team"]), ["location"] = Copy(k["victim_death_location"]), ["weapon"] = new JObject { ["id"] = Copy(k["damage_weapon_id"]), ["name"] = Copy(k["damage_weapon_name"]) }, ["secondary_fire_mode"] = Copy(k["secondary_fire_mode"]), ["player_locations"] = Locations(k["player_locations_on_kill"]), ["assistants"] = k["assistants"] is JArray a ? new JArray(a.Select(x => Person(x["assistant_puuid"], x["assistant_display_name"], x["assistant_team"]))) : null };
    private static void Transform(JToken data, string kind)
    {
        if (kind == "account" && data is JObject account)
        {
            if (account["card"] is JObject card) account["card"] = Copy(card["id"]);
            account.Remove("last_update");
            account.Remove("last_update_raw");
            return;
        }
        if (kind == "mmr" && data is JObject mmr)
        {
            var c = mmr["current_data"]; var h = mmr["highest_rank"];
            mmr.Replace(new JObject { ["account"] = new JObject { ["name"] = Copy(mmr["name"]), ["tag"] = Copy(mmr["tag"]) }, ["current"] = c is not JObject ? null : new JObject { ["tier"] = Tier(c?["currenttier"], c?["currenttierpatched"]), ["rr"] = Copy(c?["ranking_in_tier"]), ["last_change"] = Copy(c?["mmr_change_to_last_game"]), ["elo"] = Copy(c?["elo"]), ["games_needed_for_rating"] = Copy(c?["games_needed_for_rating"]) }, ["peak"] = new JObject { ["tier"] = Tier(h?["tier"], h?["patched_tier"]), ["season"] = new JObject { ["short"] = Copy(h?["season"]) } } });
        }
        else if (kind == "history" && data is JArray history)
            history.Replace(new JObject { ["history"] = new JArray(history.Select(h => new JObject { ["tier"] = Tier(h["currenttier"], h["currenttierpatched"]), ["match_id"] = Copy(h["match_id"]), ["map"] = Copy(h["map"]), ["season"] = new JObject { ["id"] = Copy(h["season_id"]) }, ["rr"] = Copy(h["ranking_in_tier"]), ["last_change"] = Copy(h["mmr_change_to_last_game"]), ["elo"] = Copy(h["elo"]), ["date"] = Time(h["date_raw"]) })) });
        else if (kind == "matches" && data is JArray matches)
            foreach (var match in matches.OfType<JObject>()) ConvertMatch(match);
    }
    private static void ConvertMatch(JObject match)
    {
        if (match["metadata"] is not JObject m) return;
        var rounds = match["rounds"] as JArray; var kills = new JArray(); var wireRounds = new JArray();
        if (rounds != null) foreach (var pair in rounds.Select((round, index) => (round, index)))
        {
            var stats = new JArray();
            foreach (var s in pair.round["player_stats"] as JArray ?? new JArray())
            {
                foreach (var k in s["kill_events"] as JArray ?? new JArray()) kills.Add(Kill(k, pair.index));
                var damage = s["damage_events"] as JArray;
                stats.Add(new JObject { ["player"] = Person(s["player_puuid"], s["player_display_name"], s["player_team"]), ["ability_casts"] = RoundAbilities(s["ability_casts"]), ["stats"] = new JObject { ["score"] = Copy(s["score"]), ["kills"] = Copy(s["kills"]), ["headshots"] = Copy(s["headshots"]), ["bodyshots"] = Copy(s["bodyshots"]), ["legshots"] = Copy(s["legshots"]) }, ["damage_events"] = damage == null ? null : new JArray(damage.Select(d => new JObject { ["player"] = Person(d["receiver_puuid"], d["receiver_display_name"], d["receiver_team"]), ["damage"] = Copy(d["damage"]), ["bodyshots"] = Copy(d["bodyshots"]), ["headshots"] = Copy(d["headshots"]), ["legshots"] = Copy(d["legshots"]) })), ["economy"] = RoundEconomy(s["economy"]), ["was_afk"] = Copy(s["was_afk"]), ["received_penalty"] = Copy(s["was_penalized"]), ["stayed_in_spawn"] = Copy(s["stayed_in_spawn"]) });
            }
            var plant = Spike(pair.round["plant_events"], "plant");
            if (plant != null) plant["site"] = Copy(pair.round["plant_events"]?["plant_site"]);
            wireRounds.Add(new JObject { ["id"] = pair.index, ["winning_team"] = Copy(pair.round["winning_team"]), ["result"] = (string?)pair.round["end_type"] switch { "Eliminated" => "Elimination", "Bomb defused" => "Defuse", "Bomb detonated" => "Detonate", "Round timer expired" => "", var result => result }, ["plant"] = plant, ["defuse"] = Spike(pair.round["defuse_events"], "defuse"), ["stats"] = stats });
        }
        while (wireRounds.Count < ((int?)m["rounds_played"] ?? 0))
            wireRounds.Add(new JObject { ["id"] = wireRounds.Count, ["stats"] = new JArray() });
        var players = match["players"]?["all_players"] as JArray;
        var wirePlayers = players == null ? null : new JArray(players.Select(p => { var stats = p["stats"] as JObject; var ws = stats == null ? null : (JObject)stats.DeepClone(); if (ws != null) ws["damage"] = new JObject { ["dealt"] = Copy(p["damage_made"]), ["received"] = Copy(p["damage_received"]) }; return new JObject { ["puuid"] = Copy(p["puuid"]), ["name"] = Copy(p["name"]), ["tag"] = Copy(p["tag"]), ["team_id"] = Copy(p["team"]), ["account_level"] = Copy(p["level"]), ["agent"] = Named(p["character"]), ["tier"] = Tier(p["currenttier"], p["currenttier_patched"]), ["stats"] = ws, ["ability_casts"] = Abilities(p["ability_casts"]), ["party_id"] = Copy(p["party_id"]), ["behavior"] = Copy(p["behavior"]), ["economy"] = Copy(p["economy"]) }; }));
        var teams = match["teams"]; var wireTeams = new JArray();
        foreach (var id in new[] { "Red", "Blue" }) { var t = teams?[id.ToLowerInvariant()]; wireTeams.Add(new JObject { ["team_id"] = id, ["won"] = Copy(t?["has_won"]), ["rounds"] = new JObject { ["won"] = Copy(t?["rounds_won"]), ["lost"] = Copy(t?["rounds_lost"]) } }); }
        match["metadata"] = new JObject { ["match_id"] = Copy(m["matchid"]), ["map"] = Named(m["map"]), ["game_version"] = Copy(m["game_version"]), ["game_length_in_ms"] = ((int?)m["game_length"] ?? 0) * 1000, ["started_at"] = Time(m["game_start"]) ?? (DateTimeOffset.TryParse((string?)m["game_start_patched"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var started) ? JToken.FromObject(started.ToString("yyyy-MM-ddTHH:mm:ssZ")) : null), ["queue"] = new JObject { ["name"] = Copy(m["mode"]), ["id"] = Copy(m["mode_id"]), ["mode_type"] = Copy(m["queue"]) }, ["season"] = new JObject { ["id"] = Copy(m["season_id"]) }, ["platform"] = Copy(m["platform"]), ["region"] = Copy(m["region"]), ["cluster"] = Copy(m["cluster"]) };
        match.Remove("is_available");
        match["players"] = wirePlayers; match["teams"] = wireTeams; match["rounds"] = wireRounds; match["kills"] = kills;
    }
}

internal sealed class LegacyWireHandler : DelegatingHandler
{
    public LegacyWireHandler(HttpMessageHandler innerHandler) : base(innerHandler) { }

    public static string ForUrl(string url, string body)
    {
        if (url.Contains("/account/", StringComparison.OrdinalIgnoreCase)) return LegacyWire.Account(body);
        if (url.Contains("/mmr-history/", StringComparison.OrdinalIgnoreCase)) return LegacyWire.History(body);
        if (url.Contains("/by-puuid/mmr/", StringComparison.OrdinalIgnoreCase)) return LegacyWire.Mmr(body);
        if (url.Contains("/by-puuid/matches/", StringComparison.OrdinalIgnoreCase)) return LegacyWire.Matches(body);
        return body;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (response.StatusCode != HttpStatusCode.OK || response.Content == null) return response;
        var original = response.Content;
        var body = await original.ReadAsStringAsync(cancellationToken);
        var converted = ForUrl(request.RequestUri?.AbsolutePath ?? "", body);
        if (converted != body)
        {
            var content = new StringContent(converted, System.Text.Encoding.UTF8, "application/json");
            response.Content = content;
            original.Dispose();
        }
        return response;
    }
}
