using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Moq.Protected;
using ValorantApp;
using ValorantApp.Database.Extensions;
using ValorantApp.HenrikJson;
using ValorantApp.Valorant;

namespace ValorantAppTests
{
    [TestClass]
    public class V4RoundResultTests
    {
        private static async Task<MatchJson> ReadMatch(string body)
        {
            var handler = new Mock<HttpMessageHandler>();
            handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
            using var client = new HttpClient(handler.Object) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
            var result = await new HenrikApi(client, NullLogger<BaseValorantProgram>.Instance).Match("na", "player");
            Assert.IsNotNull(result.Data);
            return result.Data[0];
        }

        [TestMethod]
        public async Task Match_TranslatesV4RoundResults()
        {
            var match = await ReadMatch("""
                {"status":200,"data":[{"metadata":{"match_id":"test"},"rounds":[
                  {"result":"Elimination"}, {"result":"Defuse"}, {"result":"Detonate"},
                  {"result":"Surrendered"}, {"result":""}, {"result":null},
                  {"result":"Unknown"}, {"result":"Unknown","plant":{}},
                  {"result":"","plant":{}}, {"result":null,"plant":{}}
                ]}]}
                """);
            CollectionAssert.AreEqual(new string?[] { "Eliminated", "Bomb defused", "Bomb detonated", "Surrendered",
                "Round timer expired", "Round timer expired", "Round timer expired", "Unknown", "", null },
                Array.ConvertAll(match.Rounds!, round => round.End_Type));
        }

        [TestMethod]
        public async Task Match_TimedOutRoundExcludesLateKillFromClutch()
        {
            var match = await ReadMatch("""
                {"status":200,"data":[{
                  "metadata":{"match_id":"clutch-test","queue":{"name":"Competitive"}},
                  "players":[{"puuid":"player","team_id":"Blue"}],
                  "rounds":[{"id":0,"winning_team":"Blue","result":"","stats":[{"player":{"puuid":"enemy1","team":"Red"}}]}],
                  "kills":[{"round":0,"time_in_round_in_ms":100001,
                    "killer":{"puuid":"enemy1","team":"Red"},"victim":{"puuid":"ally","team":"Blue"},
                    "player_locations":[{"player":{"puuid":"player","team":"Blue"}},
                      {"player":{"puuid":"enemy1","team":"Red"}},{"player":{"puuid":"enemy2","team":"Red"}}]}]
                }]}
                """);
            Assert.AreEqual(0, MatchStatsExtension.CreateFromJson(match, null, "player")!.Clutches);
        }
    }
}
