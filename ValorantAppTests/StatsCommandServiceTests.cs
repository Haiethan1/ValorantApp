using System;
using System.Linq;
using System.Net.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.DiscordBot;
using ValorantApp.Valorant;

namespace ValorantAppTests
{
    [TestClass]
    [DoNotParallelize]
    public class StatsCommandServiceTests
    {
        private const string Puuid = "stats-test-user";
        private const string Other = "stats-test-other";
        private const ulong User = 7162842;
        private const ulong Channel = 7162843;
        private static readonly DateTime InAct = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly string[] Ids = ["stats-a", "stats-b", "stats-c", "stats-mode", "stats-act", "stats-other", "stats-boundary"];

        private static StatsCommandService Create(DateTimeOffset now)
        {
            var api = new ValorantApp.HenrikApi(new HttpClient(), NullLogger<BaseValorantProgram>.Instance);
            return new StatsCommandService(new BaseValorantProgram(new RecordingNotifier(), api, NullLogger<BaseValorantProgram>.Instance), new FixedTimeProvider(now));
        }

        private static void Seed(string id, string puuid, string map, DateTime date, int? rounds, byte blue, byte red, bool? blueWin, string team, short score, double headshots, byte triples, byte quads, byte aces, string mode = "Competitive", bool? won = null)
        {
            var match = new Matches(id, map, mode, mode, 1200, new DateTimeOffset(date).ToUnixTimeSeconds(), date, rounds, blue, red, 0, 0, blueWin, "season");
            var stats = new MatchStats(id, puuid, map, mode, 0, "Jett", 0, 0, triples, quads, aces, 10, 0, 5, 0, 2, 0, headshots, score, 0, 0, 0, 0, 0, 0, 0, 1200, date, false, 0, team, 0, won);
            MatchesExtension.InsertRow(match);
            MatchStatsExtension.InsertRow(stats);
        }

        [TestMethod]
        public void Stats_UsesStoredCompetitiveActMatchesAndLegacyWins()
        {
            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Stats", "NA1", "na", Puuid, User));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(Puuid, Channel));
                ValorantUsersExtension.InsertRow(new ValorantUsers("Other", "NA1", "na", Other, User + 1));
                Seed(Ids[0], Puuid, "Ascent", InAct, 10, 13, 5, true, "blue", 1000, 10, 1, 0, 1);
                Seed(Ids[1], Puuid, "Ascent", InAct, 20, 5, 13, false, "red", 4000, 30, 2, 1, 0);
                Seed(Ids[2], Puuid, "Bind", InAct, 0, 12, 12, false, "blue", 9000, 20, 0, 2, 0);
                Seed(Ids[3], Puuid, "Haven", InAct, 10, 13, 5, true, "blue", 1000, 10, 0, 0, 0, "Swiftplay");
                Seed(Ids[4], Puuid, "Haven", new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc), 10, 13, 5, true, "blue", 1000, 10, 0, 0, 0, won: false);
                Seed(Ids[5], Other, "Haven", InAct, 10, 13, 5, true, "blue", 1000, 10, 0, 0, 0);
                Seed(Ids[6], Puuid, "Haven", new DateTime(2027, 1, 6, 0, 0, 0, DateTimeKind.Utc), 10, 13, 5, true, "blue", 1000, 10, 0, 0, 0);
                var service = Create(new DateTimeOffset(InAct));
                var result = service.GetStats(User, "Caller", Channel, " e26a6 ");
                Assert.IsTrue(result.Success);
                string description = result.Data!.Value.Description;
                StringAssert.Contains(description, "Games: 3 | Wins: 2 | Win rate: 66.67%");
                StringAssert.Contains(description, "Headshots: 20.00% | Combat score: 166.67");
                StringAssert.Contains(description, "Triple kills: 1.00 | Quad kills: 1.00 | Aces: 0.33");
                StringAssert.Contains(description, "20.00 min | Rounds: 10.00");
                StringAssert.Contains(description, "Ascent: 2 | 2 | 100.00%");
                StringAssert.Contains(description, "Bind: 1 | 0 | 0.00%");
                Assert.IsFalse(description.Contains("Haven"));
                StringAssert.Contains(service.GetStats(User, "Caller", Channel, "E26A5").Data!.Value.Description, "Games: 1 | Wins: 0 | Win rate: 0.00%");
                Assert.IsTrue(service.GetStats(User, "Caller", Channel).Success);
                StringAssert.Contains(service.GetStats(User, "Caller", Channel, "bad").ErrorMessage!, "E26A6");
                StringAssert.Contains(service.GetStats(User, "Caller", Channel, "E26A1").ErrorMessage!, "No stored competitive matches");
                StringAssert.Contains(service.GetStats(User, "Caller", Channel + 1).ErrorMessage!, "connected to this channel");
                StringAssert.Contains(service.GetStats(User + 2, "Unlinked", Channel).ErrorMessage!, "Unlinked");
                StringAssert.Contains(Create(new DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero)).GetStats(User, "Caller", Channel).ErrorMessage!, "No act covers today");
            }
            finally
            {
                foreach (string id in Ids) DevToolsExtension.DeleteMatchEverywhere(id);
                foreach (ulong channel in ValorantChannelMappingsExtension.GetRowDiscordId(Puuid).ToList())
                    ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(Puuid, channel));
                ValorantUsersExtension.DeleteRow(Puuid, User);
                ValorantUsersExtension.DeleteRow(Other, User + 1);
            }
        }
    }
}
