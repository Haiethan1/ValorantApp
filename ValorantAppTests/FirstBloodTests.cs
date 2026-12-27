using System;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ValorantApp;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.HenrikJson;

namespace ValorantAppTests
{
    [TestClass]
    public class FirstBloodTests
    {
        private static RoundKillEventsJson Kill(string killer, string victim, string kt, string vt, int? time) => new()
        { Killer_Puuid = killer, Victim_Puuid = victim, Killer_Team = kt, Victim_Team = vt, Kill_Time_In_Round = time };

        private static MatchJson Match(params RoundKillEventsJson[] events) => new()
        {
            Metadata = new MatchMetadataJson { MatchId = "first-blood-test", Mode = "Competitive" },
            Players = new MatchPlayersJson { All_Players = [new MatchPlayerJson { Puuid = "player" }] },
            Rounds = [new MatchRoundsJson { Player_Stats = [
                new MatchRoundPlayerStatsJson { Player_Puuid = "player", Kill_Events = null },
                new MatchRoundPlayerStatsJson { Player_Puuid = "other", Kill_Events = events }] }]
        };

        [TestMethod]
        public void FirstKills_AreOrderedAcrossPlayersAndExcludeFriendlyKills()
        {
            var match = Match(Kill("player", "enemy", "Blue", "Red", 50),
                Kill("other", "player", "Red", "Blue", 20), Kill("other", "other", "Red", "Blue", 1),
                Kill("other", "ally", "Red", "Red", 2), Kill("player", "enemy", "Blue", "Red", null));
            var stats = MatchStatsExtension.CreateFromJson(match, null, "player")!;
            Assert.AreEqual((byte)0, stats.First_Bloods);
            Assert.AreEqual((byte)1, stats.First_Deaths);
            match.Rounds![0].Player_Stats![1].Kill_Events = [Kill("player", "enemy", "Blue", "Red", 5)];
            stats = MatchStatsExtension.CreateFromJson(match, null, "player")!;
            Assert.AreEqual((byte)1, stats.First_Bloods);
            Assert.AreEqual((byte)0, stats.First_Deaths);
        }

        [TestMethod]
        public void FirstKills_UnknownZeroAndDeathmatch()
        {
            var match = Match();
            var stats = MatchStatsExtension.CreateFromJson(match, null, "player")!;
            Assert.IsNull(stats.First_Bloods);
            Assert.IsNull(stats.First_Deaths);
            match.Rounds![0].Player_Stats![1].Kill_Events = [Kill("other", "enemy", "Blue", "Red", 10)];
            stats = MatchStatsExtension.CreateFromJson(match, null, "player")!;
            Assert.AreEqual((byte)0, stats.First_Bloods);
            Assert.AreEqual((byte)0, stats.First_Deaths);
            match.Metadata!.Mode = "Deathmatch";
            stats = MatchStatsExtension.CreateFromJson(match, null, "player")!;
            Assert.IsNull(stats.First_Bloods);
            Assert.IsNull(stats.First_Deaths);
        }

        [TestMethod]
        public void RecordedMatch_FirstKillsBalanceAcrossPlayers()
        {
            var match = MatchCreateFromJsonTests.LoadMatch("Recorded/matches_competitive.json");
            int rounds = match.Rounds!.Count(r => (r.Player_Stats ?? []).SelectMany(p => p.Kill_Events ?? [])
                .Any(k => k.Kill_Time_In_Round.HasValue && k.Killer_Puuid != k.Victim_Puuid && k.Killer_Team != k.Victim_Team));
            Assert.IsTrue(rounds > 0);
            var stats = match.Players!.All_Players!.Select(p => MatchStatsExtension.CreateFromJson(match, null, p.Puuid!)!).ToList();
            Assert.AreEqual(rounds, stats.Sum(s => s.First_Bloods ?? 0));
            Assert.AreEqual(rounds, stats.Sum(s => s.First_Deaths ?? 0));
        }

        [TestMethod]
        public void Upgrade_OldRowsRemainNullAndNewValuesRoundTrip()
        {
            string connectionString = $"Data Source=firstblood-{Guid.NewGuid()};Mode=Memory;Cache=Shared";
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            string oldSchema = MatchStatsExtension.CreateTable().Replace("first_bloods INTEGER,", "").Replace("first_deaths INTEGER,", "");
            using (var create = new SqliteCommand(oldSchema, connection)) create.ExecuteNonQuery();
            using (var columns = new SqliteCommand("SELECT name FROM pragma_table_info('MatchStats')", connection))
            using (var reader = columns.ExecuteReader())
                while (reader.Read()) { Assert.AreNotEqual("first_bloods", reader.GetString(0)); Assert.AreNotEqual("first_deaths", reader.GetString(0)); }
            using (var insert = new SqliteCommand(@"INSERT INTO MatchStats (match_id,val_puuid,map,mode,rounds,character,double_kills,triple_kills,quad_kills,aces,kills,knife_kills,deaths,knife_deaths,assists,bodyshots,headshots,score,damage,c_casts,q_casts,e_casts,x_casts,damage_to_allies,damage_from_allies) VALUES ('old','player','Bind','Competitive',0,'Jett',0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0)", connection)) insert.ExecuteNonQuery();
            Assert.IsTrue(ITable.CreateTables(connectionString));
            Assert.IsTrue(ITable.CreateTables(connectionString));
            using (var query = new SqliteCommand("SELECT first_bloods,first_deaths FROM MatchStats WHERE match_id='old'", connection))
            using (var reader = query.ExecuteReader()) { Assert.IsTrue(reader.Read()); Assert.IsTrue(reader.IsDBNull(0)); Assert.IsTrue(reader.IsDBNull(1)); }
            var stats = new MatchStats("new", "player", "Bind", "Competitive", 0, "Jett", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, DateTime.UtcNow, false, 0, "Blue", 0, null, 2, 3);
            MatchStatsExtension.InsertRow(connection, null, stats);
            using var select = new SqliteCommand("SELECT * FROM MatchStats WHERE match_id='new'", connection);
            using var result = select.ExecuteReader();
            Assert.IsTrue(result.Read());
            var restored = MatchStats.CreateFromRow(result);
            Assert.AreEqual((byte)2, restored.First_Bloods);
            Assert.AreEqual((byte)3, restored.First_Deaths);
        }
    }
}
