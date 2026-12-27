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
    public class RrGraphCommandTests
    {
        private const string Player = "rrgraph-player";
        private const ulong DiscordId = 987654399UL;

        private static void AddGame(int number, int rr = 10, byte? newTier = 2, string player = Player, string mode = "Competitive")
        {
            string id = $"rrgraph-{player}-{number}";
            using var connection = new SqliteConnection(DbSettings.Sqlite);
            connection.Open();
            using var command = new SqliteCommand("INSERT INTO Matches (match_id, game_start) VALUES (@id, @start)", connection);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@start", number);
            command.ExecuteNonQuery();
            MatchStatsExtension.InsertRow(new MatchStats(id, player, "Bind", mode, 20, "Jett", rr, 0, 0, 0, 0,
                12, 0, 8, 0, 4, 50, 23.5, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                DateTime.UtcNow, false, 2, "Blue", newTier, true));
        }

        [TestInitialize]
        public void Setup() => ValorantUsersExtension.InsertRow(new ValorantUsers("rrgraph", "test", "na", Player, DiscordId));

        [TestCleanup]
        public void Cleanup()
        {
            using var connection = new SqliteConnection(DbSettings.Sqlite);
            connection.Open();
            using var command = new SqliteCommand("DELETE FROM MatchStats WHERE match_id LIKE 'rrgraph-%'; DELETE FROM Matches WHERE match_id LIKE 'rrgraph-%';", connection);
            command.ExecuteNonQuery();
            ValorantUsersExtension.DeleteRow(Player, DiscordId);
        }

        [TestMethod]
        public void WindowFiltersPlayersAndModesBeforeLimitingAndPendingAfterLimiting()
        {
            for (int i = 1; i <= 22; i++) AddGame(i, i, i == 22 ? (byte)0 : (byte)2, mode: i == 21 ? "competitive" : "Competitive");
            AddGame(100, player: "other");
            AddGame(101, mode: "Deathmatch");
            var games = MatchStatsExtension.GetRecentCompetitive(Player, 20);
            CollectionAssert.AreEqual(Enumerable.Range(3, 20).Reverse().Select(i => $"rrgraph-{Player}-{i}").ToArray(), games.Select(game => game.Match_id).ToArray());
            var result = RrGraphCommand.Get(DiscordId);
            StringAssert.Contains(result.Message, "19 games plotted. 1 pending RR left out");
            StringAssert.Contains(result.Message, "Total: +228");
        }

        [TestMethod]
        public void SeriesIsChronologicalAndSkipsPending()
        {
            AddGame(1, 10);
            AddGame(2, 999, 0);
            AddGame(3, -15);
            AddGame(4, 4);
            var settled = MatchStatsExtension.GetRecentCompetitive(Player, 20).Where(g => g.New_Tier != 0).ToList();
            CollectionAssert.AreEqual(new long[] { 0, 10, -5, -1 }, RrGraphCommand.CumulativeSeries(settled));
            var result = RrGraphCommand.Get(DiscordId);
            StringAssert.Contains(result.Message, "3 games plotted. 1 pending RR left out");
            StringAssert.Contains(result.Message, "Total: -1");
            StringAssert.Contains(result.Message, "left is oldest");
        }

        [TestMethod]
        public void RequiresTwoSettledGames()
        {
            Assert.AreEqual("Not enough data: need at least 2 competitive games with RR, found 0.", RrGraphCommand.Get(DiscordId).Message);
            AddGame(1, newTier: 0);
            AddGame(2);
            var one = RrGraphCommand.Get(DiscordId).Message;
            StringAssert.Contains(one, "Not enough data: need at least 2 competitive games with RR, found 1.");
            StringAssert.Contains(one, "1 pending RR left out");
            Assert.IsFalse(one.Contains("```"));
            AddGame(3);
            StringAssert.Contains(RrGraphCommand.Get(DiscordId).Message, "```");
        }

        [DataTestMethod]
        [DataRow(0, 0)]
        [DataRow(-10, -20)]
        [DataRow(1000000, -2000000)]
        public void ChartHandlesFlatNegativeAndLargeSwings(int first, int second)
        {
            AddGame(1, first);
            AddGame(2, second);
            string message = RrGraphCommand.Get(DiscordId).Message;
            string chart = message.Split("```")[1].Trim('\n');
            Assert.AreEqual(9, chart.Split('\n').Length);
            Assert.AreEqual(3, chart.Count(c => c == '*'));
            Assert.IsTrue(chart.Split('\n').All(line => line.Length < 35));
            StringAssert.Contains(message, $"Total: {first + second:+0;-0;0}");
            Assert.IsFalse(message.Contains("pending"));
            string[] lines = chart.Split('\n');
            string zeroLine = lines.Single(line => line.Split('|')[0].Trim() == "0");
            Assert.IsTrue(zeroLine.Split('|')[1].All(c => c == '*' || c == '-'));
            Assert.AreEqual(3, zeroLine.Split('|')[1].Length);
            if (first == 0 && second == 0)
                Assert.AreEqual(3, lines.Select(line => line.Split('|')[0].Trim()).Count(label => label.Length > 0));
        }

        [TestMethod]
        public void UnlinkedUserGetsAddMeError()
        {
            var result = RrGraphCommand.Get(DiscordId + 1);
            Assert.IsFalse(result.Success);
            StringAssert.Contains(result.Message, "/addme");
        }
    }
}
