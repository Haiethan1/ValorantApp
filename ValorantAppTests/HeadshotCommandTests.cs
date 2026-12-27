using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.DiscordBot;

namespace ValorantAppTests
{
    [TestClass]
    [DoNotParallelize]
    public class HeadshotCommandTests
    {
        private const string Player = "headshot-test-player";
        private const string Other = "headshot-test-other";
        private const ulong DiscordId = 745001;
        private static readonly DateTime Now = new(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);
        private readonly System.Collections.Generic.List<string> _matches = new();

        [TestInitialize]
        public void Setup() => ValorantUsersExtension.InsertRow(new ValorantUsers("Test", "NA1", "na", Player, DiscordId));

        [TestCleanup]
        public void Cleanup()
        {
            foreach (string id in _matches) DevToolsExtension.DeleteMatchEverywhere(id);
            ValorantUsersExtension.DeleteRow(Player, DiscordId);
        }

        private void Add(string agent, double hs, int age, string mode = "Competitive", string player = Player)
        {
            string id = Guid.NewGuid().ToString();
            _matches.Add(id);
            DateTime time = Now.AddDays(-age);
            MatchesExtension.InsertRow(new Matches(id, "Bind", mode, mode, 0, new DateTimeOffset(time).ToUnixTimeSeconds(), time, 20, 13, 7, 0, 0, true, "test-season"));
            MatchStatsExtension.InsertRow(new MatchStats(id, player, "Bind", mode, 20, agent, 0, 0, 0, 0, 0,
                0, 0, 0, 0, 0, 0, hs, 0, 0, 0, 0, 0, 0, 0, 0, 0, time, false, 1, "Blue", 1));
        }

        [TestMethod]
        public void AggregatesMatchesAndFiltersWindowModeAndPlayer()
        {
            Add("Jett", 10, 1); Add("Jett", 20, 2); Add("Jett", 30, 3); Add("Sage", 80, 4);
            Add("", 10, 5); Add("Astra", 10, 5);
            Add("Excluded", 100, 31); Add("Excluded", 100, 1, "Unrated"); Add("Excluded", 100, 1, player: Other);
            var previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                var result = HeadshotCommand.Get(DiscordId, 30, Now);
                Assert.IsTrue(result.Success);
                StringAssert.Contains(result.Message, "26.67%");
                StringAssert.Contains(result.Message, "Jett: 20% (3 matches)");
                StringAssert.Contains(result.Message, "Sage: 80% (1 match)");
                StringAssert.Contains(result.Message, "Unknown: 10% (1 match)");
                Assert.IsFalse(result.Message.Contains("Excluded"));
                Assert.IsTrue(result.Message.IndexOf("Jett", StringComparison.Ordinal) < result.Message.IndexOf("Astra", StringComparison.Ordinal));
                Assert.IsTrue(result.Message.IndexOf("Astra", StringComparison.Ordinal) < result.Message.IndexOf("Sage", StringComparison.Ordinal));
            }
            finally { CultureInfo.CurrentCulture = previous; }
        }

        [DataTestMethod]
        [DataRow(0, 1)]
        [DataRow(-10, 1)]
        [DataRow(int.MaxValue, 365)]
        public void ClampsWindow(int days, int expected)
        {
            var result = HeadshotCommand.Get(DiscordId, days, Now);
            StringAssert.Contains(result.Message, $"{expected} day");
            StringAssert.Contains(result.Message, "No competitive matches");
        }

        [TestMethod]
        public void UnlinkedCallerIsDirectedToAddme()
        {
            var result = HeadshotCommand.Get(DiscordId + 1, 30, Now);
            Assert.IsFalse(result.Success);
            StringAssert.Contains(result.Message, "/addme");
        }
    }
}
