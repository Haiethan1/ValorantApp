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
    public class ClutchTests
    {
        private static RoundPlayerLocationOnEventJson Loc(string id, string team) => new() { Player_Puuid = id, Player_Team = team };
        private static RoundKillEventsJson Kill(int time, string victim, string team, params RoundPlayerLocationOnEventJson[] locations) => new()
        { Kill_Time_In_Round = time, Victim_Puuid = victim, Victim_Team = team, Player_Locations_On_kill = locations };
        private static MatchJson Match(params RoundKillEventsJson[] kills) => new()
        {
            Metadata = new MatchMetadataJson { MatchId = "clutch-test", Mode = "Competitive" },
            Players = new MatchPlayersJson { All_Players = [new MatchPlayerJson { Puuid = "player", Team = "Blue" }] },
            Rounds = [new MatchRoundsJson { Winning_Team = "blue", Player_Stats = [new MatchRoundPlayerStatsJson { Kill_Events = kills }] }]
        };
        private static int? Count(MatchJson match) => MatchStatsExtension.CreateFromJson(match, null, "player")!.Clutches;
        private static RoundPlayerLocationOnEventJson[] Duel() => [Loc("player", "Blue"), Loc("enemy1", "Red"), Loc("enemy2", "Red")];

        [TestMethod]
        public void WonLostAndOneVersusOne()
        {
            var match = Match(Kill(10, "ally", "Blue", Duel()));
            Assert.AreEqual(1, Count(match));
            match.Rounds![0].Winning_Team = "Red";
            Assert.AreEqual(0, Count(match));
            match.Rounds[0].Winning_Team = "Blue";
            match.Rounds[0].Player_Stats![0].Kill_Events = [Kill(10, "ally", "Blue", Loc("player", "Blue"), Loc("enemy", "Red"))];
            Assert.AreEqual(0, Count(match));
        }

        [TestMethod]
        public void TeammatesPresentRevivedOrSeenLaterPreventClutch()
        {
            var present = Duel().Append(Loc("ally", "Blue")).ToArray();
            Assert.AreEqual(0, Count(Match(Kill(10, "enemy3", "Red", present))));
            Assert.AreEqual(0, Count(Match(Kill(5, "ally", "Blue"), Kill(10, "enemy3", "Red", present))));
            Assert.AreEqual(0, Count(Match(Kill(10, "enemy3", "Red", Duel()), Kill(20, "ally", "Blue", Loc("player", "Blue")))));
        }

        [TestMethod]
        public void TimingUnknownAndRespawnModes()
        {
            var match = Match(Kill(100, "ally", "Blue", Duel()));
            match.Rounds![0].Bomb_Defused = true;
            match.Rounds[0].Defuse_Events = new MatchRoundsDefuseEventsJson { Defuse_Time_In_Round = 99 };
            Assert.AreEqual(0, Count(match));
            match.Rounds[0].Player_Stats![0].Kill_Events = [Kill(10, "ally", "Blue")];
            Assert.IsNull(Count(match));
            match.Rounds[0].Player_Stats[0].Kill_Events = [Kill(10, "ally", "Blue", Duel())];
            foreach (string mode in new[] { "Deathmatch", "TeamDeathmatch", "Escalation", "SnowBallFight" })
            {
                match.Metadata!.Mode = mode;
                Assert.IsNull(Count(match));
            }
        }

        [TestMethod]
        public void PlantAndRoundTimerCutoffs()
        {
            var match = Match(Kill(60000, "ally", "Blue", Duel()));
            var round = match.Rounds![0];
            round.Bomb_Planted = false;
            round.Plant_Events = new MatchRoundsPlantEventsJson { Plant_Time_In_Round = 0 };
            Assert.AreEqual(1, Count(match));

            round.Bomb_Planted = true;
            round.Plant_Events.Plant_Time_In_Round = 10000;
            round.Player_Stats![0].Kill_Events = [Kill(55000, "ally", "Blue", Duel())];
            Assert.AreEqual(1, Count(match));
            round.Player_Stats[0].Kill_Events = [Kill(55001, "ally", "Blue", Duel())];
            Assert.AreEqual(0, Count(match));

            round.Bomb_Planted = false;
            round.Plant_Events.Plant_Time_In_Round = 0;
            round.End_Type = "Round timer expired";
            round.Player_Stats[0].Kill_Events = [Kill(100001, "ally", "Blue", Duel())];
            Assert.AreEqual(0, Count(match));
        }

        [TestMethod]
        public void UpgradePreservesUnknownAndRoundTrips()
        {
            string cs = $"Data Source=clutch-{Guid.NewGuid()};Mode=Memory;Cache=Shared";
            using var connection = new SqliteConnection(cs);
            connection.Open();
            using (var create = new SqliteCommand(MatchStatsExtension.CreateTable().Replace("clutches INTEGER,", ""), connection)) create.ExecuteNonQuery();
            using (var insert = new SqliteCommand(@"INSERT INTO MatchStats (match_id,val_puuid,map,mode,rounds,character,double_kills,triple_kills,quad_kills,aces,kills,knife_kills,deaths,knife_deaths,assists,bodyshots,headshots,score,damage,c_casts,q_casts,e_casts,x_casts,damage_to_allies,damage_from_allies) VALUES ('old','player','Bind','Competitive',0,'Jett',0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0)", connection)) insert.ExecuteNonQuery();
            Assert.IsTrue(ITable.CreateTables(cs));
            Assert.IsTrue(ITable.CreateTables(cs));
            using (var query = new SqliteCommand("SELECT clutches FROM MatchStats WHERE match_id='old'", connection)) Assert.AreEqual(DBNull.Value, query.ExecuteScalar());
            var stats = new MatchStats("new", "player", "Bind", "Competitive", 0, "Jett", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, DateTime.UtcNow, false, 0, "Blue", 0, clutches: 2);
            MatchStatsExtension.InsertRow(connection, null, stats);
            using var select = new SqliteCommand("SELECT * FROM MatchStats WHERE match_id='new'", connection);
            using var reader = select.ExecuteReader();
            Assert.IsTrue(reader.Read());
            Assert.AreEqual(2, MatchStats.CreateFromRow(reader).Clutches);
        }

        [TestMethod]
        public void RecordedMatch_CountsTheExpectedClutches()
        {
            var match = MatchCreateFromJsonTests.LoadMatch("Recorded/matches_competitive.json");
            var counts = match.Players!.All_Players!.Select(p => MatchStatsExtension.CreateFromJson(match, null, p.Puuid!)!)
                .Where(s => s.Clutches > 0).OrderBy(s => s.Val_puuid).Select(s => (s.Val_puuid[^3..], s.Clutches)).ToArray();
            CollectionAssert.AreEqual(new (string, int?)[] { ("006", 1), ("008", 1) }, counts);
        }
    }
}
