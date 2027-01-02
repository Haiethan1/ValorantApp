extern alias ReplayCli;

using System.Text;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ValorantApp;
using ValorantApp.Database.Extensions;
using ValorantApp.GenericExtensions;
using ValorantApp.HenrikJson;
using Cli = ReplayCli::RoundReplayCli.Program;

namespace ValorantAppTests;
[TestClass]
public class RoundReplayCliTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));
    private static string PathOf(string path) => Path.Combine(Root, path);
    private static (int code, byte[] output) Run(params string[] args)
    {
        using var output = new MemoryStream();
        using var error = new StringWriter();
        int code = Cli.Run(args, output, error);
        return (code, output.ToArray());
    }

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);
    [TestMethod]
    public void BatchMatchesConversionsAndReportsPasses()
    {
        var fixture = PathOf("contracts/round-replay/v1/synthetic-partial-positions.input.json");
        string list = Path.GetTempFileName();
        try
        {
            File.WriteAllText(list, fixture + "\n");
            using var output = new MemoryStream();
            using var error = new StringWriter();
            Assert.AreEqual(0, Cli.Run(["batch", "3", list], output, error));
            Assert.AreEqual(Text(Run("convert", fixture, "0", "1").output) + "\n", Text(output.ToArray()));
            Assert.AreEqual(3, error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Count(line => line.StartsWith("pass_ns ")));
            Assert.AreEqual(2, Run("batch", "0", list).code);
            Assert.AreEqual(2, Run("batch", "bad", list).code);
            File.WriteAllText(list, PathOf("contracts/round-replay/v1/invalid-json.input.json") + "\n");
            Assert.AreEqual(1, Run("batch", "1", list).code);
        }
        finally { File.Delete(list); }
    }

    [TestMethod]
    public void ManifestCasesAreCanonicalAndRepeatable()
    {
        var manifest = JsonNode.Parse(File.ReadAllText(PathOf("contracts/round-replay/v1/manifest.json")))!;
        var cases = manifest["convertCases"]!.AsArray();
        foreach (var item in cases)
        {
            var c = item!;
            var i = c["input"]!;
            var args = new[]
            {
                "convert",
                PathOf((string)i["path"]!),
                i["matchIndex"]!.ToString(),
                i["round"]!.ToString()
            };
            var result = Run(args);
            var repeat = Run(args);
            Assert.AreEqual(result.code, repeat.code);
            CollectionAssert.AreEqual(result.output, repeat.output);
            if (c["error"] != null)
            {
                Assert.AreEqual(1, result.code);
                Assert.AreEqual("{\"error\":\"" + (string)c["error"]! + "\"}", Text(result.output));
            }
            else
            {
                Assert.AreEqual(0, result.code);
                var path = PathOf((string)c["expected"]!);
                CollectionAssert.AreEqual(RoundReplayContract.Canonicalize(File.ReadAllText(path)), result.output);
                Assert.AreEqual(0, Run("validate", path).code);
                Assert.AreEqual(0, Run("compare", path, path).code);
            }
        }

        foreach (var item in manifest["readCases"]!.AsArray())
        {
            var c = item!;
            var result = Run("validate", PathOf((string)c["replay"]!));
            Assert.AreEqual(1, result.code);
            Assert.AreEqual("{\"error\":\"" + (string)c["error"]! + "\"}", Text(result.output));
        }

        foreach (var item in manifest["rejectCases"]!.AsArray())
        {
            var c = item!;
            var original = cases.Single(x => (string?)x!["id"] == (string?)c["convertCase"])!;
            Assert.AreEqual(1, Run("compare", PathOf((string)original["expected"]!), PathOf((string)c["actual"]!)).code);
        }
    }

    [TestMethod]
    public void AnalysisUsesRoundRulesAndSourceOrder()
    {
        var cases = JsonNode.Parse(File.ReadAllText(PathOf("RoundReplayCli/analysis-cases.json")))!.AsArray();
        foreach (var item in cases)
        {
            var c = item!;
            var result = Run("analyze", PathOf((string)c["input"]!), c["matchIndex"]!.ToString(), c["round"]!.ToString());
            Assert.AreEqual(0, result.code);
            Assert.AreEqual((string)c["expected"]!, Text(result.output));
        }
    }

    [TestMethod]
    public void InputAndArgumentErrorsAreReportedConsistently()
    {
        string path = Path.GetTempFileName();
        const string valid = "{\"data\":[{\"players\":{\"all_players\":[{\"puuid\":\"a\",\"team\":\"Blue\"}]},\"rounds\":[{\"player_stats\":[{\"player_puuid\":\"a\"}]}]}]}";
        try
        {
            File.WriteAllText(path, valid, new UTF8Encoding(true));
            Assert.AreEqual(0, Run("convert", path, "0", "1").code);
            void Check(string input, string expected)
            {
                File.WriteAllText(path, input);
                var result = Run("convert", path, "0", "1");
                Assert.AreEqual(1, result.code);
                Assert.AreEqual("{\"error\":\"" + expected + "\"}", Text(result.output));
            }

            Check(valid.Replace("Blue", "\\uD800"), "invalid_input");
            Check(valid.Replace("{\"player_puuid\":\"a\"}", "{\"player_puuid\":\"a\",\"kill_events\":[{\"player_locations_on_kill\":[{\"player_puuid\":\"a\",\"view_radians\":1e308}]}]}"), "invalid_input");
            Check(valid.Replace("{\"player_puuid\":\"a\"}", "{\"player_puuid\":\"a\",\"kill_events\":[{\"kill_time_in_round\":9223372036854775808}]}"), "invalid_input");
            Check("{\"data\":[null]}", "invalid_input");
            Check(valid.Replace("{\"puuid\":\"a\",\"team\":\"Blue\"}", "null"), "invalid_input");
            Check("not json", "invalid_json");
            foreach (var args in new[]
            {
                new[] { "convert", path, "abc", "1" },
                new[] { "convert", path, "0", "abc" },
                new[] { "convert", path + ".missing", "0", "1" },
                new[] { "bad" }
            })
            {
                using var output = new MemoryStream();
                using var stderr = new StringWriter();
                Assert.AreEqual(2, Cli.Run(args, output, stderr));
                Assert.AreEqual(0, output.Length);
                Assert.IsTrue(stderr.ToString().Length > 0);
            }

            string huge = "99999999999999999999999999999999999999999";
            File.WriteAllText(path, valid);
            var matchOverflow = Run("convert", path, huge, "1");
            Assert.AreEqual(1, matchOverflow.code);
            Assert.AreEqual("{\"error\":\"invalid_input\"}", Text(matchOverflow.output));
            var roundOverflow = Run("convert", path, "0", huge);
            Assert.AreEqual(1, roundOverflow.code);
            Assert.AreEqual("{\"error\":\"round_not_found\"}", Text(roundOverflow.output));
            File.WriteAllText(path, "not json");
            Assert.AreEqual("{\"error\":\"invalid_json\"}", Text(Run("convert", path, huge, huge).output));
            File.WriteAllText(path, valid.Replace("Blue", "other"));
            Assert.AreEqual("{\"error\":\"invalid_input\"}", Text(Run("convert", path, "0", huge).output));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void PerRoundAnalysisMatchesBotStats()
    {
        int comparedMatches = 0;
        foreach (var path in Directory.GetFiles(PathOf("ValorantAppTests/MockJsonResponse"), "*.json", SearchOption.AllDirectories).Where(p =>
        {
            var name = Path.GetFileName(p);
            return (name.StartsWith("Matches_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Deathmatch_", StringComparison.OrdinalIgnoreCase)) && !name.Contains("_v4_", StringComparison.OrdinalIgnoreCase) && name != "matches_unavailable.json";
        }))
        {
            var parsed = File.ReadAllText(path).TryParse<JsonObjectHenrik<List<MatchJson>>>(out var error);
            Assert.IsNotNull(parsed?.Data, error);
            for (int index = 0; index < parsed.Data.Count; index++)
            {
                var match = parsed.Data[index];
                var players = match.Players!.All_Players!
                    .OrderBy(p => p.Team, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(p => p.Character == null ? 1 : 0)
                    .ThenBy(p => p.Character, StringComparer.Ordinal)
                    .ThenBy(p => p.Puuid, StringComparer.Ordinal).ToArray();
                if (players.Any(p => !string.Equals(p.Team, "Red", StringComparison.OrdinalIgnoreCase) && !string.Equals(p.Team, "Blue", StringComparison.OrdinalIgnoreCase)))
                {
                    for (int round = 1; round <= (match.Rounds?.Length ?? 0); round++)
                    {
                        var result = Run("analyze", path, index.ToString(), round.ToString());
                        Assert.AreEqual(1, result.code);
                        Assert.AreEqual("{\"error\":\"invalid_input\"}", Text(result.output));
                    }

                    continue;
                }

                comparedMatches++;
                var analyses = new List<JsonNode>();
                for (int round = 1; round <= (match.Rounds?.Length ?? 0); round++)
                {
                    var result = Run("analyze", path, index.ToString(), round.ToString());
                    Assert.AreEqual(0, result.code, Text(result.output));
                    analyses.Add(JsonNode.Parse(result.output)!);
                }

                for (int i = 0; i < players.Length; i++)
                {
                    var stats = MatchStatsExtension.CreateFromJson(match, null, players[i].Puuid!)!;
                    string reference = "p" + i;
                    var duels = analyses.Where(a => a["openingDuel"] != null).ToArray();
                    int? bloods = duels.Length == 0 ? null : duels.Count(a => (string?)a["openingDuel"]!["actor"] == reference);
                    int? deaths = duels.Length == 0 ? null : duels.Count(a => (string?)a["openingDuel"]!["victim"] == reference);
                    var clutches = analyses.Where(a => a["clutches"] != null).ToArray();
                    int? count = clutches.Length == 0 ? null : clutches.Count(a => a["clutches"]!.AsArray().Any(x => (string?)x == reference));
                    Assert.AreEqual((int?)stats.First_Bloods, bloods);
                    Assert.AreEqual((int?)stats.First_Deaths, deaths);
                    Assert.AreEqual(stats.Clutches, count);
                }
            }
        }

        Assert.IsTrue(comparedMatches > 0);
    }
}
