using System;
using System.Linq;
using System.Net.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Moq;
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
        public void GetDuos_ExpiredAccountDoesNotLogError()
        {
            const string expired = "duos-expired-74";
            const ulong owner = 740095;
            ValorantUsersExtension.InsertRow(new ValorantUsers("Expired", "NA1", "na", expired, owner, is_active: false, expires_at: DateTime.UtcNow.AddDays(-1)));
            try
            {
                var logger = new Mock<ILogger<BaseValorantProgram>>();
                var api = new ValorantApp.HenrikApi(new HttpClient(), logger.Object);
                using var program = new BaseValorantProgram(new RecordingNotifier(), api, logger.Object);
                var service = new StatsCommandService(program, new FixedTimeProvider(DateTimeOffset.UtcNow));
                service.GetDuos(Channel);
                logger.Verify(l => l.Log(LogLevel.Error, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(), (Func<It.IsAnyType, Exception?, string>)It.IsAny<object>()), Times.Never);
            }
            finally { ValorantUsersExtension.DeleteRow(expired, owner); }
        }

        [TestMethod]
        public void Stats_PrefersPermanentEvenWhenTemporaryWasInsertedFirst()
        {
            const string temp = "stats-temp-74", permanent = "stats-permanent-74";
            const ulong discord = 740040, tempChannel = 740041, permanentChannel = 740042;
            ValorantUsersExtension.InsertRow(new ValorantUsers("Temp", "NA1", "na", temp, discord, expires_at: DateTime.UtcNow.AddDays(1)));
            ValorantUsersExtension.InsertRow(new ValorantUsers("Permanent", "NA1", "na", permanent, discord));
            ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(temp, tempChannel));
            ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(permanent, permanentChannel));
            try
            {
                var service = Create(DateTimeOffset.UtcNow);
                StringAssert.Contains(service.GetStats(discord, "User", tempChannel).ErrorMessage!, "connected to this channel");
                Assert.IsFalse(service.GetStats(discord, "User", permanentChannel).ErrorMessage!.Contains("connected to this channel"));
            }
            finally
            {
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(temp, tempChannel));
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(permanent, permanentChannel));
                ValorantUsersExtension.DeleteRow(temp, discord);
                ValorantUsersExtension.DeleteRow(permanent, discord);
            }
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
        public void Party_NoStoredPartyDataExplainsCoverage()
        {
            string previous = DbSettings.Sqlite;
            string isolated = $"Data Source=party-empty-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection(isolated);
            connection.Open();
            try
            {
                DbSettings.Sqlite = isolated;
                Assert.IsTrue(ITable.CreateTables(isolated));
                var players = new[] { (Id: User + 900, Name: "First"), (Id: User + 901, Name: "Second") };
                for (int i = 0; i < players.Length; i++)
                {
                    string puuid = $"empty-party-{i}";
                    ValorantUsersExtension.InsertRow(new ValorantUsers($"Empty{i}", "TAG", "na", puuid, players[i].Id));
                    ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuid, Channel));
                }
                var result = Create(new DateTimeOffset(InAct)).GetParty(players, Channel);
                Assert.IsFalse(result.Success);
                StringAssert.Contains(result.ErrorMessage!, "No shared competitive games");
                StringAssert.Contains(result.ErrorMessage!, "No stored competitive matches have party data yet");
            }
            finally { DbSettings.Sqlite = previous; }
        }

        [TestMethod]
        public void Party_CountsOnlyExactRecordedPartiesAndReportsCoverage()
        {
            var players = Enumerable.Range(0, 3).Select(i => (Id: User + 800 + (ulong)i, Name: $"Party{i}")).ToArray();
            string[] puuids = Enumerable.Range(0, 3).Select(i => $"party-test-{i}").ToArray();
            string[] ids = Enumerable.Range(0, 9).Select(i => $"party-game-{i}").ToArray();
            DateTime now = new(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
            try
            {
                for (int i = 0; i < 3; i++)
                {
                    ValorantUsersExtension.InsertRow(new ValorantUsers($"Party{i}", "TAG", "na", puuids[i], players[i].Id));
                    ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuids[i], Channel));
                }
                for (int game = 0; game < ids.Length; game++)
                {
                    var match = MatchCreateFromJsonTests.LoadMatch("Recorded/matches_competitive.json");
                    var all = match.Players!.All_Players!;
                    match.Metadata!.MatchId = ids[game];
                    DateTime date = game == 5 ? now.AddMonths(-4) : game == 7 ? now.AddMonths(-3) : game == 6 ? now.AddDays(-10) : now.AddDays(-1);
                    match.Metadata.Game_Start = (int)new DateTimeOffset(date).ToUnixTimeSeconds();
                    match.Metadata.Game_Start_Patched = date.ToString("O");
                    match.Teams!.Blue!.Has_Won = game != 8;
                    match.Teams.Red!.Has_Won = game == 8;
                    for (int i = 0; i < all.Length; i++) all[i].Party_Id = $"individual-{i}";
                    for (int i = 0; i < 3; i++) { all[i].Puuid = puuids[i]; all[i].Team = "Blue"; }
                    // Duo, trio, larger party, same team but different parties, missing data,
                    // a blank unrelated ID, a missing requested player's row, an old game, and a duo loss.
                    all[0].Party_Id = all[1].Party_Id = "together";
                    if (game is 1 or 2) all[2].Party_Id = "together";
                    if (game == 2) all[3].Party_Id = "together";
                    if (game == 3) all[1].Party_Id = "separate";
                    if (game == 4) all[0].Party_Id = null;
                    if (game == 5) all[9].Party_Id = " ";
                    if (game == 6) all[1].Party_Id = null;
                    MatchesExtension.InsertRow(MatchesExtension.CreateFromJson(match)!);
                    for (int i = 0; i < 3; i++)
                        MatchStatsExtension.InsertRow(MatchStatsExtension.CreateFromJson(match, null, puuids[i])!);
                    if (game == 5)
                    {
                        var unknown = MatchStatsExtension.GetRow(ids[game], puuids[0])!;
                        Assert.IsNotNull(unknown.Party_Id);
                        Assert.IsNull(unknown.Party_Size);
                    }
                }
                var service = Create(new DateTimeOffset(now));
                var duo = service.GetParty(players.Take(2).ToArray(), Channel);
                var trio = service.GetParty(players, Channel);
                Assert.IsTrue(duo.Success);
                Assert.IsTrue(trio.Success);
                StringAssert.Contains(duo.Data!.Value.Description, "Games: 2 | Wins: 1 | Win rate: 50.00%");
                StringAssert.Contains(trio.Data!.Value.Description, "Games: 1 | Wins:");
                StringAssert.Contains(trio.Data.Value.Description, "Games: 1 | Wins: 1 | Win rate: 100.00%");
                StringAssert.Contains(duo.Data.Value.Description, "Games counted since 2026-09-20 UTC.");
                StringAssert.Contains(service.GetParty(new[] { players[0], players[2] }, Channel).ErrorMessage!, "No shared competitive games");
                StringAssert.Contains(service.GetParty(new[] { players[0], players[2] }, Channel).ErrorMessage!, "2026-09-20 UTC");
                DevToolsExtension.DeleteMatchEverywhere(ids[7]);
                StringAssert.Contains(service.GetParty(players.Take(2).ToArray(), Channel).Data!.Value.Description, "Games counted since 2026-11-19 UTC.");
                StringAssert.Contains(service.GetParty(new[] { players[0], players[2] }, Channel).ErrorMessage!, "2026-11-19 UTC");
                StringAssert.Contains(service.GetParty(new[] { players[0], players[0] }, Channel).ErrorMessage!, "twice");
                StringAssert.Contains(service.GetParty(players, Channel + 1).ErrorMessage!, "connected to this channel");
            }
            finally
            {
                foreach (string id in ids) DevToolsExtension.DeleteMatchEverywhere(id);
                for (int i = 0; i < 3; i++)
                {
                    ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(puuids[i], Channel));
                    ValorantUsersExtension.DeleteRow(puuids[i], players[i].Id);
                }
            }
        }

        [TestMethod]
        public void Duos_UsesTeamGamesApartRatesAndChannelMembership()
        {
            string[] puuids = Enumerable.Range(0, 4).Select(i => $"duos-rates-{i}").ToArray();
            ulong[] ids = Enumerable.Range(0, 4).Select(i => User + 500 + (ulong)i).ToArray();
            string[] games = Enumerable.Range(0, 12).Select(i => $"duos-rates-game-{i}").ToArray();
            DateTime now = new(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
            try
            {
                for (int i = 0; i < puuids.Length; i++)
                {
                    ValorantUsersExtension.InsertRow(new ValorantUsers($"Duo{i}", "TAG", "na", puuids[i], ids[i]));
                    ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuids[i], i == 3 ? Channel + 20 : Channel + 19));
                }
                for (int game = 0; game < games.Length; game++)
                {
                    DateTime date = now.AddDays(-1);
                    bool blueWon = game < 3 || game == 5;
                    MatchesExtension.InsertRow(new Matches(games[game], "Ascent", "Competitive", "Competitive", 1200, new DateTimeOffset(date).ToUnixTimeSeconds(), date, 24, blueWon ? (byte)13 : (byte)5, blueWon ? (byte)5 : (byte)13, 0, 0, blueWon, "season"));
                    for (int i = 0; i < puuids.Length; i++)
                    {
                        bool participates = game < 5 ? i != 2 : game == 5 ? i < 2 : game < 10 ? i == 0 || i == 2 : i == 1;
                        if (!participates) continue;
                        string team = game == 5 && i == 1 ? "red" : i == 1 ? "blue" : "Blue";
                        MatchStatsExtension.InsertRow(new MatchStats(games[game], puuids[i], "Ascent", "Competitive", 0, "Jett", 0, 0, 0, 0, 0, 10, 0, 5, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1200, date, false, 0, team, 0, null));
                    }
                }
                var service = Create(new DateTimeOffset(now));
                var result = service.GetDuos(Channel + 19);
                Assert.IsTrue(result.Success);
                string description = result.Data!.Value.Description;
                StringAssert.Contains(description, "Duo0#TAG & Duo1#TAG");
                StringAssert.Contains(description, "Together: 5 games | 60.00% wins");
                StringAssert.Contains(description, "Apart: Duo0#TAG 20.00% | Duo1#TAG 0.00%");
                StringAssert.Contains(description, "1 other pair has too few games together (under 5).");
                Assert.IsFalse(description.Contains("Duo3#TAG"));
                StringAssert.Contains(service.GetDuos(Channel + 20).ErrorMessage!, "two tracked players");
                StringAssert.Contains(Create(new DateTimeOffset(now.AddYears(1))).GetDuos(Channel + 19).ErrorMessage!, "needs 5 games together");
            }
            finally
            {
                foreach (string game in games) DevToolsExtension.DeleteMatchEverywhere(game);
                for (int i = 0; i < puuids.Length; i++)
                {
                    foreach (ulong channel in ValorantChannelMappingsExtension.GetRowDiscordId(puuids[i]).ToList())
                        ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(puuids[i], channel));
                    ValorantUsersExtension.DeleteRow(puuids[i], ids[i]);
                }
            }
        }

        [TestMethod]
        public void Duos_OrdersNumericDifferencesDescending()
        {
            string[] puuids = Enumerable.Range(0, 4).Select(i => $"duos-difference-{i}").ToArray();
            ulong[] ids = Enumerable.Range(0, 4).Select(i => User + 700 + (ulong)i).ToArray();
            string[] games = Enumerable.Range(0, 15).Select(i => $"duos-difference-game-{i}").ToArray();
            DateTime now = new(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
            try
            {
                for (int i = 0; i < puuids.Length; i++)
                {
                    ValorantUsersExtension.InsertRow(new ValorantUsers($"Difference{i}", "TAG", "na", puuids[i], ids[i]));
                    ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuids[i], Channel + 22));
                }
                for (int game = 0; game < games.Length; game++)
                {
                    DateTime date = now.AddDays(-1);
                    bool blueWon = game < 5 || game == 6 || game == 7 || (game >= 8 && game < 11);
                    MatchesExtension.InsertRow(new Matches(games[game], "Ascent", "Competitive", "Competitive", 1200, new DateTimeOffset(date).ToUnixTimeSeconds(), date, 24, blueWon ? (byte)13 : (byte)5, blueWon ? (byte)5 : (byte)13, 0, 0, blueWon, "season"));
                    for (int i = 0; i < puuids.Length; i++)
                    {
                        bool participates = game < 6 ? i < 2 : game < 8 ? i == game - 6 : game < 13 ? i >= 2 : i == game - 11;
                        if (!participates) continue;
                        MatchStatsExtension.InsertRow(new MatchStats(games[game], puuids[i], "Ascent", "Competitive", 0, "Jett", 0, 0, 0, 0, 0, 10, 0, 5, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1200, date, false, 0, "blue", 0, null));
                    }
                }
                var result = Create(new DateTimeOffset(now)).GetDuos(Channel + 22);
                Assert.IsTrue(result.Success);
                string description = result.Data!.Value.Description;
                string higher = "Difference2#TAG & Difference3#TAG";
                string lower = "Difference0#TAG & Difference1#TAG";
                StringAssert.Contains(description, $"{higher}**\nTogether: 5 games | 60.00% wins\nApart: Difference2#TAG 0.00% | Difference3#TAG 0.00%");
                StringAssert.Contains(description, $"{lower}**\nTogether: 6 games | 83.33% wins\nApart: Difference0#TAG 100.00% | Difference1#TAG 100.00%");
                Assert.IsTrue(description.IndexOf(higher, StringComparison.Ordinal) < description.IndexOf(lower, StringComparison.Ordinal));
            }
            finally
            {
                foreach (string game in games) DevToolsExtension.DeleteMatchEverywhere(game);
                for (int i = 0; i < puuids.Length; i++)
                {
                    foreach (ulong channel in ValorantChannelMappingsExtension.GetRowDiscordId(puuids[i]).ToList())
                        ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(puuids[i], channel));
                    ValorantUsersExtension.DeleteRow(puuids[i], ids[i]);
                }
            }
        }

        [TestMethod]
        public void Duos_OrdersPairsAndLimitsResultsWithNoApartGames()
        {
            string[] puuids = Enumerable.Range(0, 6).Select(i => $"duos-order-{i}").ToArray();
            ulong[] ids = Enumerable.Range(0, 6).Select(i => User + 600 + (ulong)i).ToArray();
            string[] games = Enumerable.Range(0, 6).Select(i => $"duos-order-game-{i}").ToArray();
            DateTime now = new(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
            try
            {
                for (int i = 0; i < puuids.Length; i++)
                {
                    ValorantUsersExtension.InsertRow(new ValorantUsers($"Order{i}", "TAG", "na", puuids[i], ids[i]));
                    ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuids[i], Channel + 21));
                }
                for (int game = 0; game < games.Length; game++)
                {
                    DateTime date = now.AddDays(-1);
                    MatchesExtension.InsertRow(new Matches(games[game], "Ascent", "Competitive", "Competitive", 1200, new DateTimeOffset(date).ToUnixTimeSeconds(), date, 24, 13, 5, 0, 0, true, "season"));
                    for (int i = 0; i < puuids.Length; i++)
                    {
                        if (game == 5 && i != 0) continue;
                        MatchStatsExtension.InsertRow(new MatchStats(games[game], puuids[i], "Ascent", "Competitive", 0, "Jett", 0, 0, 0, 0, 0, 10, 0, 5, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1200, date, false, 0, "blue", 0, null));
                    }
                }
                string description = Create(new DateTimeOffset(now)).GetDuos(Channel + 21).Data!.Value.Description;
                Assert.AreEqual(10, description.Split("**\nTogether:").Length - 1);
                Assert.IsTrue(description.IndexOf("Order0#TAG & Order1#TAG", StringComparison.Ordinal) < description.IndexOf("Order1#TAG & Order2#TAG", StringComparison.Ordinal));
                StringAssert.Contains(description, "Order0#TAG 100.00% | Order1#TAG N/A");
                Assert.IsFalse(description.Contains("Order3#TAG & Order5#TAG"));
            }
            finally
            {
                foreach (string game in games) DevToolsExtension.DeleteMatchEverywhere(game);
                for (int i = 0; i < puuids.Length; i++)
                {
                    foreach (ulong channel in ValorantChannelMappingsExtension.GetRowDiscordId(puuids[i]).ToList())
                        ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(puuids[i], channel));
                    ValorantUsersExtension.DeleteRow(puuids[i], ids[i]);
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
