using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ValorantAppTests;

[TestClass]
public class RoundReplayContractTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));
    private static string Read(string path) => File.ReadAllText(Path.Combine(Root, path));
    private static JsonNode Manifest() => JsonNode.Parse(Read("contracts/round-replay/v1/manifest.json"))!;
    private static string Expected(string id) => Read(Manifest()["convertCases"]!.AsArray().Single(x => (string?)x!["id"] == id)!["expected"]!.GetValue<string>());

    [TestMethod]
    public void ManifestFilesAndExpectedReplaysAreValid()
    {
        var manifest = Manifest(); Assert.AreEqual(1, (int)manifest["caseSetVersion"]!); var ids = new HashSet<string>();
        foreach (var group in new[] { "convertCases", "readCases", "rejectCases" })
        foreach (var c in manifest[group]!.AsArray())
        {
            Assert.IsTrue(ids.Add((string)c!["id"]!));
            foreach (var key in new[] { "expected", "replay", "actual" }) if (c[key] is not null) Assert.IsTrue(File.Exists(Path.Combine(Root, (string)c[key]!)));
            if (c["input"] is not null) Assert.IsTrue(File.Exists(Path.Combine(Root, (string)c["input"]!["path"]!)));
            if (c["expected"] is not null) Assert.IsNull(RoundReplayContract.Validate(Read((string)c["expected"]!)));
            if (c["replay"] is not null) Assert.AreEqual((string)c["error"]!, RoundReplayContract.Validate(Read((string)c["replay"]!)));
            if (c["actual"] is not null) Assert.IsFalse(RoundReplayContract.Compare(Expected((string)c["convertCase"]!), Read((string)c["actual"]!)));
        }
    }

    [TestMethod]
    public void UnpairedSurrogateIsInvalidReplayAndDoesNotCompare()
    {
        var valid = Expected("synthetic-ties-and-missing-time");
        var invalid = valid.Replace("Synthetic", "\\ud800", StringComparison.Ordinal);
        Assert.AreEqual("invalid_replay", RoundReplayContract.Validate(invalid));
        Assert.IsFalse(RoundReplayContract.Compare(valid, invalid));
        Assert.IsFalse(RoundReplayContract.Compare(invalid, valid));
    }

    [TestMethod]
    public void ComparisonCannotHideMutations()
    {
        var expected = Expected("lotus-r5-clutch");
        foreach (var mutation in new Action<JsonNode>[] {
            x => x["events"]!.AsArray().RemoveAt(0),
            x => x["events"]!.AsArray().Insert(0, x["events"]![0]!.DeepClone()),
            x => { var a=x["events"]!.AsArray(); var first=a[0]!.DeepClone(); var second=a[1]!.DeepClone(); a[0]=second; a[1]=first; },
            x => x["events"]![0]!["timeMs"] = (int)x["events"]![0]!["timeMs"]! + 1,
            x => x["events"]![0]!["site"] = 0,
            x => x["extra"] = 1,
            x => x["map"] = "https://example.invalid/asset"
        }) { var changed = JsonNode.Parse(expected)!; mutation(changed); Assert.IsFalse(RoundReplayContract.Compare(expected, changed.ToJsonString())); }
        Assert.IsTrue(RoundReplayContract.Compare(expected, expected));
    }

    [TestMethod]
    public void CanonicalFormIsStableAndPreservesArrays()
    {
        var expected = Expected("synthetic-ties-and-missing-time"); var canonical = RoundReplayContract.Canonicalize(expected);
        CollectionAssert.AreEqual(canonical, RoundReplayContract.Canonicalize(Encoding.UTF8.GetString(canonical)));
        using var before = JsonDocument.Parse(expected); using var after = JsonDocument.Parse(canonical);
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(before.RootElement.GetProperty("events").GetRawText()), JsonNode.Parse(after.RootElement.GetProperty("events").GetRawText())));
    }

    [TestMethod]
    public void CanonicalFormUsesIntegerValuesAndMinimalStringEscaping()
    {
        const string valid = "{\"schemaVersion\":1,\"roundNumber\":1,\"players\":[],\"outcome\":{\"winningTeam\":null,\"endType\":null,\"bombPlanted\":null,\"bombDefused\":null},\"economy\":[],\"events\":[{\"type\":\"kill\",\"timeMs\":-0,\"actor\":null,\"victim\":null,\"assistants\":[],\"weapon\":{\"name\":null,\"id\":null},\"secondaryFire\":null,\"site\":null,\"position\":null,\"snapshots\":null}],\"map\":\"😀\u2028\\b\\t\\n\\f\\r\\u0001\\\"\\\\\"}";
        const string canonical = "{\"economy\":[],\"events\":[{\"actor\":null,\"assistants\":[],\"position\":null,\"secondaryFire\":null,\"site\":null,\"snapshots\":null,\"timeMs\":0,\"type\":\"kill\",\"victim\":null,\"weapon\":{\"id\":null,\"name\":null}}],\"map\":\"😀\u2028\\b\\t\\n\\f\\r\\u0001\\\"\\\\\",\"outcome\":{\"bombDefused\":null,\"bombPlanted\":null,\"endType\":null,\"winningTeam\":null},\"players\":[],\"roundNumber\":1,\"schemaVersion\":1}";
        CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(canonical), RoundReplayContract.Canonicalize(valid));
    }

    [TestMethod]
    public void ValidMutationsStillCompareUnequal()
    {
        var partial = Expected("synthetic-partial-positions"); var changedPartial = JsonNode.Parse(partial)!;
        Assert.IsNull(changedPartial["economy"]![1]!["loadoutValue"]); changedPartial["economy"]![1]!["loadoutValue"] = 0;
        Assert.IsNull(RoundReplayContract.Validate(changedPartial.ToJsonString()));
        Assert.IsFalse(RoundReplayContract.Compare(partial, changedPartial.ToJsonString()));

        var ties = Expected("synthetic-ties-and-missing-time"); var changedTies = JsonNode.Parse(ties)!; var events = changedTies["events"]!.AsArray();
        Assert.IsNull(events[2]!["timeMs"]); var moved = events[2]!.DeepClone(); moved["timeMs"] = 0; events.RemoveAt(2); events.Insert(0, moved);
        Assert.IsNull(RoundReplayContract.Validate(changedTies.ToJsonString()));
        Assert.IsFalse(RoundReplayContract.Compare(ties, changedTies.ToJsonString()));

        var swapped = JsonNode.Parse(ties)!; var kills = swapped["events"]!.AsArray(); var first = kills[0]!.DeepClone(); var second = kills[1]!.DeepClone(); kills[0] = second; kills[1] = first;
        Assert.IsNull(RoundReplayContract.Validate(swapped.ToJsonString()));
        Assert.IsFalse(RoundReplayContract.Compare(ties, swapped.ToJsonString()));
    }

    [TestMethod]
    public void RealCasesPinRawTimesAndCounts()
    {
        using var raw = JsonDocument.Parse(Read("ValorantAppTests/MockJsonResponse/Matches_10_31_2023.json"));
        foreach (var (id, match, round, count) in new[] { ("lotus-r5-clutch", 3, 5, 11), ("sunset-spike-rush", 2, 1, 7) })
        {
            var source = raw.RootElement.GetProperty("data")[match].GetProperty("rounds")[round - 1]; using var result = JsonDocument.Parse(Expected(id)); var events = result.RootElement.GetProperty("events");
            Assert.AreEqual(count, events.GetArrayLength());
            var rawKills = source.GetProperty("player_stats").EnumerateArray().SelectMany(p => p.GetProperty("kill_events").EnumerateArray()).Select(k => k.GetProperty("kill_time_in_round").GetInt32()).Order().ToArray();
            CollectionAssert.AreEqual(rawKills, events.EnumerateArray().Where(e => e.GetProperty("type").GetString() == "kill").Select(e => e.GetProperty("timeMs").GetInt32()).Order().ToArray());
            if (match == 3) { Assert.AreEqual(31446, source.GetProperty("plant_events").GetProperty("plant_time_in_round").GetInt32()); Assert.AreEqual("C", source.GetProperty("plant_events").GetProperty("plant_site").GetString()); Assert.AreEqual(75579, source.GetProperty("defuse_events").GetProperty("defuse_time_in_round").GetInt32()); Assert.AreEqual(31446, events.EnumerateArray().Single(e => e.GetProperty("type").GetString() == "plant").GetProperty("timeMs").GetInt32()); Assert.AreEqual(75579, events.EnumerateArray().Single(e => e.GetProperty("type").GetString() == "defuse").GetProperty("timeMs").GetInt32()); }
        }
    }

    [TestMethod]
    public void ExpectedOutputsContainNoSourceIdentitiesOrUrls()
    {
        foreach (var c in Manifest()["convertCases"]!.AsArray().Where(c => c!["expected"] is not null))
        {
            var input = JsonNode.Parse(Read((string)c!["input"]!["path"]!))!; var output = Read((string)c["expected"]!); Assert.IsFalse(output.Contains("http", StringComparison.OrdinalIgnoreCase));
            var identities = new HashSet<string>(StringComparer.Ordinal);
            void Visit(JsonNode? n)
            {
                if (n is JsonObject o) foreach (var p in o) { if ((p.Key.Contains("puuid", StringComparison.OrdinalIgnoreCase) || p.Key is "name" or "tag" or "display_name" or "player_display_name" or "killer_display_name" or "victim_display_name" or "matchid") && p.Value is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s) && (p.Key != "name" || o.ContainsKey("puuid"))) identities.Add(s); Visit(p.Value); }
                else if (n is JsonArray a) foreach (var item in a) Visit(item);
            }
            Visit(input); Assert.IsTrue(identities.Count > 0); foreach (var value in identities) Assert.IsFalse(output.Contains(value, StringComparison.Ordinal));
        }
    }
}
