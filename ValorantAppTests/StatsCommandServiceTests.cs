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
        public void PlayedWith_CountsSharedTeamGamesAndReportsErrors()
        {
            var caller = (Id: User + 200, Name: "Caller");
            var target = (Id: User + 201, Name: "Target");
            string[] puuids = ["playedwith-caller", "playedwith-target"];
            string[] ids = ["pw-win", "pw-loss", "pw-draw", "pw-opposite", "pw-single", "pw-old", "pw-mode", "pw-empty", "pw-deathmatch", "pw-teamdeathmatch"];
            DateTime now = new(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    ValorantUsersExtension.InsertRow(new ValorantUsers($"Played{i}", "TAG", "na", puuids[i], i == 0 ? caller.Id : target.Id));
                    ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuids[i], Channel));
                }
                for (int game = 0; game < ids.Length; game++)
                {
                    DateTime date = game == 5 ? now.AddMonths(-2).AddDays(-1) : now.AddDays(-1);
                    string mode = game == 6 ? "Swiftplay" : game == 8 ? "Deathmatch" : game == 9 ? "Team Deathmatch" : "Competitive";
                    MatchesExtension.InsertRow(new Matches(ids[game], "Ascent", mode, mode, 1200, new DateTimeOffset(date).ToUnixTimeSeconds(), date, 24, 0, 0, 0, 0, false, "season"));
                    for (int i = 0; i < (game == 4 ? 1 : 2); i++)
                    {
                        string team = game == 7 ? "" : game == 3 && i == 1 ? "red" : i == 0 ? "Blue" : "blue";
                        bool? won = (game == 0 || game == 6 || game == 9) && i == 1 ? true : game == 1 && i == 1 ? false : null;
                        MatchStatsExtension.InsertRow(new MatchStats(ids[game], puuids[i], "Ascent", mode, 0, "Jett", 0, 0, 0, 0, 0, 10, 0, 5, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1200, date, false, 0, team, 0, won));
                    }
                }
                var service = Create(new DateTimeOffset(now));
                var result = service.GetPlayedWith(caller, target, Channel);
                Assert.IsTrue(result.Success);
                string description = result.Data!.Value.Description;
                StringAssert.Contains(description, "Games: 5 | Wins: 3 | Losses: 1 | Draws/unknown: 1");
                DevToolsExtension.DeleteMatchEverywhere(ids[9]);
                StringAssert.Contains(service.GetPlayedWith(caller, target, Channel).Data!.Value.Description, "Games: 4 | Wins: 2 | Losses: 1 | Draws/unknown: 1");
                StringAssert.Contains(description, "games on the same team in the last two months (all modes except Deathmatch)");
                DevToolsExtension.DeleteMatchEverywhere(ids[2]);
                Assert.IsFalse(service.GetPlayedWith(caller, target, Channel).Data!.Value.Description.Contains("Draws/unknown"));
                StringAssert.Contains(service.GetPlayedWith(caller, caller, Channel).ErrorMessage!, "yourself");
                StringAssert.Contains(service.GetPlayedWith((User + 999, "Unlinked caller"), target, Channel).ErrorMessage!, "Unlinked caller");
                StringAssert.Contains(service.GetPlayedWith(caller, (User + 999, "Unlinked target"), Channel).ErrorMessage!, "Unlinked target");
                StringAssert.Contains(service.GetPlayedWith(caller, target, Channel + 1).ErrorMessage!, "Caller");
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(puuids[1], Channel));
                StringAssert.Contains(Create(new DateTimeOffset(now)).GetPlayedWith(caller, target, Channel).ErrorMessage!, "Target");
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuids[1], Channel));
                StringAssert.Contains(Create(new DateTimeOffset(now.AddYears(1))).GetPlayedWith(caller, target, Channel).ErrorMessage!, "No shared games");
            }
            finally
            {
                foreach (string id in ids) DevToolsExtension.DeleteMatchEverywhere(id);
                for (int i = 0; i < 2; i++)
                {
                    foreach (ulong channel in ValorantChannelMappingsExtension.GetRowDiscordId(puuids[i]).ToList())
                        ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(puuids[i], channel));
                    ValorantUsersExtension.DeleteRow(puuids[i], i == 0 ? caller.Id : target.Id);
                }
            }
        }

        [TestMethod]
        public void Stack_CountsOnlySharedCompetitiveTeamGamesAndReportsErrors()
        {
            var players = Enumerable.Range(0, 5).Select(i => (Id: User + (ulong)i + 100, Name: $"Discord{i}")).ToArray();
            string[] puuids = Enumerable.Range(0, 5).Select(i => $"stack-test-{i}").ToArray();
            string[] ids = ["stack-win", "stack-loss", "stack-split", "stack-four", "stack-mode", "stack-old", "stack-null", "stack-draw"];
            DateTime now = new(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
            try
            {
                for (int i = 0; i < 5; i++)
                {
                    ValorantUsersExtension.InsertRow(new ValorantUsers($"Riot{i}", "TAG", "na", puuids[i], players[i].Id));
                    ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuids[i], Channel));
                }
                for (int game = 0; game < ids.Length; game++)
                {
                    DateTime date = game == 5 ? now.AddMonths(-2).AddDays(-1) : now.AddDays(-1);
                    string mode = game == 4 ? "Swiftplay" : "Competitive";
                    byte blue = game == 0 ? (byte)13 : (byte)0, red = game == 0 ? (byte)5 : (byte)0;
                    MatchesExtension.InsertRow(new Matches(ids[game], "Ascent", mode, mode, 1200, new DateTimeOffset(date).ToUnixTimeSeconds(), date, 24, blue, red, 0, 0, game == 0, "season"));
                    for (int i = 0; i < (game == 3 ? 4 : 5); i++)
                    {
                        string team = game == 6 && i == 4 ? "" : game == 2 && i == 4 ? "red" : i % 2 == 0 ? "Blue" : "blue";
                        bool? won = i == 4 && game == 1 ? false : null;
                        MatchStatsExtension.InsertRow(new MatchStats(ids[game], puuids[i], "Ascent", mode, 0, "Jett", 0, 0, 0, 0, 0, 10, 0, 5, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1200, date, false, 0, team, 0, won));
                    }
                }
                var service = Create(new DateTimeOffset(now));
                var result = service.GetStack(players, Channel);
                Assert.IsTrue(result.Success);
                StringAssert.Contains(result.Data!.Value.Description, "Games: 3 | Wins: 1 | Win rate: 33.33%");
                foreach (int i in Enumerable.Range(0, 5)) StringAssert.Contains(result.Data.Value.Description, $"Riot{i}#TAG");
                var duplicate = players.ToArray();
                duplicate[4] = duplicate[0];
                StringAssert.Contains(service.GetStack(duplicate, Channel).ErrorMessage!, "twice");
                var missing = players.ToArray();
                missing[4] = (User + 999, "Missing");
                StringAssert.Contains(service.GetStack(missing, Channel).ErrorMessage!, "Missing");
                StringAssert.Contains(service.GetStack(players, Channel + 1).ErrorMessage!, "Discord0");
                StringAssert.Contains(service.GetStack(players, Channel + 1).ErrorMessage!, "connected to this channel");
                StringAssert.Contains(Create(new DateTimeOffset(now.AddYears(1))).GetStack(players, Channel).ErrorMessage!, "No shared competitive games");
            }
            finally
            {
                foreach (string id in ids) DevToolsExtension.DeleteMatchEverywhere(id);
                for (int i = 0; i < 5; i++)
                {
                    foreach (ulong channel in ValorantChannelMappingsExtension.GetRowDiscordId(puuids[i]).ToList())
                        ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(puuids[i], channel));
                    ValorantUsersExtension.DeleteRow(puuids[i], players[i].Id);
                }
            }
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
        [TestMethod]
        public void Stats_FirstKillsIgnoreUnknownMatches()
        {
            string[] ids = ["first-stats-null", "first-stats-two", "first-stats-four"];
            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Stats", "NA1", "na", Puuid, User));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(Puuid, Channel));
                foreach (string id in ids)
                    Seed(id, Puuid, "Bind", InAct, 20, 13, 5, true, "blue", 1000, 10, 0, 0, 0);
                var service = Create(new DateTimeOffset(InAct));
                StringAssert.Contains(service.GetStats(User, "Caller", Channel).Data!.Value.Description, "First bloods: N/A | First deaths: N/A per game");
                using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(DbSettings.Sqlite))
                {
                    connection.Open();
                    using var command = new Microsoft.Data.Sqlite.SqliteCommand("UPDATE MatchStats SET first_bloods=CASE match_id WHEN 'first-stats-two' THEN 2 ELSE 4 END, first_deaths=CASE match_id WHEN 'first-stats-two' THEN 1 ELSE 3 END WHERE match_id IN ('first-stats-two','first-stats-four')", connection);
                    command.ExecuteNonQuery();
                }
                StringAssert.Contains(service.GetStats(User, "Caller", Channel).Data!.Value.Description, "First bloods: 3.00 | First deaths: 2.00 per game");
            }
            finally
            {
                foreach (string id in ids) DevToolsExtension.DeleteMatchEverywhere(id);
                foreach (ulong channel in ValorantChannelMappingsExtension.GetRowDiscordId(Puuid).ToList())
                    ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(Puuid, channel));
                ValorantUsersExtension.DeleteRow(Puuid, User);
            }
        }
        [TestMethod]
        public void Stats_ClutchesIgnoreUnknownMatches()
        {
            string[] ids = ["clutch-stats-null", "clutch-stats-two", "clutch-stats-four"];
            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Stats", "NA1", "na", Puuid, User));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(Puuid, Channel));
                foreach (string id in ids) Seed(id, Puuid, "Bind", InAct, 20, 13, 5, true, "blue", 1000, 10, 0, 0, 0);
                var service = Create(new DateTimeOffset(InAct));
                StringAssert.Contains(service.GetStats(User, "Caller", Channel).Data!.Value.Description, "Clutches: N/A per game");
                using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(DbSettings.Sqlite))
                {
                    connection.Open();
                    using var command = new Microsoft.Data.Sqlite.SqliteCommand("UPDATE MatchStats SET clutches=CASE match_id WHEN 'clutch-stats-two' THEN 2 ELSE 4 END WHERE match_id IN ('clutch-stats-two','clutch-stats-four')", connection);
                    command.ExecuteNonQuery();
                }
                StringAssert.Contains(service.GetStats(User, "Caller", Channel).Data!.Value.Description, "Clutches: 3.00 per game");
            }
            finally
            {
                foreach (string id in ids) DevToolsExtension.DeleteMatchEverywhere(id);
                foreach (ulong channel in ValorantChannelMappingsExtension.GetRowDiscordId(Puuid).ToList())
                    ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(Puuid, channel));
                ValorantUsersExtension.DeleteRow(Puuid, User);
            }
        }
    }
}
