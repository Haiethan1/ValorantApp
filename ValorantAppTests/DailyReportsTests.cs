using Discord;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ValorantApp;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.HenrikJson;
using ValorantApp.Valorant;

namespace ValorantAppTests
{
    [TestClass]
    [DoNotParallelize]
    public class DailyReportsTests
    {
        private const string EthanPuuid = "aaaaaaaa-0000-4000-8000-000000000501";
        private const ulong TestChannelId = 987654321UL;
        private const ulong EthanDiscordId = 111222333UL;

        #region Helpers

        private static (Matches Match, MatchStats Stats, string MatchId) CreateTestMatch(
            DateTime matchTime,
            string? customMatchId = null,
            int rrChange = 18,
            int newTier = 19)
        {
            string path = File.Exists(Path.Combine("../../../MockJsonResponse", "Matches_11_4_2023.json"))
                ? Path.Combine("../../../MockJsonResponse", "Matches_11_4_2023.json")
                : Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse", "Matches_11_4_2023.json");

            string raw = File.ReadAllText(path);
            var root = JObject.Parse(raw);
            var metadata = root["data"]![0]!["metadata"]!;
            string matchId = customMatchId ?? metadata["matchid"]!.ToString();
            if (customMatchId != null)
            {
                metadata["matchid"] = customMatchId;
            }

            long epoch = new DateTimeOffset(matchTime).ToUnixTimeSeconds();
            // Format with seconds so second-level boundary tests are preserved by DateTime.TryParse
            string gameStartPatched = matchTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

            metadata["game_start"] = epoch;
            metadata["game_start_patched"] = gameStartPatched;

            var matchJson = root["data"]![0]!.ToObject<MatchJson>()!;
            var mmr = new MmrHistoryJson { Mmr_change_to_last_game = rrChange, Currenttier = newTier };

            var matches = MatchesExtension.CreateFromJson(matchJson)!;
            var stats = MatchStatsExtension.CreateFromJson(matchJson, mmr, EthanPuuid)!;

            return (matches, stats, matchId);
        }

        private static void SeedUser(string puuid = EthanPuuid, string username = "Player01", string tag = "NA1", string affinity = "na", ulong discordId = EthanDiscordId, ulong channelId = TestChannelId)
        {
            ValorantUsersExtension.InsertRow(new ValorantUsers(username, tag, affinity, puuid, discordId));
            ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuid, channelId));
        }

        private static void CleanUser(string puuid = EthanPuuid, ulong discordId = EthanDiscordId, ulong channelId = TestChannelId)
        {
            ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(puuid, channelId));
            ValorantUsersExtension.DeleteRow(puuid, discordId);
        }

        #endregion

        private static DailyReports CreateReports(DateTimeOffset now, bool outbox, Func<bool> loaded, Func<List<ValorantUsers>> gaps,
            ConcurrentDictionary<string, BaseValorantUser>? users = null, RecordingNotifier? notifier = null)
        {
            var meter = new Meter("daily-reports-tests");
            return new DailyReports(notifier ?? new RecordingNotifier(), NullLogger<BaseValorantProgram>.Instance,
                new FixedTimeProvider(now), outbox, meter.CreateCounter<long>("failures"),
                () => users ?? new ConcurrentDictionary<string, BaseValorantUser>(), loaded, gaps, () => Task.CompletedTask);
        }

        private static void ExecuteSql(string sql)
        {
            using var connection = new SqliteConnection(DbSettings.Sqlite);
            connection.Open();
            using var command = new SqliteCommand(sql, connection);
            command.ExecuteNonQuery();
        }

        private static void RestoreStatus(long? previous)
        {
            ExecuteSql("DELETE FROM daily_report_status;");
            if (previous.HasValue) DailyReportStatusExtension.SetLastSuccess(previous.Value);
        }

        [TestMethod]
        public async Task JobGuardsEvaluateInOrderAndReadCurrentState()
        {
            var now = new DateTimeOffset(2026, 11, 23, 11, 30, 0, TimeSpan.Zero);
            int calls = 0;
            bool loaded = false;
            List<ValorantUsers> Gaps() { calls++; return [new ValorantUsers("Player", "NA1", "na", "gap", 1)]; }
            Assert.AreEqual(0, await CreateReports(now, false, () => throw new Exception(), Gaps).RunDailyReportJobAsync());
            Assert.AreEqual(0, await CreateReports(now.AddHours(-1), true, () => throw new Exception(), Gaps).RunDailyReportJobAsync());
            var reports = CreateReports(now, true, () => loaded, Gaps);
            Assert.AreEqual(1, await reports.RunDailyReportJobAsync());
            Assert.AreEqual(0, calls);
            int before = OutboxExtension.GetAllRows().Count;
            loaded = true;
            Assert.AreEqual(0, await reports.RunDailyReportJobAsync());
            Assert.AreEqual(1, calls);
            Assert.AreEqual(before, OutboxExtension.GetAllRows().Count);
        }

        [TestMethod]
        public void PagesSplitAtTwentyFieldsAndAtLengthLimit()
        {
            var fields = Enumerable.Range(0, 21).Select(i => new EmbedFieldBuilder().WithName($"field{i}").WithValue("value"));
            var pages = DailyReports.BuildReportPages("title", "description", fields);
            Assert.AreEqual(2, pages.Count);
            Assert.AreEqual(20, pages[0].Fields.Count);
            Assert.AreEqual(1, pages[1].Fields.Count);
            var longFields = Enumerable.Range(0, 7).Select(i => new EmbedFieldBuilder().WithName($"field{i}").WithValue(new string('x', 1000)));
            Assert.AreEqual(2, DailyReports.BuildReportPages("title", "description", longFields).Count);
        }

        [TestMethod]
        public async Task ActEndSendsDailyAndActReports()
        {
            var (actMatch, actStats, actId) = CreateTestMatch(new DateTime(2023, 11, 4, 20, 0, 0, DateTimeKind.Utc), "direct-act-match");
            var (dayMatch, dayStats, dayId) = CreateTestMatch(new DateTime(2024, 1, 9, 5, 0, 0, DateTimeKind.Utc), "direct-day-match");
            try
            {
                SeedUser();
                MatchesExtension.InsertRow(actMatch); MatchStatsExtension.InsertRow(actStats);
                MatchesExtension.InsertRow(dayMatch); MatchStatsExtension.InsertRow(dayStats);
                var users = new ConcurrentDictionary<string, BaseValorantUser>();
                users[EthanPuuid] = new BaseValorantUser(ValorantUsersExtension.GetRow(EthanPuuid), Mock.Of<IHenrikApi>(), NullLogger<BaseValorantProgram>.Instance);
                var notifier = new RecordingNotifier();
                var reports = CreateReports(new DateTimeOffset(2024, 1, 9, 11, 0, 0, TimeSpan.Zero), false, () => true, () => [], users, notifier);
                await reports.RunDailyCheckAsync();
                Assert.AreEqual(2, notifier.Sent.Count);
                Assert.AreEqual("Daily Report Summary - Page 1", notifier.Sent[0].Embed.Title);
                Assert.AreEqual("Episode 7 Act 3 Report Summary - Page 1", notifier.Sent[1].Embed.Title);
            }
            finally { DevToolsExtension.DeleteMatchEverywhere(actId); DevToolsExtension.DeleteMatchEverywhere(dayId); CleanUser(); }
        }

        [TestMethod]
        public async Task CatchUpFailureKeepsDueAndDoesNotAdvanceSuccess()
        {
            var now = new DateTimeOffset(2026, 11, 23, 11, 30, 0, TimeSpan.Zero);
            long previous = now.AddDays(-1).ToUnixTimeSeconds();
            long? saved = DailyReportStatusExtension.GetLastSuccess();
            var (match, stats, matchId) = CreateTestMatch(new DateTime(2026, 11, 23, 5, 0, 0, DateTimeKind.Utc), "direct-catchup-match");
            try
            {
                SeedUser(); MatchesExtension.InsertRow(match); MatchStatsExtension.InsertRow(stats);
                DailyReportStatusExtension.SetLastSuccess(previous);
                ExecuteSql("CREATE TRIGGER tr_direct_report_failure BEFORE INSERT ON outbox WHEN NEW.kind = 'daily_report' BEGIN SELECT RAISE(ABORT, 'simulated failure'); END;");
                var users = new ConcurrentDictionary<string, BaseValorantUser>();
                users[EthanPuuid] = new BaseValorantUser(ValorantUsersExtension.GetRow(EthanPuuid), Mock.Of<IHenrikApi>(), NullLogger<BaseValorantProgram>.Instance);
                var reports = CreateReports(now, true, () => true, () => [], users);
                reports.CatchUpDue = true;
                await reports.CatchUpReportsAsync(CancellationToken.None);
                Assert.IsTrue(reports.CatchUpDue);
                Assert.AreEqual(previous, DailyReportStatusExtension.GetLastSuccess());
            }
            finally
            {
                ExecuteSql("DROP TRIGGER IF EXISTS tr_direct_report_failure;");
                RestoreStatus(saved); DevToolsExtension.DeleteMatchEverywhere(matchId); CleanUser();
            }
        }
    }
}
