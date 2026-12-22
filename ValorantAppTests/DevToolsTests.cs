using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;

namespace ValorantAppTests
{
    /// <summary>
    /// Component tests for DevToolsExtension against the temp SQLite DB (see TestSetup).
    /// </summary>
    [TestClass]
    public class DevToolsTests
    {
        [TestMethod]
        public void DeleteMatchEverywhere_ForgetsMatchSoPollerWouldReprocessIt()
        {
            var matchJson = MatchCreateFromJsonTests.LoadMatch("Matches_10_31_2023.json");
            string matchId = matchJson.Metadata!.MatchId!;
            string puuid = matchJson.Players!.All_Players!.First().Puuid!;

            var matches = MatchesExtension.CreateFromJson(matchJson)!;
            var stats = MatchStatsExtension.CreateFromJson(matchJson, null, puuid)!;
            MatchesExtension.InsertRow(matches);
            MatchStatsExtension.InsertRow(stats);

            try
            {
                Assert.IsTrue(MatchesExtension.MatchIdExists(matchId));
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(matchId, puuid));
                Assert.AreEqual(matchId, DevToolsExtension.GetLatestMatchIdForUser(puuid));

                Assert.IsTrue(DevToolsExtension.DeleteMatchEverywhere(matchId));

                // These are the exact checks the poller uses to decide a match is new.
                Assert.IsFalse(MatchesExtension.MatchIdExists(matchId));
                Assert.IsFalse(MatchStatsExtension.MatchIdExistsForUser(matchId, puuid));
                Assert.IsNull(DevToolsExtension.GetLatestMatchIdForUser(puuid));
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
            }
        }

        [TestMethod]
        public void DeleteMatchEverywhere_UnknownMatch_ReturnsFalse()
        {
            Assert.IsFalse(DevToolsExtension.DeleteMatchEverywhere("no-such-match"));
        }

        [TestMethod]
        public void DeleteMatchEverywhere_DeletesOutboxRowsForMatchOnly()
        {
            var matchJson = MatchCreateFromJsonTests.LoadMatch("Matches_10_31_2023.json");
            string matchId = matchJson.Metadata!.MatchId!;
            string puuid = matchJson.Players!.All_Players!.First().Puuid!;
            string nowIso = OutboxExtension.FormatUtc(DateTime.UtcNow);

            MatchesExtension.InsertRow(MatchesExtension.CreateFromJson(matchJson)!);
            MatchStatsExtension.InsertRow(MatchStatsExtension.CreateFromJson(matchJson, null, puuid)!);
            OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 100UL, "{}", $"{Outbox.KindMatchRecap}:{matchId}:abc:100", Outbox.StatusSent, 1, nowIso, null, nowIso, nowIso));
            OutboxExtension.InsertRow(new Outbox(Outbox.KindRankChange, 100UL, "{}", $"{Outbox.KindRankChange}:{matchId}:{puuid}:100", Outbox.StatusSent, 1, nowIso, null, nowIso, nowIso));
            OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 100UL, "{}", $"{Outbox.KindRrUpdate}:{matchId}:abc", Outbox.StatusPending, 0, nowIso, null, nowIso, null));
            OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 100UL, "{}", $"{Outbox.KindMatchRecap}:other-match:abc:100", Outbox.StatusSent, 1, nowIso, null, nowIso, nowIso));

            try
            {
                Assert.IsTrue(DevToolsExtension.DeleteMatchEverywhere(matchId));
                Assert.IsNull(OutboxExtension.GetByDedupeKey($"{Outbox.KindMatchRecap}:{matchId}:abc:100"));
                Assert.IsNull(OutboxExtension.GetByDedupeKey($"{Outbox.KindRankChange}:{matchId}:{puuid}:100"));
                Assert.IsNull(OutboxExtension.GetByDedupeKey($"{Outbox.KindRrUpdate}:{matchId}:abc"));
                Assert.IsNotNull(OutboxExtension.GetByDedupeKey($"{Outbox.KindMatchRecap}:other-match:abc:100"));
            }
            finally
            {
                OutboxExtension.DeleteAllRows();
                DevToolsExtension.DeleteMatchEverywhere(matchId);
            }
        }
    }
}
