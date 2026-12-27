using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System;
using System.Linq;
using System.Threading.Tasks;
using ValorantApp;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.DiscordBot;
using ValorantApp.Valorant;

namespace ValorantAppTests
{
    [TestClass]
    public class WeeklyStoriesTests
    {
        private static WeeklyStories.Player Player(params bool?[] results) => new("a", "Player", 1,
            results.Select((r, i) => new WeeklyStories.Match(i.ToString(), "Red", r, true)).ToList());
        private static bool Has(WeeklyStories.Player player, string kind) => WeeklyStories.Create([player], 1).Any(s => s.Kind == kind);

        [TestMethod]
        public void StreakThresholdsAndDraws()
        {
            foreach (bool result in new[] { true, false })
            {
                Assert.IsTrue(Has(Player(Enumerable.Repeat<bool?>(result, 5).ToArray()), "Streak"));
                Assert.IsFalse(Has(Player(Enumerable.Repeat<bool?>(result, 4).ToArray()), "Streak"));
                Assert.IsFalse(Has(Player(result, result, null, result, result, result), "Streak"));
            }
            var player = Player(true, true, true, true, true);
            var matches = player.Matches.ToList();
            matches.Insert(2, new WeeklyStories.Match("dm", null, null, false));
            Assert.IsTrue(Has(player with { Matches = matches }, "Streak"));
        }

        [TestMethod]
        public void SlumpThresholds()
        {
            Assert.IsTrue(Has(Player(true, true, false, false, false, false, false, false), "Slump"));
            Assert.IsFalse(Has(Player(true, true, true, false, false, false, false, false, false, false), "Slump"));
            Assert.IsFalse(Has(Player(true, true, false, false, false, false, false), "Slump"));
        }

        [TestMethod]
        public void ComebackThresholds()
        {
            Assert.IsTrue(Has(Player(false, false, false, false, true, true, true), "Comeback"));
            Assert.IsFalse(Has(Player(false, false, false, true, true, true), "Comeback"));
            Assert.IsFalse(Has(Player(false, false, false, false, true, true), "Comeback"));
            var stories = WeeklyStories.Create([Player(false, false, false, false, false, true, true, true, true, true)], 1);
            Assert.IsFalse(stories.Any(s => s.Kind == "Streak"));
        }

        [TestMethod]
        public void ComebacksForTwoPlayersDoNotRepeatTheirStreaks()
        {
            var a = Player(false, false, false, false, false, true, true, true);
            var b = a with { Puuid = "b", DiscordId = 2 };
            var stories = WeeklyStories.Create([a, b], 1);
            Assert.AreEqual(2, stories.Count(s => s.Kind == "Comeback"));
            Assert.IsFalse(stories.Any(s => s.Kind == "Streak"));
        }

        [TestMethod]
        public void RivalryThresholdAndTemplates()
        {
            var a = Player(true, true);
            var b = new WeeklyStories.Player("b", "Other", 2, a.Matches.Select(m => m with { Team = "blue" }).ToList());
            Assert.IsTrue(WeeklyStories.Create([a, b], 1).Any(s => s.Kind == "Rivalry"));
            Assert.IsFalse(WeeklyStories.Create([a, b with { Matches = b.Matches.Take(1).ToList() }], 1).Any(s => s.Kind == "Rivalry"));
            foreach (string kind in new[] { "Rivalry", "Streak", "Slump", "Comeback" })
            {
                var players = kind switch
                {
                    "Rivalry" => new[] { a, b },
                    "Streak" => new[] { Player(true, true, true, true, true) },
                    "Slump" => new[] { Player(true, false, false, true, false, false, false, false) },
                    _ => new[] { Player(false, false, false, false, true, true, true) }
                };
                var texts = Enumerable.Range(0, 3).Select(w => WeeklyStories.Create(players, w).Single(s => s.Kind == kind).Text).ToArray();
                Assert.AreEqual(3, texts.Distinct().Count());
            }
        }

        [TestMethod]
        public void CapsStoriesAtThree()
        {
            var players = Enumerable.Range(0, 5).Select(i => Player(true, true, true, true, true) with { Puuid = i.ToString(), DiscordId = (ulong)i }).ToArray();
            Assert.AreEqual(3, WeeklyStories.Create(players, 1).Count);
        }
    }

    [TestClass]
    [DoNotParallelize]
    public class WeeklyStoriesJobTests
    {
        private const string Puuid = "weekly-test-player";
        private const ulong Channel = 87531;
        private static readonly DateTime Monday = new(2026, 11, 23, 11, 0, 0, DateTimeKind.Utc);

        private static void Seed(int count)
        {
            ValorantUsersExtension.InsertRow(new ValorantUsers("Weekly", "TEST", "na", Puuid, 87532));
            ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(Puuid, Channel));
            for (int i = 0; i < count; i++)
            {
                string id = $"weekly-test-{i}";
                DateTime time = Monday.AddDays(-6).AddHours(i);
                var match = new Matches(id, "Ascent", "Competitive", "competitive", 1000, new DateTimeOffset(time).ToUnixTimeSeconds(), time, 20, 13, 7, 0, 0, true, "test-season");
                var stats = new MatchStats(id, Puuid, "Ascent", "Competitive", 20, "Jett", 0, 0, 0, 0, 0, 1, 0, 1, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1000, time, false, (byte)0, "Blue", (byte)0, true);
                MatchesExtension.InsertRow(match);
                MatchStatsExtension.InsertRow(stats);
            }
        }

        private static void Clean()
        {
            using var connection = new SqliteConnection(DbSettings.Sqlite);
            connection.Open();
            using var command = new SqliteCommand("DELETE FROM daily_report_status;", connection);
            command.ExecuteNonQuery();
            OutboxExtension.DeleteAllRows();
            for (int i = 0; i < 5; i++) DevToolsExtension.DeleteMatchEverywhere($"weekly-test-{i}");
            ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(Puuid, Channel));
            ValorantUsersExtension.DeleteRow(Puuid, 87532);
        }

        private static BaseValorantProgram Program(DateTime time) => new(new RecordingNotifier(), Mock.Of<IHenrikApi>(), NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(new DateTimeOffset(time)), true);
        private static int WeeklyCount() => OutboxExtension.GetAllRows().Count(r => r.Dedupe_key.Contains(":weekly:"));

        [TestMethod]
        public async Task JobRetriesAndMissedMondayUseSameWindow()
        {
            try
            {
                Clean(); Seed(5);
                Assert.AreEqual(0, await Program(Monday).RunDailyReportJobAsync());
                Assert.AreEqual(0, await Program(Monday.AddDays(1)).RunDailyReportJobAsync());
                Assert.AreEqual(1, WeeklyCount());
                OutboxExtension.DeleteAllRows();
                Assert.AreEqual(0, await Program(Monday.AddDays(2)).RunDailyReportJobAsync());
                var row = OutboxExtension.GetAllRows().Single(r => r.Dedupe_key.Contains(":weekly:"));
                StringAssert.Contains(row.Dedupe_key, "2026-11-23:weekly");
            }
            finally { Clean(); }
        }

        [TestMethod]
        public async Task QuietWeekQueuesNothing()
        {
            try { Clean(); Seed(1); Assert.AreEqual(0, await Program(Monday).RunDailyReportJobAsync()); Assert.AreEqual(0, WeeklyCount()); }
            finally { Clean(); }
        }

        [TestMethod]
        public async Task ChannelsOnlySeeTheirOwnPlayers()
        {
            const string other = "weekly-test-other";
            const ulong otherChannel = 87533;
            try
            {
                Clean(); Seed(5);
                ValorantUsersExtension.InsertRow(new ValorantUsers("Other", "TEST", "na", other, 87534));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(other, otherChannel));
                for (int i = 0; i < 5; i++)
                {
                    DateTime time = Monday.AddDays(-6).AddHours(i);
                    var stats = new MatchStats($"weekly-test-{i}", other, "Ascent", "Competitive", 20, "Jett", 0, 0, 0, 0, 0, 1, 0, 1, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1000, time, false, (byte)0, "Red", (byte)0, true);
                    MatchStatsExtension.InsertRow(stats);
                }
                Assert.AreEqual(0, await Program(Monday).RunDailyReportJobAsync());
                var rows = OutboxExtension.GetAllRows().Where(r => r.Dedupe_key.Contains(":weekly:")).ToList();
                Assert.AreEqual(2, rows.Count);
                var first = rows.Single(r => r.Target_channel_id == Channel);
                var second = rows.Single(r => r.Target_channel_id == otherChannel);
                StringAssert.Contains(first.Payload_json, "Weekly#TEST");
                Assert.IsFalse(first.Payload_json.Contains("Other#TEST"));
                StringAssert.Contains(second.Payload_json, "Other#TEST");
                Assert.IsFalse(second.Payload_json.Contains("Weekly#TEST"));
            }
            finally
            {
                Clean();
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(other, otherChannel));
                ValorantUsersExtension.DeleteRow(other, 87534);
            }
        }

        [TestMethod]
        public async Task RivalryFieldIsRemovedWhenEitherMemberLeaves()
        {
            var notifier = new Mock<IDiscordNotifier>();
            notifier.Setup(n => n.HasLeftGuildAsync(Channel, 2)).ReturnsAsync(true);
            notifier.Setup(n => n.HasLeftGuildAsync(Channel, 1)).ReturnsAsync(false);
            var payload = new OutboxEmbedPayload { Fields = [new() { Name = "Rivalry", Value = "story", DiscordUserId = 1, SecondDiscordUserId = 2 }] };
            Assert.IsNull(await payload.FilterDepartedAsync(Channel, notifier.Object));
        }

        [TestMethod]
        public void SentWeeklyRowRetainedForEightDaysAndPrunedAfterRetention()
        {
            try
            {
                Clean();
                string time = OutboxExtension.FormatUtc(Monday);
                var row = new Outbox(Outbox.KindDailyReport, Channel, "{}", "daily_report:2026-11-23:weekly:87531:p1", Outbox.StatusSent, 1, time, null, time, time);
                Assert.IsTrue(OutboxExtension.InsertRow(row));
                OutboxExtension.PruneSent(Monday.AddDays(8), OutboxDispatcher.DefaultRetention);
                Assert.IsNotNull(OutboxExtension.GetByDedupeKey(row.Dedupe_key));
                OutboxExtension.PruneSent(Monday.AddDays(31), OutboxDispatcher.DefaultRetention);
                Assert.IsNull(OutboxExtension.GetByDedupeKey(row.Dedupe_key));
            }
            finally { Clean(); }
        }
    }
}
