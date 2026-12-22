using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;

namespace ValorantAppTests
{
    /// <summary>
    /// Component tests for DbSettings and SQLite DAOs against the temp SQLite file.
    /// </summary>
    [TestClass]
    public class DbSettingsTests
    {
        [TestMethod]
        public void DualWriteDao_WorksAgainstSqliteOnly()
        {
            var user = new ValorantUsers("tester", "0001", "na", "puuid-dbsettings-test", 1234567890UL);
            var mapping = new ValorantChannelMappings(user.Val_puuid, 42UL);

            Assert.IsTrue(ValorantUsersExtension.InsertRow(user));
            Assert.IsTrue(ValorantChannelMappingsExtension.InsertRow(mapping));

            Assert.AreEqual("tester", ValorantUsersExtension.GetRow(user.Val_puuid)?.Val_username);
            CollectionAssert.AreEqual(new[] { 42UL }, new System.Collections.Generic.List<ulong>(ValorantChannelMappingsExtension.GetRowDiscordId(user.Val_puuid)));

            Assert.IsTrue(ValorantChannelMappingsExtension.RemoveRow(mapping));
            Assert.IsTrue(ValorantUsersExtension.DeleteRow(user.Val_puuid, user.Disc_id));
            Assert.IsNull(ValorantUsersExtension.GetRow(user.Val_puuid));
        }

        [TestMethod]
        public void AppConfig_IsNotCopiedIntoTestOutput()
        {
            // The app build must not produce ValorantApp.dll.config: an App.config added back to the project would be built
            // into it and ship its values. The test project copies any such file next to the app dll, so this fails if one
            // ever comes back. A stale one from an old build: delete ValorantApp/bin and ValorantApp/obj.
            string path = Path.Combine(AppContext.BaseDirectory, "ValorantApp.dll.config");
            Assert.IsFalse(File.Exists(path), $"{path} should not be in the test output. Check ValorantAppTests.csproj.");
        }

        [TestMethod]
        public void GetListOfRows_MultipleIds_ReturnsMatchingMatches()
        {
            string matchId1 = "match-getlist-1";
            string matchId2 = "match-getlist-2";
            var match1 = new Matches(matchId1, "Lotus", "Competitive", "competitive", 1800u, 1699144485L, DateTime.UtcNow, 20, 13, 7, 18, 17, true, "season-1");
            var match2 = new Matches(matchId2, "Bind", "Competitive", "competitive", 1900u, 1699144485L, DateTime.UtcNow, 24, 11, 13, 15, 16, false, "season-1");

            try
            {
                MatchesExtension.InsertRow(match1);
                MatchesExtension.InsertRow(match2);

                var results = MatchesExtension.GetListOfRows(new[] { matchId1, matchId2 }).ToList();
                Assert.AreEqual(2, results.Count);
                Assert.IsTrue(results.Any(m => m.Match_Id == matchId1));
                Assert.IsTrue(results.Any(m => m.Match_Id == matchId2));
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId1);
                DevToolsExtension.DeleteMatchEverywhere(matchId2);
            }
        }

        [TestMethod]
        public void SqliteDateTime_StoredFormatAndRoundTrip_MatchesPre10Format()
        {
            const string matchId = "match-sqlite-datetime-format";
            const string puuid = "puuid-sqlite-datetime-format";
            var utcStart = new DateTime(2026, 1, 15, 11, 30, 5, DateTimeKind.Utc);
            var easternStart = new DateTime(2026, 1, 15, 6, 30, 5, DateTimeKind.Unspecified);

            var match = new Matches(matchId, "Bind", "Competitive", "competitive", 1800u, 1768476605L, utcStart, 20, 13, 7, 15, 15, true, "season-1");
            var stats = new MatchStats(matchId, puuid, "Bind", "Competitive", 20, "Jett", 20, 1, 0, 0, 0, 20, 0, 10, 0, 5, 50.0, 25.0, 4000, 3000, 1, 2, 3, 1, 0, 0, 1800u, easternStart, true, 15, "Blue", 15);

            try
            {
                MatchesExtension.InsertRow(match);
                MatchStatsExtension.InsertRow(stats);

                using var connection = new SqliteConnection(DbSettings.Sqlite);
                connection.Open();

                using (var cmd = new SqliteCommand("SELECT game_start_patched_utc, typeof(game_start_patched_utc) FROM Matches WHERE match_id = @id;", connection))
                {
                    cmd.Parameters.AddWithValue("@id", matchId);
                    using var reader = cmd.ExecuteReader();
                    Assert.IsTrue(reader.Read());
                    Assert.AreEqual("2026-01-15 11:30:05", reader.GetString(0));
                    Assert.AreEqual("text", reader.GetString(1));
                }

                using (var cmd = new SqliteCommand("SELECT game_start_patched, typeof(game_start_patched) FROM MatchStats WHERE match_id = @id AND val_puuid = @puuid;", connection))
                {
                    cmd.Parameters.AddWithValue("@id", matchId);
                    cmd.Parameters.AddWithValue("@puuid", puuid);
                    using var reader = cmd.ExecuteReader();
                    Assert.IsTrue(reader.Read());
                    Assert.AreEqual("2026-01-15 06:30:05", reader.GetString(0));
                    Assert.AreEqual("text", reader.GetString(1));
                }

                Matches? roundTrippedMatch = MatchesExtension.GetRow(matchId);
                Assert.IsNotNull(roundTrippedMatch);
                Assert.AreEqual(new DateTime(2026, 1, 15, 11, 30, 5, DateTimeKind.Unspecified), roundTrippedMatch.Game_Start_Patched_UTC);

                MatchStats? roundTrippedStats = MatchStatsExtension.GetRow(matchId, puuid);
                Assert.IsNotNull(roundTrippedStats);
                Assert.AreEqual(easternStart, roundTrippedStats.Game_Start_Patched);
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
            }
        }
    }
}
