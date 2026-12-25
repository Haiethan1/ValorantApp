using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.Valorant;

namespace ValorantAppTests
{
    [TestClass]
    [DoNotParallelize]
    public class WinStreakTests
    {
        private const string Player = "streak-test-player";
        private static Matches Match(string id, long? start, string mode = "Competitive", byte? blue = 13, byte? red = 8, bool? blueWin = true) =>
            new(id, "Ascent", mode, "", 1000, start, DateTime.UnixEpoch, 21, blue, red, 0, 0, blueWin, "");
        private static MatchStats Stats(string id, bool? won, string mode = "Competitive", string? team = "Blue") =>
            new(id, Player, "Ascent", mode, 21, "Jett", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 100, 0, 0, 0, 0, 0, 0, 0, 1000, DateTime.UnixEpoch, false, 1, team, 0, won);
        private static void Seed(string id, long time, bool? won, string mode = "Competitive", byte? blue = 13, byte? red = 8, bool? blueWin = true)
        {
            MatchesExtension.InsertRow(Match(id, time, mode, blue, red, blueWin));
            MatchStatsExtension.InsertRow(Stats(id, won, mode));
        }
        private static void Cleanup()
        {
            foreach (string id in new[] { "streak-a", "streak-b", "streak-c", "streak-d" })
                DevToolsExtension.DeleteMatchEverywhere(id);
        }

        [DataTestMethod]
        [DataRow(true, 2)]
        [DataRow(false, -2)]
        public void CountsWinsAndLosses(bool win, int expected)
        {
            try
            {
                Seed("streak-a", 1, win);
                Assert.AreEqual(expected, MatchStatsExtension.GetCompetitiveStreak(Stats("current", win), Match("current", 2)));
                Seed("streak-b", 2, win);
                Assert.AreEqual(expected > 0 ? 3 : -3, MatchStatsExtension.GetCompetitiveStreak(Stats("current", win), Match("current", 3)));
            }
            finally { Cleanup(); }
        }

        [DataTestMethod]
        [DataRow(2, "Competitive", "")]
        [DataRow(-2, "Competitive", "")]
        [DataRow(3, "Competitive", "🔥 Win streak: 3")]
        [DataRow(-3, "Competitive", "🥶 Loss streak: 3")]
        [DataRow(3, "Swiftplay", "")]
        public void RecapShowsOnlyQualifyingCompetitiveStreaks(int streak, string mode, string expected)
        {
            var user = new ValorantUsers("test", "tag", "na", Player, 123);
            var match = new BaseValorantMatch(Stats("current", true, mode), Match("current", 10, mode), user, NullLogger<BaseValorantProgram>.Instance);
            var recap = new RecapEmbeds(NullLogger<BaseValorantProgram>.Instance)
                .BuildMatchRecapEmbed(new List<BaseValorantMatch> { match }, new Dictionary<string, int> { [Player] = streak });
            string value = recap!.Value.embed.Fields[0].Value.ToString()!;
            if (expected == "") Assert.IsFalse(value.Contains("streak:"));
            else
            {
                Assert.IsTrue(value.Contains(expected));
                Assert.IsTrue(value.IndexOf(expected, StringComparison.Ordinal) < value.IndexOf("RR: ", StringComparison.Ordinal));
            }
        }

        [TestMethod]
        public void LegacyShutoutCountsAndMissingTeamDataEndsStreak()
        {
            try
            {
                Seed("streak-a", 1, null, blue: 0, red: 0, blueWin: false);
                Seed("streak-b", 2, null, blue: 13, red: 0);
                Assert.AreEqual(2, MatchStatsExtension.GetCompetitiveStreak(Stats("current", true), Match("current", 3)));
                Assert.AreEqual(0, MatchStatsExtension.GetCompetitiveStreak(Stats("current", null), Match("current", 3, blue: 0, red: 0)));
            }
            finally { Cleanup(); }
        }

        [TestMethod]
        public void DrawsLegacyModesAndTimeBoundaries()
        {
            try
            {
                Assert.AreEqual(1, MatchStatsExtension.GetCompetitiveStreak(Stats("current", true), Match("current", 10)));
                Seed("streak-a", 1, null); // legacy decisive win
                Seed("streak-b", 2, null, blue: 12, red: 12, blueWin: false);
                Seed("streak-c", 3, true, "Swiftplay");
                Seed("streak-d", 11, false);
                Assert.AreEqual(1, MatchStatsExtension.GetCompetitiveStreak(Stats("current", true), Match("current", 10)));
                Assert.AreEqual(2, MatchStatsExtension.GetCompetitiveStreak(Stats("current", true), Match("current", 2)));
                Assert.AreEqual(0, MatchStatsExtension.GetCompetitiveStreak(Stats("current", null), Match("current", 10, blue: 12, red: 12, blueWin: false)));
                Assert.AreEqual(0, MatchStatsExtension.GetCompetitiveStreak(Stats("current", true), Match("current", null)));
                Assert.AreEqual(0, MatchStatsExtension.GetCompetitiveStreak(Stats("current", true, "Swiftplay"), Match("current", 10, "Swiftplay")));
            }
            finally { Cleanup(); }
        }
    }
}
