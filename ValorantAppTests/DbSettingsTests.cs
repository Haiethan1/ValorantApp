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
    }
}
