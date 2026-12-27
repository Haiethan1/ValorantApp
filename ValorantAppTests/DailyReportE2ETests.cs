using Discord;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Newtonsoft.Json.Linq;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using ValorantApp;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.HenrikJson;
using ValorantApp.Valorant;

namespace ValorantAppTests
{
    /// <summary>
    /// Deterministic end-to-end tests driving BaseValorantProgram through daily report jobs.
    /// Uses temp SQLite DB, RecordingNotifier, and injected FixedTimeProvider.
    /// Note: These tests share static DB state (SQLite connection), so MSTest runs them sequentially.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class DailyReportE2ETests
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

        private static (BaseValorantProgram Program, RecordingNotifier Notifier) CreateProgram(TimeProvider timeProvider, bool outboxEnabled = false)
        {
            var notifier = new RecordingNotifier();
            var program = new BaseValorantProgram(notifier, Mock.Of<ValorantApp.IHenrikApi>(), NullLogger<BaseValorantProgram>.Instance, timeProvider, outboxEnabled);
            return (program, notifier);
        }

        private static void ExecuteSql(string sql)
        {
            using var connection = new SqliteConnection(DbSettings.Sqlite);
            connection.Open();
            using var command = new SqliteCommand(sql, connection);
            command.ExecuteNonQuery();
        }

        private static void ClearDailyReportStatus() => ExecuteSql("DELETE FROM daily_report_status;");

        private static long? ReadLastSuccess(BaseValorantProgram program)
        {
            long? value = null;
            using var listener = new System.Diagnostics.Metrics.MeterListener();
            listener.InstrumentPublished = (i, l) => { if (i.Meter == program.Meter && i.Name == "daily.report.last.success.timestamp") l.EnableMeasurementEvents(i); };
            listener.SetMeasurementEventCallback<long>((_, v, _, _) => value = v);
            listener.Start();
            listener.RecordObservableInstruments();
            return value;
        }

        #endregion

        #region Tests

        [DataTestMethod]
        [DataRow(true, DisplayName = "outbox enabled")]
        [DataRow(false, DisplayName = "outbox disabled")]
        public async Task DailyLoop_AtElevenUtc_UpdatesStatusWithoutQueueingSendingOrRecordingSuccess(bool outboxEnabled)
        {
            var runTime = new DateTimeOffset(2026, 11, 23, 11, 0, 0, TimeSpan.Zero);
            long initialLastSuccess = runTime.AddHours(-1).ToUnixTimeSeconds();
            var clock = new FixedTimeProvider(runTime.AddMilliseconds(-100));
            var (match, stats, matchId) = CreateTestMatch(new DateTime(2026, 11, 23, 5, 0, 0, DateTimeKind.Utc), "daily-loop-no-report");
            BaseValorantProgram? program = null;

            try
            {
                OutboxExtension.DeleteAllRows();
                ClearDailyReportStatus();
                DailyReportStatusExtension.SetLastSuccess(initialLastSuccess);
                SeedUser();
                MatchesExtension.InsertRow(match);
                MatchStatsExtension.InsertRow(stats);

                (program, var notifier) = CreateProgram(clock, outboxEnabled);
                Assert.AreEqual(initialLastSuccess, ReadLastSuccess(program));

                program.Start(pollInitialDelay: TimeSpan.FromHours(1));
                clock.Set(runTime);

                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (notifier.Statuses.Count < 1 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(25);
                }

                Assert.AreEqual(1, notifier.Statuses.Count, "Daily loop should update bot status at 11:00 UTC");

                await Task.Delay(100);

                Assert.AreEqual(0, OutboxExtension.GetAllRows().Count, "Daily loop must not enqueue report rows");
                Assert.AreEqual(0, notifier.Sent.Count, "Daily loop must not send report embeds");
                Assert.AreEqual(initialLastSuccess, ReadLastSuccess(program), "Daily loop must not update last-success timestamp");
            }
            finally
            {
                program?.Dispose();
                OutboxExtension.DeleteAllRows();
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser();
            }
        }

        [TestMethod]
        public async Task DailyReport_MatchInsideWindow_PostsSummaryToChannel()
        {
            // Clock on 2026-11-23 (not an act end date). Window: 2026-11-22 11:00:01 to 2026-11-23 11:00:00 UTC.
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 11, 30, 0, TimeSpan.Zero));
            DateTime matchTime = new(2026, 11, 23, 5, 0, 0, DateTimeKind.Utc);
            var (match, stats, matchId) = CreateTestMatch(matchTime);

            try
            {
                SeedUser();
                MatchesExtension.InsertRow(match);
                MatchStatsExtension.InsertRow(stats);

                var (program, notifier) = CreateProgram(clock);

                await program.RunDailyCheckAsync();

                Assert.AreEqual(1, notifier.Sent.Count, "Exactly one daily report embed should be sent");
                var sent = notifier.Sent[0];
                Assert.AreEqual(TestChannelId, sent.ChannelId);
                Assert.IsNull(sent.Text);

                var embed = sent.Embed;
                Assert.AreEqual("Daily Report Summary - Page 1", embed.Title);
                Assert.AreEqual("Let's see who played today..", embed.Description);
                Assert.AreEqual(Color.DarkBlue, embed.Color);

                Assert.AreEqual(1, embed.Fields.Length);
                Assert.AreEqual("Player01#NA1 <:asc2:1214384834936569898> :arrow_right: <:dia2:1214384335063490620> +18 RR", embed.Fields[0].Name);
                Assert.AreEqual("Matches: 1 | Minutes: 31 | Aces: 0\nK/D/A: 19/15/13 | Most Played: <:skye:1251244001063993366>\nHeadshot: 42.5% | Bodyshot: 52.5%", embed.Fields[0].Value);

                Assert.AreEqual(1, notifier.Statuses.Count);
                Assert.AreEqual("Matches Found 1 | 1 Server", notifier.Statuses[0]);
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser();
            }
        }

        [TestMethod]
        public async Task DailyReport_MatchOutsideWindow_PostsNothing()
        {
            // Clock on 2026-11-23. Window: 2026-11-22 11:00:01 to 2026-11-23 11:00:00 UTC.
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 11, 30, 0, TimeSpan.Zero));
            // Match 1: 1 second before window start (start + 0 s: 11:00:00)
            DateTime beforeStart = new(2026, 11, 22, 11, 0, 0, DateTimeKind.Utc);
            var (match1, stats1, id1) = CreateTestMatch(beforeStart, "outside-before-start");

            // Match 2: 1 second after window end (11:00:01)
            DateTime afterEnd = new(2026, 11, 23, 11, 0, 1, DateTimeKind.Utc);
            var (match2, stats2, id2) = CreateTestMatch(afterEnd, "outside-after-end");

            try
            {
                SeedUser();
                MatchesExtension.InsertRow(match1);
                MatchStatsExtension.InsertRow(stats1);
                MatchesExtension.InsertRow(match2);
                MatchStatsExtension.InsertRow(stats2);

                var (program, notifier) = CreateProgram(clock);

                await program.RunDailyCheckAsync();

                Assert.AreEqual(0, notifier.Sent.Count, "Matches outside the window must not trigger report posts");
                Assert.AreEqual(1, notifier.Statuses.Count, "Status must still be updated even when no report is sent");
                Assert.AreEqual("Matches Found 2 | 1 Server", notifier.Statuses[0]);
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(id1);
                DevToolsExtension.DeleteMatchEverywhere(id2);
                CleanUser();
            }
        }

        [DataTestMethod]
        [DataRow("2026-11-22 11:00:00", false, DisplayName = "start + 0 s (just before window): excluded")]
        [DataRow("2026-11-22 11:00:01", true, DisplayName = "start + 1 s (exact window start): included")]
        [DataRow("2026-11-23 11:00:00", true, DisplayName = "end (exact window end): included")]
        [DataRow("2026-11-23 11:00:01", false, DisplayName = "end + 1 s (just after window): excluded")]
        public async Task DailyReport_WindowBoundaries_ProbesExactSeconds(string matchTimeStr, bool expectIncluded)
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 11, 30, 0, TimeSpan.Zero));
            DateTime matchTime = DateTime.ParseExact(matchTimeStr, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            var (match, stats, matchId) = CreateTestMatch(matchTime, $"boundary-{matchTime:yyyyMMddHHmmss}");

            try
            {
                SeedUser();
                MatchesExtension.InsertRow(match);
                MatchStatsExtension.InsertRow(stats);

                var (program, notifier) = CreateProgram(clock);

                await program.RunDailyCheckAsync();

                Assert.AreEqual(expectIncluded ? 1 : 0, notifier.Sent.Count, $"Match at {matchTimeStr} inclusion mismatch");
                Assert.AreEqual(1, notifier.Statuses.Count);
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser();
            }
        }

        // #291: a match after the act's 00:00 UTC end but before 11:00 is in no act window yet, so the daily report must still run.
        [TestMethod]
        public async Task DailyReport_OnActEndDate_PostsDailyReportThenActReport()
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2024, 1, 9, 11, 0, 0, TimeSpan.Zero));
            var (actMatch, actStats, actId) = CreateTestMatch(new DateTime(2023, 11, 4, 20, 0, 0, DateTimeKind.Utc), "act-and-daily-act-match");
            var (dayMatch, dayStats, dayId) = CreateTestMatch(new DateTime(2024, 1, 9, 5, 0, 0, DateTimeKind.Utc), "act-and-daily-day-match");

            try
            {
                SeedUser();
                MatchesExtension.InsertRow(actMatch);
                MatchStatsExtension.InsertRow(actStats);
                MatchesExtension.InsertRow(dayMatch);
                MatchStatsExtension.InsertRow(dayStats);

                var (program, notifier) = CreateProgram(clock);

                await program.RunDailyCheckAsync();

                Assert.AreEqual(2, notifier.Sent.Count);
                Assert.AreEqual("Daily Report Summary - Page 1", notifier.Sent[0].Embed.Title);
                Assert.AreEqual("Episode 7 Act 3 Report Summary - Page 1", notifier.Sent[1].Embed.Title);
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(actId);
                DevToolsExtension.DeleteMatchEverywhere(dayId);
                CleanUser();
            }
        }

        [TestMethod]
        public async Task DailyReport_OnActEndDate_PostsActReport()
        {
            // E7A3 in EpisodeActInfos: Start 2023-10-31 00:00:00 UTC, End 2024-01-09 00:00:00 UTC
            // On 2024-01-09 11:00:00 UTC, GetEpisodeActInfosForEndDate returns E7A3
            var clock = new FixedTimeProvider(new DateTimeOffset(2024, 1, 9, 11, 0, 0, TimeSpan.Zero));
            DateTime matchTime = new(2023, 11, 4, 20, 0, 0, DateTimeKind.Utc);
            var (match, stats, matchId) = CreateTestMatch(matchTime, "act-report-match");

            try
            {
                SeedUser();
                MatchesExtension.InsertRow(match);
                MatchStatsExtension.InsertRow(stats);

                var (program, notifier) = CreateProgram(clock);

                await program.RunDailyCheckAsync();

                Assert.AreEqual(1, notifier.Sent.Count, "Act end date should trigger an act report embed");
                var sent = notifier.Sent[0];
                Assert.AreEqual(TestChannelId, sent.ChannelId);

                var embed = sent.Embed;
                Assert.AreEqual("Episode 7 Act 3 Report Summary - Page 1", embed.Title);
                Assert.AreEqual("Congratulations on another Episode/Act finished!\nGood luck on the next split!", embed.Description);
                Assert.AreEqual(Color.DarkBlue, embed.Color);

                Assert.AreEqual(1, embed.Fields.Length);
                Assert.AreEqual(1, notifier.Statuses.Count);
                Assert.AreEqual("Matches Found 1 | 1 Server", notifier.Statuses[0]);
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser();
            }
        }

        [TestMethod]
        public async Task DailyReport_OutboxEnabled_EnqueuesOncePerDayAndDispatcherPostsIt()
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 11, 30, 0, TimeSpan.Zero));
            var (match, stats, matchId) = CreateTestMatch(new DateTime(2026, 11, 23, 5, 0, 0, DateTimeKind.Utc));

            try
            {
                OutboxExtension.DeleteAllRows();
                SeedUser();
                MatchesExtension.InsertRow(match);
                MatchStatsExtension.InsertRow(stats);
                var (program, notifier) = CreateProgram(clock, outboxEnabled: true);

                await program.RunDailyReportJobAsync();
                await program.RunDailyReportJobAsync();

                Assert.AreEqual(0, notifier.Sent.Count, "The report must be queued, not posted");
                var rows = OutboxExtension.GetAllRows();
                Assert.AreEqual(1, rows.Count, "A second run on the same day must not queue a duplicate");
                Assert.AreEqual($"daily_report:2026-11-23:daily:{TestChannelId}:p1", rows[0].Dedupe_key);

                await program.RunOutboxDispatchAsync();

                Assert.AreEqual(1, notifier.Sent.Count);
                Assert.AreEqual(TestChannelId, notifier.Sent[0].ChannelId);
                Assert.IsNull(notifier.Sent[0].Text);
                Assert.AreEqual("Daily Report Summary - Page 1", notifier.Sent[0].Embed.Title);
                Assert.AreEqual(Color.DarkBlue, notifier.Sent[0].Embed.Color);
                Assert.AreEqual(1, notifier.Sent[0].Embed.Fields.Length);
            }
            finally
            {
                OutboxExtension.DeleteAllRows();
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser();
            }
        }

        // #274: the CronJob queues both due reports once at 11:00 and dedupe keys prevent duplicates on retry.
        [TestMethod]
        public async Task DailyReportJob_QueuesBothReportsOnceAndNeverPosts()
        {
            // An act end date, so both reports are due.
            var clock = new FixedTimeProvider(new DateTimeOffset(2024, 1, 9, 11, 0, 0, TimeSpan.Zero));
            var (actMatch, actStats, actId) = CreateTestMatch(new DateTime(2023, 11, 4, 20, 0, 0, DateTimeKind.Utc), "job-act-match");
            var (dayMatch, dayStats, dayId) = CreateTestMatch(new DateTime(2024, 1, 9, 5, 0, 0, DateTimeKind.Utc), "job-day-match");

            try
            {
                OutboxExtension.DeleteAllRows();
                SeedUser();
                MatchesExtension.InsertRow(actMatch);
                MatchStatsExtension.InsertRow(actStats);
                MatchesExtension.InsertRow(dayMatch);
                MatchStatsExtension.InsertRow(dayStats);
                var (program, notifier) = CreateProgram(clock, outboxEnabled: true);

                Assert.AreEqual(0, await program.RunDailyReportJobAsync());
                Assert.AreEqual(0, await program.RunDailyReportJobAsync());

                CollectionAssert.AreEquivalent(
                    new[] { $"daily_report:2024-01-09:daily:{TestChannelId}:p1", $"daily_report:2024-01-09:act:{TestChannelId}:p1" },
                    OutboxExtension.GetAllRows().Select(row => row.Dedupe_key).ToArray());
                Assert.AreEqual(0, notifier.Sent.Count);
            }
            finally
            {
                OutboxExtension.DeleteAllRows();
                DevToolsExtension.DeleteMatchEverywhere(actId);
                DevToolsExtension.DeleteMatchEverywhere(dayId);
                CleanUser();
            }
        }

        [DataTestMethod]
        [DataRow(10, true, DisplayName = "before 11:00 UTC")]
        [DataRow(11, false, DisplayName = "outbox disabled")]
        public async Task DailyReportJob_DoesNothingWhenItShouldNotRun(int hour, bool outboxEnabled)
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, hour, 30, 0, TimeSpan.Zero));
            var (match, stats, matchId) = CreateTestMatch(new DateTime(2026, 11, 23, 5, 0, 0, DateTimeKind.Utc));

            try
            {
                OutboxExtension.DeleteAllRows();
                SeedUser();
                MatchesExtension.InsertRow(match);
                MatchStatsExtension.InsertRow(stats);
                var (program, notifier) = CreateProgram(clock, outboxEnabled);

                Assert.AreEqual(0, await program.RunDailyReportJobAsync());

                Assert.AreEqual(0, notifier.Sent.Count);
                Assert.AreEqual(0, OutboxExtension.GetAllRows().Count);
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser();
            }
        }

        [TestMethod]
        public void DailyReportJob_RequiresAnExistingDatabase()
        {
            string missing = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.db");

            Assert.IsFalse(global::ValorantApp.ValorantApp.DatabaseExists($"Data Source={missing};"));
            Assert.IsTrue(global::ValorantApp.ValorantApp.DatabaseExists(DbSettings.Sqlite));
        }

        [TestMethod]
        public async Task DevReport_CanBeRepeatedWithTheOutboxOn()
        {
            var clock = new AdjustableClock(new DateTimeOffset(2026, 11, 25, 20, 0, 0, TimeSpan.Zero));
            var (match, stats, matchId) = CreateTestMatch(new DateTime(2026, 11, 23, 5, 0, 0, DateTimeKind.Utc));

            try
            {
                OutboxExtension.DeleteAllRows();
                SeedUser();
                MatchesExtension.InsertRow(match);
                MatchStatsExtension.InsertRow(stats);
                var (program, _) = CreateProgram(clock, outboxEnabled: true);

                Assert.AreEqual(0, await program.SendDevReport(1), "The match is older than one day");
                Assert.AreEqual(1, await program.SendDevReport(3));
                clock.Now = clock.Now.AddSeconds(1);
                await program.SendDevReport(3);

                Assert.AreEqual(2, OutboxExtension.GetAllRows().Count);
            }
            finally
            {
                OutboxExtension.DeleteAllRows();
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser();
            }
        }

        [TestMethod]
        public async Task DevReport_Act_CoversTheCurrentActAndKeepsItsTitle()
        {
            // Inside E7A3 (2023-10-31 to 2024-01-09), well before its last day.
            var clock = new FixedTimeProvider(new DateTimeOffset(2023, 12, 20, 15, 0, 0, TimeSpan.Zero));
            var (match, stats, matchId) = CreateTestMatch(new DateTime(2023, 11, 4, 20, 0, 0, DateTimeKind.Utc), "dev-act-report-match");

            try
            {
                SeedUser();
                MatchesExtension.InsertRow(match);
                MatchStatsExtension.InsertRow(stats);
                var (program, notifier) = CreateProgram(clock);

                Assert.AreEqual(1, await program.SendDevReport(1, actReport: true), "days is ignored: the match is 46 days old");
                Assert.AreEqual("Episode 7 Act 3 Report Summary - Page 1", notifier.Sent[0].Embed.Title);
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser();
            }
        }

        [TestMethod]
        [DataRow(1, "1 Server")]
        [DataRow(2, "2 Servers")]
        [DataRow(0, "0 Servers")]
        public async Task UpdateDiscordBotConfig_PluralizesServerCount(int guildCount, string expected)
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 11, 30, 0, TimeSpan.Zero));
            var (program, notifier) = CreateProgram(clock);
            notifier.GuildCount = guildCount;

            await program.UpdateDiscordBotConfig();

            Assert.AreEqual(1, notifier.Statuses.Count);
            StringAssert.EndsWith(notifier.Statuses[0], $"| {expected}");
        }

        // #235: alerts use the age of this timestamp (26 h), so it must move only when a run finishes.
        [TestMethod]
        public async Task DailyReportJob_SetsLastSuccessTimestampWhenItFinishes()
        {
            ClearDailyReportStatus();
            var clock = new AdjustableClock(new DateTimeOffset(2026, 11, 23, 8, 0, 0, TimeSpan.Zero));
            var (program, _) = CreateProgram(clock, outboxEnabled: true);
            long Read()
            {
                long value = -1;
                using var listener = new System.Diagnostics.Metrics.MeterListener();
                listener.InstrumentPublished = (i, l) => { if (i.Meter == program.Meter && i.Name == "daily.report.last.success.timestamp") l.EnableMeasurementEvents(i); };
                listener.SetMeasurementEventCallback<long>((_, v, _, _) => value = v);
                listener.Start();
                listener.RecordObservableInstruments();
                return value;
            }

            Assert.AreEqual(clock.GetUtcNow().ToUnixTimeSeconds(), Read(), "Starts at construction, so a restart doesn't look like a missed report");

            clock.Now = clock.Now.AddHours(3.5);
            await program.RunDailyReportJobAsync();

            Assert.AreEqual(clock.Now.ToUnixTimeSeconds(), Read());
        }

        [TestMethod]
        public async Task DailyReport_LastSuccessTimestamp_SurvivesRestart()
        {
            ClearDailyReportStatus();
            var runTime = new DateTimeOffset(2026, 11, 23, 11, 0, 0, TimeSpan.Zero);
            var clock = new AdjustableClock(runTime);
            var (program, _) = CreateProgram(clock, outboxEnabled: true);

            await program.RunDailyReportJobAsync();
            Assert.AreEqual(runTime.ToUnixTimeSeconds(), ReadLastSuccess(program));

            clock.Now = runTime.AddHours(30);
            var (restartedProgram, _) = CreateProgram(clock, outboxEnabled: true);

            Assert.AreEqual(runTime.ToUnixTimeSeconds(), ReadLastSuccess(restartedProgram));
        }

        [TestMethod]
        public async Task DailyReportJob_NoMatches_UpdatesRunningBotGauge()
        {
            ClearDailyReportStatus();
            var startTime = new DateTimeOffset(2026, 11, 22, 11, 30, 0, TimeSpan.Zero);
            var jobTime = startTime.AddHours(24);
            var (runningBot, _) = CreateProgram(new FixedTimeProvider(startTime), outboxEnabled: true);
            Assert.AreEqual(startTime.ToUnixTimeSeconds(), ReadLastSuccess(runningBot));

            var (cronJob, _) = CreateProgram(new FixedTimeProvider(jobTime), outboxEnabled: true);
            Assert.AreEqual(0, await cronJob.RunDailyReportJobAsync());

            Assert.AreEqual(jobTime.ToUnixTimeSeconds(), ReadLastSuccess(runningBot));
        }

        [TestMethod]
        public async Task DailyReport_DevReport_DoesNotMoveLastSuccessTimestamp()
        {
            ClearDailyReportStatus();
            var startTime = new DateTimeOffset(2026, 11, 23, 11, 30, 0, TimeSpan.Zero);
            var clock = new AdjustableClock(startTime);
            var (match, stats, matchId) = CreateTestMatch(new DateTime(2026, 11, 23, 5, 0, 0, DateTimeKind.Utc));

            try
            {
                SeedUser();
                MatchesExtension.InsertRow(match);
                MatchStatsExtension.InsertRow(stats);
                var (program, _) = CreateProgram(clock);

                clock.Now = startTime.AddHours(1);
                Assert.AreEqual(1, await program.SendDevReport(1));

                Assert.AreEqual(startTime.ToUnixTimeSeconds(), ReadLastSuccess(program));
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser();
            }
        }

        [DataTestMethod]
        [DataRow(10, true, DisplayName = "before 11:00 UTC")]
        [DataRow(11, false, DisplayName = "outbox disabled")]
        public async Task DailyReportJob_WhenSkipped_DoesNotMoveLastSuccessTimestamp(int hour, bool outboxEnabled)
        {
            ClearDailyReportStatus();
            var startTime = new DateTimeOffset(2026, 11, 23, 9, 0, 0, TimeSpan.Zero);
            var jobTime = new DateTimeOffset(2026, 11, 23, hour, 30, 0, TimeSpan.Zero);
            var (runningBot, _) = CreateProgram(new FixedTimeProvider(startTime), outboxEnabled: true);

            var (cronJob, _) = CreateProgram(new FixedTimeProvider(jobTime), outboxEnabled);
            Assert.AreEqual(0, await cronJob.RunDailyReportJobAsync());

            Assert.AreEqual(startTime.ToUnixTimeSeconds(), ReadLastSuccess(runningBot));
        }

        [TestMethod]
        public async Task DailyReportJob_ChannelFailure_DoesNotMoveLastSuccessTimestamp()
        {
            ClearDailyReportStatus();
            var startTime = new DateTimeOffset(2026, 11, 23, 11, 0, 0, TimeSpan.Zero);
            var jobTime = startTime.AddMinutes(30);
            var (match, stats, matchId) = CreateTestMatch(new DateTime(2026, 11, 23, 5, 0, 0, DateTimeKind.Utc));

            try
            {
                OutboxExtension.DeleteAllRows();
                SeedUser();
                MatchesExtension.InsertRow(match);
                MatchStatsExtension.InsertRow(stats);
                ExecuteSql($"CREATE TRIGGER tr_test_fail_daily_report BEFORE INSERT ON outbox WHEN NEW.kind = '{Outbox.KindDailyReport}' BEGIN SELECT RAISE(ABORT, 'simulated failure'); END;");

                var (runningBot, _) = CreateProgram(new FixedTimeProvider(startTime), outboxEnabled: true);
                var (cronJob, _) = CreateProgram(new FixedTimeProvider(jobTime), outboxEnabled: true);

                Assert.AreEqual(1, await cronJob.RunDailyReportJobAsync());
                Assert.AreEqual(startTime.ToUnixTimeSeconds(), ReadLastSuccess(runningBot));
            }
            finally
            {
                ExecuteSql("DROP TRIGGER IF EXISTS tr_test_fail_daily_report;");
                OutboxExtension.DeleteAllRows();
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser();
            }
        }

        [TestMethod]
        public async Task DailyReportJob_UserLoadFailed_ReturnsOneAndDoesNotMoveLastSuccessTimestamp()
        {
            ClearDailyReportStatus();
            var startTime = new DateTimeOffset(2026, 11, 23, 11, 0, 0, TimeSpan.Zero);
            var jobTime = startTime.AddMinutes(30);
            var (runningBot, _) = CreateProgram(new FixedTimeProvider(startTime), outboxEnabled: true);

            try
            {
                ExecuteSql("ALTER TABLE ValorantUsers RENAME TO ValorantUsers_bak;");
                var (cronJob, _) = CreateProgram(new FixedTimeProvider(jobTime), outboxEnabled: true);

                Assert.AreEqual(1, await cronJob.RunDailyReportJobAsync());
                Assert.AreEqual(startTime.ToUnixTimeSeconds(), ReadLastSuccess(runningBot));
            }
            finally
            {
                ExecuteSql("ALTER TABLE ValorantUsers_bak RENAME TO ValorantUsers;");
            }
        }

        [TestMethod]
        public void DailyReport_LastSuccessTimestamp_FreshDatabaseSeedsOnceAndKeepsIt()
        {
            ClearDailyReportStatus();
            var firstStart = new DateTimeOffset(2026, 11, 23, 8, 0, 0, TimeSpan.Zero);
            var laterStart = firstStart.AddHours(5);

            var (firstProgram, _) = CreateProgram(new FixedTimeProvider(firstStart));
            Assert.AreEqual(firstStart.ToUnixTimeSeconds(), ReadLastSuccess(firstProgram));

            var (laterProgram, _) = CreateProgram(new FixedTimeProvider(laterStart));
            Assert.AreEqual(firstStart.ToUnixTimeSeconds(), ReadLastSuccess(laterProgram));
            Assert.AreEqual(firstStart.ToUnixTimeSeconds(), ReadLastSuccess(firstProgram));
        }

        private sealed class AdjustableClock(DateTimeOffset now) : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = now;
            public override DateTimeOffset GetUtcNow() => Now;
        }

        #endregion
    }
}
