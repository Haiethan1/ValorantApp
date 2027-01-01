using System.Text;
using System.Globalization;
using System.Text.Json;

namespace ValorantAppTests;

internal static class RoundReplayContract
{
    private sealed class InvalidReplay : Exception { }
    private static void Require(bool value) { if (!value) throw new InvalidReplay(); }
    private static void Object(JsonElement e, params string[] keys)
    {
        Require(e.ValueKind == JsonValueKind.Object);
        var names = e.EnumerateObject().Select(p => p.Name).ToArray();
        Require(names.Length == keys.Length && names.Distinct(StringComparer.Ordinal).Count() == names.Length && keys.All(names.Contains));
    }
    private static void Text(JsonElement e, bool nullable = false)
    {
        Require(e.ValueKind == JsonValueKind.String || nullable && e.ValueKind == JsonValueKind.Null);
        if (e.ValueKind == JsonValueKind.String) _ = e.GetString();
    }
    private static void Number(JsonElement e, bool nullable = false, bool nonnegative = false)
    {
        if (nullable && e.ValueKind == JsonValueKind.Null) return;
        Require(e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out _));
        if (nonnegative) Require(e.GetInt64() >= 0);
    }
    private static void Bool(JsonElement e) => Require(e.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null);
    private static void Position(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Null) return;
        Object(e, "x", "y"); Number(e.GetProperty("x")); Number(e.GetProperty("y"));
    }
    private static int Reference(JsonElement e, HashSet<string> refs, bool nullable = false)
    {
        if (nullable && e.ValueKind == JsonValueKind.Null) return int.MaxValue;
        Text(e); var value = e.GetString()!; Require(refs.Contains(value)); return int.Parse(value.AsSpan(1));
    }
    private static void SortedRefs(JsonElement a, HashSet<string> refs)
    {
        Require(a.ValueKind == JsonValueKind.Array); var previous = -1;
        foreach (var x in a.EnumerateArray()) { var current = Reference(x, refs); Require(current >= previous); previous = current; }
    }
    public static string? Validate(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json); var r = doc.RootElement;
            Require(r.ValueKind == JsonValueKind.Object);
            var versions = r.EnumerateObject().Where(p => p.NameEquals("schemaVersion")).ToArray();
            Require(versions.Length == 1); Number(versions[0].Value);
            if (versions[0].Value.GetInt64() != 1) return "unsupported_schema_version";
            Object(r, "schemaVersion", "map", "roundNumber", "players", "outcome", "economy", "events");
            Text(r.GetProperty("map"), true); Number(r.GetProperty("roundNumber"), nonnegative: true); Require(r.GetProperty("roundNumber").GetInt64() > 0);
            var players = r.GetProperty("players"); Require(players.ValueKind == JsonValueKind.Array); var refs = new HashSet<string>(StringComparer.Ordinal); var i = 0;
            foreach (var p in players.EnumerateArray())
            {
                Object(p, "ref", "team", "agent"); Text(p.GetProperty("ref")); Require(p.GetProperty("ref").GetString() == $"p{i++}"); refs.Add(p.GetProperty("ref").GetString()!);
                Text(p.GetProperty("team")); Require(p.GetProperty("team").GetString() is "blue" or "red"); Text(p.GetProperty("agent"), true);
            }
            var outcome = r.GetProperty("outcome"); Object(outcome, "winningTeam", "endType", "bombPlanted", "bombDefused");
            Text(outcome.GetProperty("winningTeam"), true); Require(outcome.GetProperty("winningTeam").GetString() is null or "blue" or "red");
            Text(outcome.GetProperty("endType"), true); Require(outcome.GetProperty("endType").GetString() is null or "eliminated" or "defused" or "detonated" or "time_expired" or "unknown");
            Bool(outcome.GetProperty("bombPlanted")); Bool(outcome.GetProperty("bombDefused"));
            var economy = r.GetProperty("economy"); Require(economy.ValueKind == JsonValueKind.Array && economy.GetArrayLength() == refs.Count); i = 0;
            foreach (var e in economy.EnumerateArray())
            {
                Object(e, "player", "loadoutValue", "spent", "remaining", "weaponId", "weaponName", "armorId", "armorName");
                Require(Reference(e.GetProperty("player"), refs) == i++);
                foreach (var k in new[] { "loadoutValue", "spent", "remaining" }) Number(e.GetProperty(k), true);
                foreach (var k in new[] { "weaponId", "weaponName", "armorId", "armorName" }) Text(e.GetProperty(k), true);
            }
            var events = r.GetProperty("events"); Require(events.ValueKind == JsonValueKind.Array);
            (long, long, int, int, int) previous = (-1, 0, 0, 0, 0);
            foreach (var e in events.EnumerateArray())
            {
                Object(e, "type", "timeMs", "actor", "victim", "assistants", "weapon", "secondaryFire", "site", "position", "snapshots");
                Text(e.GetProperty("type")); var type = e.GetProperty("type").GetString(); var rank = type switch { "kill" => 0, "plant" => 1, "defuse" => 2, _ => -1 }; Require(rank >= 0);
                var time = e.GetProperty("timeMs"); Number(time, true, true);
                var actor = Reference(e.GetProperty("actor"), refs, true); var victim = Reference(e.GetProperty("victim"), refs, true);
                var order = (time.ValueKind == JsonValueKind.Null ? 1L : 0L, time.ValueKind == JsonValueKind.Null ? 0L : time.GetInt64(), rank, actor, victim);
                Require(order.CompareTo(previous) >= 0); previous = order;
                SortedRefs(e.GetProperty("assistants"), refs); var weapon = e.GetProperty("weapon");
                if (type == "kill") { Object(weapon, "id", "name"); Text(weapon.GetProperty("id"), true); Text(weapon.GetProperty("name"), true); }
                else { Require(weapon.ValueKind == JsonValueKind.Null && victim == int.MaxValue && e.GetProperty("assistants").GetArrayLength() == 0 && e.GetProperty("secondaryFire").ValueKind == JsonValueKind.Null); }
                Bool(e.GetProperty("secondaryFire")); Text(e.GetProperty("site"), true); if (type != "plant") Require(e.GetProperty("site").ValueKind == JsonValueKind.Null); Position(e.GetProperty("position"));
                var snapshots = e.GetProperty("snapshots");
                if (snapshots.ValueKind != JsonValueKind.Null)
                {
                    Require(snapshots.ValueKind == JsonValueKind.Array); var prev = -1;
                    foreach (var s in snapshots.EnumerateArray()) { Object(s, "player", "position", "facingMilliRad"); var current = Reference(s.GetProperty("player"), refs); Require(current >= prev); prev = current; Position(s.GetProperty("position")); Number(s.GetProperty("facingMilliRad"), true); }
                }
            }
            return null;
        }
        catch (JsonException) { return "invalid_json"; }
        catch (Exception e) when (e is InvalidReplay or InvalidOperationException or FormatException or OverflowException or KeyNotFoundException) { return "invalid_replay"; }
    }
    private static void WriteString(StringBuilder output, string value)
    {
        output.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': output.Append("\\\""); break;
                case '\\': output.Append("\\\\"); break;
                case '\b': output.Append("\\b"); break;
                case '\t': output.Append("\\t"); break;
                case '\n': output.Append("\\n"); break;
                case '\f': output.Append("\\f"); break;
                case '\r': output.Append("\\r"); break;
                default:
                    if (c < 0x20) output.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else output.Append(c);
                    break;
            }
        }
        output.Append('"');
    }
    private static void Write(StringBuilder output, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                output.Append('{'); var first = true;
                foreach (var p in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)) { if (!first) output.Append(','); first = false; WriteString(output, p.Name); output.Append(':'); Write(output, p.Value); }
                output.Append('}'); break;
            case JsonValueKind.Array:
                output.Append('['); var firstItem = true;
                foreach (var item in value.EnumerateArray()) { if (!firstItem) output.Append(','); firstItem = false; Write(output, item); }
                output.Append(']'); break;
            case JsonValueKind.String: WriteString(output, value.GetString()!); break;
            case JsonValueKind.Number: output.Append(value.GetInt64().ToString(CultureInfo.InvariantCulture)); break;
            case JsonValueKind.True: output.Append("true"); break;
            case JsonValueKind.False: output.Append("false"); break;
            case JsonValueKind.Null: output.Append("null"); break;
        }
    }
    public static byte[] Canonicalize(string json)
    {
        if (Validate(json) is not null) throw new ArgumentException("Invalid replay", nameof(json));
        return CanonicalizeUnchecked(json);
    }
    internal static byte[] CanonicalizeUnchecked(string json)
    {
        using var doc = JsonDocument.Parse(json); var output = new StringBuilder();
        Write(output, doc.RootElement);
        return Encoding.UTF8.GetBytes(output.ToString());
    }
    public static bool Compare(string expected, string actual) => Validate(expected) is null && Validate(actual) is null && Canonicalize(expected).SequenceEqual(Canonicalize(actual));
}
