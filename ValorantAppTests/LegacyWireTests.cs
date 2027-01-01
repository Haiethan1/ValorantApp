using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace ValorantAppTests
{
    [TestClass]
    public class LegacyWireTests
    {
        [DataTestMethod]
        [DataRow("account.json", "account_v2.json", "account")]
        [DataRow("mmr.json", "mmr_v3.json", "mmr")]
        [DataRow("mmr_history.json", "mmr_history_v2.json", "history")]
        [DataRow("matches_competitive.json", "matches_v4_competitive.json", "matches")]
        [DataRow("matches_deathmatch.json", "matches_v4_deathmatch.json", "matches")]
        public void ConvertedPathsExistInCurrentFixture(string legacyFile, string currentFile, string kind)
        {
            string Load(string name)
            {
                string[] paths =
                {
                    Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse/Recorded", name),
                    Path.Combine(AppContext.BaseDirectory, "MockJsonResponse/Recorded", name),
                    Path.Combine(Directory.GetCurrentDirectory(), "ValorantAppTests/MockJsonResponse/Recorded", name)
                };
                return File.ReadAllText(paths.First(File.Exists));
            }

            var body = Load(legacyFile);
            var converted = kind switch
            {
                "account" => LegacyWire.Account(body),
                "mmr" => LegacyWire.Mmr(body),
                "history" => LegacyWire.History(body),
                "matches" => LegacyWire.Matches(body),
                _ => throw new ArgumentException(kind)
            };
            var extra = KeyPaths(JToken.Parse(converted)).Except(KeyPaths(JToken.Parse(Load(currentFile)))).OrderBy(x => x).ToArray();
            Assert.AreEqual(0, extra.Length, $"{legacyFile}: unexpected paths: {string.Join(", ", extra)}");
        }

        [TestMethod]
        public void ConvertsNullRankAndPadsRoundsUsingPatchedUtcTime()
        {
            var mmr = JObject.Parse(LegacyWire.Mmr("{\"status\":200,\"data\":{\"current_data\":null}}"));
            Assert.AreEqual(JTokenType.Null, mmr["data"]!["current"]!.Type);

            var matches = JObject.Parse(LegacyWire.Matches("{\"status\":200,\"data\":[{\"metadata\":{\"rounds_played\":2,\"game_start_patched\":\"Saturday, November 21, 2026 03:05 AM\"},\"rounds\":[]}]}"));
            var match = matches["data"]![0]!;
            Assert.AreEqual(new DateTime(2026, 11, 21, 3, 5, 0, DateTimeKind.Utc), (DateTime)match["metadata"]!["started_at"]!);
            Assert.AreEqual(2, ((JArray)match["rounds"]!).Count);
            Assert.AreEqual(1, (int?)match["rounds"]![1]!["id"]);
            Assert.AreEqual(0, ((JArray)match["rounds"]![1]!["stats"]!).Count);
        }

        private static HashSet<string> KeyPaths(JToken root)
        {
            var result = new HashSet<string>();
            void Visit(JToken token, string path)
            {
                if (token is JObject obj)
                    foreach (var property in obj.Properties())
                    {
                        var childPath = path + "." + property.Name;
                        result.Add(childPath);
                        Visit(property.Value, childPath);
                    }
                else if (token is JArray array)
                    foreach (var item in array) Visit(item, path + "[]");
            }
            Visit(root, "$");
            return result;
        }
    }
}
