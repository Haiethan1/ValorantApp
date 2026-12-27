using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.DiscordBot;

namespace ValorantAppTests
{
    [TestClass]
    [DoNotParallelize]
    public class Last10CommandServiceTests
    {
        private const string Player = "last10-player";
        private const ulong DiscordId = 987654321UL;

        private static void AddGame(int number, string player = Player, string mode = "Competitive", bool? won = true, int rr = 10, byte? newTier = 2, string character = "Jett", string team = "Blue", int? blueRounds = null, int? redRounds = null, bool? blueWin = null)
        {
            string id = $"last10-{player}-{number}";
            using var connection = new SqliteConnection(DbSettings.Sqlite);
            connection.Open();
            using var command = new SqliteCommand("INSERT INTO Matches (match_id, game_start, blue_team_rounds_won, red_team_rounds_won, blue_team_win) VALUES (@id, @start, @blue, @red, @blueWin)", connection);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@start", number);
            command.Parameters.AddWithValue("@blue", (object?)blueRounds ?? DBNull.Value);
            command.Parameters.AddWithValue("@red", (object?)redRounds ?? DBNull.Value);
            command.Parameters.AddWithValue("@blueWin", (object?)blueWin ?? DBNull.Value);
            command.ExecuteNonQuery();
            var stats = new MatchStats(id, player, "Bind", mode, 20, character, rr, 0, 0, 0, 0,
                12, 0, 8, 0, 4, 50, 23.5, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                DateTime.UtcNow.AddDays(-number), false, 2, team, newTier, won);
            MatchStatsExtension.InsertRow(stats);
        }

        [TestInitialize]
        public void Setup() => ValorantUsersExtension.InsertRow(new ValorantUsers("last10", "test", "na", Player, DiscordId));

        [TestCleanup]
        public void Cleanup()
        {
            using var connection = new SqliteConnection(DbSettings.Sqlite);
            connection.Open();
            using var command = new SqliteCommand("DELETE FROM MatchStats WHERE match_id LIKE 'last10-%'; DELETE FROM Matches WHERE match_id LIKE 'last10-%';", connection);
            command.ExecuteNonQuery();
            ValorantUsersExtension.DeleteRow(Player, DiscordId);
        }

        [TestMethod]
        public void Query_ReturnsNewestTenCompetitiveForCaller()
        {
            foreach (int i in new[] { 3, 9, 1, 12, 5, 2, 11, 4, 10, 6, 8, 7 }) AddGame(i, mode: i == 12 ? "competitive" : "Competitive");
            AddGame(100, mode: "Deathmatch");
            AddGame(101, player: "other");
            var games = MatchStatsExtension.GetLast10Competitive(Player);
            CollectionAssert.AreEqual(Enumerable.Range(3, 10).Reverse().Select(i => $"last10-{Player}-{i}").ToArray(), games.Select(g => g.Match_id).ToArray());
            Assert.AreEqual("Last 10 competitive games", new Last10CommandService().GetLast10(DiscordId).Title);
        }

        [TestMethod]
        public void Service_HandlesPendingAndUnknownOutcomes()
        {
            AddGame(1, won: true, rr: 15);
            AddGame(2, won: false, rr: -8);
            AddGame(3, won: null, rr: 100, newTier: 0);
            var result = new Last10CommandService().GetLast10(DiscordId);
            Assert.AreEqual("Last 3 competitive games", result.Title);
            StringAssert.Contains(result.Description, "— |");
            StringAssert.Contains(result.Description, "pending");
            StringAssert.Contains(result.Description, "12/8/4 | HS: 23.50%");
            StringAssert.Contains(result.Description, "Wins-Losses: 1-1 | Total RR: +7");
        }

        [TestMethod]
        public void Service_ResolvesLegacyOutcomesForBothTeamsAndDraws()
        {
            AddGame(1, won: null, team: "Blue", blueRounds: 13, redRounds: 8, blueWin: true);
            AddGame(2, won: null, team: "Blue", blueRounds: 8, redRounds: 13, blueWin: false);
            AddGame(3, won: null, team: "Red", blueRounds: 8, redRounds: 13, blueWin: false);
            AddGame(4, won: null, team: "Red", blueRounds: 13, redRounds: 8, blueWin: true);
            AddGame(5, won: null, team: "Blue", blueRounds: 12, redRounds: 12, blueWin: false);

            var result = new Last10CommandService().GetLast10(DiscordId);
            var lines = result.Description.Split('\n');
            StringAssert.StartsWith(lines[0], "— |");
            StringAssert.StartsWith(lines[1], "L |");
            StringAssert.StartsWith(lines[2], "W |");
            StringAssert.StartsWith(lines[3], "L |");
            StringAssert.StartsWith(lines[4], "W |");
            StringAssert.Contains(result.Description, "Wins-Losses: 2-2");
        }

        [TestMethod]
        public void Service_ShowsAgentWithoutEmojiOnce()
        {
            AddGame(1, character: "Miks");
            var result = new Last10CommandService().GetLast10(DiscordId);
            StringAssert.Contains(result.Description, "W | Miks | RR: +10");
        }

        [TestMethod]
        public void Service_HandlesEmptyAndUnlinked()
        {
            var service = new Last10CommandService();
            var empty = service.GetLast10(DiscordId);
            Assert.AreEqual("Last 0 competitive games", empty.Title);
            StringAssert.Contains(empty.Description, "No competitive games");
            StringAssert.Contains(service.GetLast10(DiscordId + 1).ErrorMessage!, "/addme");
        }
    }
}
