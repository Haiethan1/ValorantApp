using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using ValorantApp;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.HenrikJson;

namespace ValorantAppTests
{
    [TestClass]
    public class MatchStatsWonTests
    {
        private static MatchJson Match(string team, bool? blueWon, bool? redWon, string mode = "Competitive") => new()
        {
            Metadata = new MatchMetadataJson { MatchId = "match", Mode = mode },
            Players = new MatchPlayersJson { All_Players = [new MatchPlayerJson { Puuid = "player", Team = team }] },
            Teams = new MatchTeamsJson
            {
                Blue = new MatchTeamJson { Has_Won = blueWon, Rounds_Won = 2 },
                Red = new MatchTeamJson { Has_Won = redWon, Rounds_Won = 13 }
            }
        };

        [DataTestMethod]
        [DataRow("BLUE", true, false, true)]
        [DataRow("blue", false, true, false)]
        [DataRow("RED", false, true, true)]
        [DataRow("red", true, false, false)]
        public void CreateFromJson_UsesWinningTeam(string team, bool blueWon, bool redWon, bool expected)
        {
            Assert.AreEqual(expected, MatchStatsExtension.CreateFromJson(Match(team, blueWon, redWon), null, "player")!.Won);
        }

        [TestMethod]
        public void CreateFromJson_UnknownOutcomes()
        {
            var draw = Match("blue", false, false);
            var missing = Match("blue", true, false);
            missing.Teams = null;
            var deathmatch = Match("blue", true, false, "Deathmatch");
            var unrecognised = Match("other", true, false);
            var noWinner = Match("red", null, null);
            foreach (var match in new[] { draw, missing, deathmatch, unrecognised, noWinner })
                Assert.IsNull(MatchStatsExtension.CreateFromJson(match, null, "player")!.Won);
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        [DataRow(null)]
        public void Won_RoundTripsThroughSqlite(bool? won)
        {
            using var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            using (var create = new SqliteCommand(MatchStatsExtension.CreateTable(), connection)) create.ExecuteNonQuery();
            var stats = new MatchStats("match", "player", "Bind", "Competitive", 20, "Jett", 0, 0, 0, 0, 0,
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, DateTime.UtcNow, false, 1, "Blue", 1, won);
            MatchStatsExtension.InsertRow(connection, null, stats);
            using var query = new SqliteCommand("SELECT * FROM MatchStats", connection);
            using var reader = query.ExecuteReader();
            Assert.IsTrue(reader.Read());
            Assert.AreEqual(won, MatchStats.CreateFromRow(reader).Won);
        }

        [TestMethod]
        public void CreateTables_UpgradesOldRowsIdempotently()
        {
            string connectionString = $"Data Source=matchstats-{Guid.NewGuid()};Mode=Memory;Cache=Shared";
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            string oldSchema = MatchStatsExtension.CreateTable().Replace("won INTEGER,", "");
            Assert.IsFalse(oldSchema.Contains("won INTEGER"), "old schema must not have the column");
            using (var create = new SqliteCommand(oldSchema, connection)) create.ExecuteNonQuery();
            using (var insert = new SqliteCommand(@"INSERT INTO MatchStats
                (match_id, val_puuid, map, mode, rounds, character, double_kills, triple_kills, quad_kills, aces,
                 kills, knife_kills, deaths, knife_deaths, assists, bodyshots, headshots, score, damage,
                 c_casts, q_casts, e_casts, x_casts, damage_to_allies, damage_from_allies)
                VALUES ('old', 'player', 'Bind', 'Competitive', 20, 'Jett', 0, 0, 0, 0,
                        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)", connection)) insert.ExecuteNonQuery();
            Assert.IsTrue(ITable.CreateTables(connectionString));
            Assert.IsTrue(ITable.CreateTables(connectionString));
            using var query = new SqliteCommand("SELECT match_id, won FROM MatchStats", connection);
            using var reader = query.ExecuteReader();
            Assert.IsTrue(reader.Read());
            Assert.AreEqual("old", reader.GetString(0));
            Assert.IsTrue(reader.IsDBNull(1));
            Assert.IsFalse(reader.Read());
        }
    }
}
