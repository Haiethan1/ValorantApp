using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using ValorantApp;
using ValorantApp.Database.Extensions;
using ValorantApp.HenrikJson;

namespace ValorantAppTests;

// The hand-checked table that tools/round-replay-blood also tests against, checked here against the C# rules.
[TestClass]
public class RoundReplayAnalysisTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));

    [TestMethod]
    public void HandCheckedRoundsMatchTheBotsOpeningDuelAndClutchRules()
    {
        var cases = JArray.Parse(File.ReadAllText(Path.Combine(Root, "tools/round-replay-blood/cases/analysis.json")));
        Assert.AreEqual(5, cases.Count);
        foreach (var c in cases)
        {
            var source = JObject.Parse(File.ReadAllText(Path.Combine(Root, (string)c["input"]!)));
            var match = source["data"]![(int)c["matchIndex"]!]!.ToObject<MatchJson>()!;
            match.Rounds = [match.Rounds![(int)c["round"]! - 1]];

            // Replay refs: blue first, then agent, then puuid, all ordinal.
            var puuids = match.Players!.All_Players!
                .OrderBy(p => string.Equals(p.Team, "blue", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(p => p.Character, StringComparer.Ordinal)
                .ThenBy(p => p.Puuid, StringComparer.Ordinal)
                .Select(p => p.Puuid!).ToList();
            var stats = puuids.Select(id => MatchStatsExtension.CreateFromJson(match, null, id)!).ToList();
            string[] Refs(Func<int, bool> where) => Enumerable.Range(0, puuids.Count).Where(where).Select(i => $"p{i}").ToArray();
            string[] One(JToken value) => value.Type == JTokenType.Null ? [] : [(string)value!];

            var note = (string)c["note"]!;
            CollectionAssert.AreEqual(One(c["opener"]!), Refs(i => stats[i].First_Bloods > 0), note);
            CollectionAssert.AreEqual(One(c["victim"]!), Refs(i => stats[i].First_Deaths > 0), note);
            if (c["clutchers"]!.Type == JTokenType.Null)
                Assert.IsTrue(stats.All(s => s.Clutches == null), note);
            else
                CollectionAssert.AreEqual(c["clutchers"]!.Values<string>().ToArray(), Refs(i => stats[i].Clutches > 0), note);
        }
    }
}
