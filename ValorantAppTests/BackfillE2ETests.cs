using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using Microsoft.Data.Sqlite;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Newtonsoft.Json.Linq;
using ValorantApp;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.HenrikJson;
using ValorantApp.Valorant;
using ValorantApp.Valorant.Enums;

namespace ValorantAppTests
{
    [TestClass]
    [DoNotParallelize]
    public class BackfillE2ETests
    {
        private const string Player = "backfill-test-player";
        private const ulong Discord = 12345;
        private static readonly DateTimeOffset Now = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

        private static List<MatchJson> Matches()
        {
            string raw = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse/Matches_11_4_2023.json"));
            var template = JObject.Parse(raw)["data"]![0]!;
            return Enumerable.Range(0, 10).Select(i =>
            {
                var match = template.DeepClone();
                match["metadata"]!["matchid"] = $"backfill-test-{i}";
                match["metadata"]!["mode"] = "Competitive";
                match["metadata"]!["game_start"] = Now.AddHours(-7).ToUnixTimeSeconds();
                match["metadata"]!["game_start_patched"] = "2026-11-23 05:00:00";
                match["players"]!["all_players"]![0]!["puuid"] = Player;
                match["players"]!["all_players"]![0]!["currenttier"] = 15;
                return match.ToObject<MatchJson>()!;
            }).ToList();
        }

        [TestMethod]
        public async Task GapStoresTenSilentlyWithOneHistoryRequestAndDefersJob()
        {
            var matches = Matches();
            foreach (var match in matches)
            {
                var players = match.Players!.All_Players!;
                for (int i = 0; i < players.Length; i++) players[i].Party_Id = i < 2 ? "backfill-party" : $"backfill-solo-{i}";
            }
            long? previous = DailyReportStatusExtension.GetLastSuccess();
            var api = new Mock<IHenrikApi>();
            api.Setup(x => x.Match(It.IsAny<string>(), Player, Modes.Unknown, Maps.Unknown, 10, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HenrikResult<List<MatchJson>>(HenrikStatus.Ok, matches));
            api.Setup(x => x.Match(It.IsAny<string>(), Player, Modes.Unknown, Maps.Unknown, 1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HenrikResult<List<MatchJson>>(HenrikStatus.Ok, []));
            api.Setup(x => x.MmrHistory(It.IsAny<string>(), Player, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HenrikResult<List<MmrHistoryJson>>(HenrikStatus.Ok, []));
            ValorantUsersExtension.InsertRow(new ValorantUsers("Example", "TEST", "na", Player, Discord, last_polled_at: Now.UtcDateTime.AddHours(-1)));
            ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(Player, 12346));
            using var program = new BaseValorantProgram(new RecordingNotifier(), api.Object, NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(Now), true);
            try
            {
                OutboxExtension.DeleteAllRows();
                long last = Now.AddDays(-1).ToUnixTimeSeconds();
                DailyReportStatusExtension.SetLastSuccess(last);
                Assert.AreEqual(0, await program.RunDailyReportJobAsync());
                Assert.AreEqual(last, DailyReportStatusExtension.GetLastSuccess());
                await program.RunPollTickAsync();
                foreach (var match in matches)
                {
                    var stats = MatchStatsExtension.GetRow(match.Metadata!.MatchId!, Player);
                    Assert.IsNotNull(stats);
                    Assert.AreEqual(0, stats.New_Tier ?? 0);
                    Assert.AreEqual("backfill-party", stats.Party_Id);
                    Assert.AreEqual(2, stats.Party_Size);
                }
                Assert.AreEqual(0, OutboxExtension.GetAllRows().Count);
                api.Verify(x => x.Match(It.IsAny<string>(), Player, Modes.Unknown, Maps.Unknown, 10, It.IsAny<CancellationToken>()), Times.Once);
                api.Verify(x => x.MmrHistory(It.IsAny<string>(), Player, It.IsAny<CancellationToken>()), Times.Once);
                await program.RunPollTickAsync();
                var reports = OutboxExtension.GetAllRows();
                Assert.AreEqual(1, reports.Count);
                StringAssert.Contains(reports[0].Payload_json, "RR unknown");
                StringAssert.Contains(reports[0].Payload_json, $"{MemeEmojisEnum.ArrowRight.Id()} {((RankEmojis)15).Id()}");
                StringAssert.Contains(reports[0].Payload_json, "Matches: 10");
                await program.RunPollTickAsync();
                Assert.AreEqual(1, OutboxExtension.GetAllRows().Count);
            }
            finally
            {
                foreach (var match in matches) DevToolsExtension.DeleteMatchEverywhere(match.Metadata!.MatchId!);
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(Player, 12346));
                ValorantUsersExtension.DeleteRow(Player, Discord);
                OutboxExtension.DeleteAllRows();
                RestoreStatus(previous);
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task FreshOrUnpolledUserUsesNormalRequest(bool unpolled)
        {
            var api = new Mock<IHenrikApi>();
            api.Setup(x => x.Match(It.IsAny<string>(), Player, Modes.Unknown, Maps.Unknown, 1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HenrikResult<List<MatchJson>>(HenrikStatus.Ok, []));
            ValorantUsersExtension.InsertRow(new ValorantUsers("Example", "TEST", "na", Player, Discord, last_polled_at: unpolled ? null : Now.UtcDateTime.AddMinutes(-1)));
            using var program = new BaseValorantProgram(new RecordingNotifier(), api.Object, NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(Now), true);
            try
            {
                await program.RunPollTickAsync();
                api.Verify(x => x.Match(It.IsAny<string>(), Player, Modes.Unknown, Maps.Unknown, 1, It.IsAny<CancellationToken>()), Times.Once);
                api.Verify(x => x.MmrHistory(It.IsAny<string>(), Player, It.IsAny<CancellationToken>()), Times.Never);
            }
            finally { ValorantUsersExtension.DeleteRow(Player, Discord); }
        }

        [DataTestMethod]
        [DataRow(false, false, true)]
        [DataRow(true, false, true)]
        [DataRow(false, true, true)]
        [DataRow(false, false, false)]
        public async Task NormalPollAfterGapOnlyPostsMatchesEndingAfterCutoff(bool rateLimited, bool afterCutoff, bool outboxEnabled)
        {
            const string secondPlayer = "backfill-test-second-player";
            var match = Matches()[0];
            match.Players!.All_Players![1].Puuid = secondPlayer;
            if (afterCutoff)
            {
                match.Metadata!.Game_Start = (int)Now.ToUnixTimeSeconds();
                match.Metadata.Game_Start_Patched = Now.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss");
            }
            var api = new Mock<IHenrikApi>();
            api.Setup(x => x.Match(It.IsAny<string>(), Player, Modes.Unknown, Maps.Unknown, 10, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HenrikResult<List<MatchJson>>(HenrikStatus.Ok, afterCutoff ? [] : [match]));
            api.Setup(x => x.Match(It.IsAny<string>(), secondPlayer, Modes.Unknown, Maps.Unknown, 10, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HenrikResult<List<MatchJson>>(rateLimited ? HenrikStatus.RateLimited : HenrikStatus.Ok, rateLimited ? null : []));
            api.Setup(x => x.Match(It.IsAny<string>(), Player, Modes.Unknown, Maps.Unknown, 1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HenrikResult<List<MatchJson>>(HenrikStatus.Ok, [match]));
            api.Setup(x => x.Match(It.IsAny<string>(), secondPlayer, Modes.Unknown, Maps.Unknown, 1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HenrikResult<List<MatchJson>>(HenrikStatus.Ok, []));
            // With the outbox off a ranked match is only stored when its RR is known.
            api.Setup(x => x.MmrHistory(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HenrikResult<List<MmrHistoryJson>>(HenrikStatus.Ok,
                    [new MmrHistoryJson { Match_id = match.Metadata!.MatchId, Currenttier = 15, Mmr_change_to_last_game = 20 }]));
            long? previous = DailyReportStatusExtension.GetLastSuccess();
            var notifier = new RecordingNotifier();
            try
            {
                OutboxExtension.DeleteAllRows();
                DailyReportStatusExtension.SetLastSuccess(Now.ToUnixTimeSeconds());
                ValorantUsersExtension.InsertRow(new ValorantUsers("Example", "TEST", "na", Player, Discord, last_polled_at: Now.UtcDateTime.AddHours(-1)));
                ValorantUsersExtension.InsertRow(new ValorantUsers("Second", "TEST", "na", secondPlayer, Discord, last_polled_at: Now.UtcDateTime.AddHours(-1)));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(Player, 12346));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(secondPlayer, 12346));
                using var program = new BaseValorantProgram(notifier, api.Object, NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(Now), outboxEnabled);
                await program.RunPollTickAsync();
                Assert.IsNull(MatchStatsExtension.GetRow(match.Metadata!.MatchId!, secondPlayer));
                await program.RunPollTickAsync();
                api.Verify(x => x.Match(It.IsAny<string>(), Player, Modes.Unknown, Maps.Unknown, 1, It.IsAny<CancellationToken>()), Times.Once);
                Assert.IsNotNull(MatchStatsExtension.GetRow(match.Metadata.MatchId!, Player));
                Assert.IsNotNull(MatchStatsExtension.GetRow(match.Metadata.MatchId!, secondPlayer));
                if (afterCutoff)
                    Assert.IsTrue(OutboxExtension.GetAllRows().Any(x => x.Kind == Outbox.KindMatchRecap));
                else
                {
                    Assert.AreEqual(0, OutboxExtension.GetAllRows().Count);
                    Assert.AreEqual(0, notifier.Sent.Count);
                }
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(match.Metadata!.MatchId!);
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(Player, 12346));
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(secondPlayer, 12346));
                ValorantUsersExtension.DeleteRow(Player, Discord);
                ValorantUsersExtension.DeleteRow(secondPlayer, Discord);
                OutboxExtension.DeleteAllRows();
                RestoreStatus(previous);
            }
        }

        private static void Sql(string sql)
        {
            using var connection = new SqliteConnection(DbSettings.Sqlite);
            connection.Open();
            using var command = new SqliteCommand(sql, connection);
            command.ExecuteNonQuery();
        }

        private static void RestoreStatus(long? status)
        {
            if (status.HasValue) DailyReportStatusExtension.SetLastSuccess(status.Value);
            else Sql("DELETE FROM daily_report_status");
        }

        private static void SeedMatch(MatchJson match, DateTimeOffset time, MmrHistoryJson? mmr = null)
        {
            match.Metadata!.Game_Start = (int)time.ToUnixTimeSeconds();
            match.Metadata.Game_Start_Patched = time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss");
            MatchesExtension.InsertRow(MatchesExtension.CreateFromJson(match)!);
            MatchStatsExtension.InsertRow(MatchStatsExtension.CreateFromJson(match, mmr, Player)!);
        }

        [TestMethod]
        public async Task JobCatchesUpBeforeBotPollWithoutDuplicateReports()
        {
            var matches = Matches();
            long? previous = DailyReportStatusExtension.GetLastSuccess();
            try
            {
                OutboxExtension.DeleteAllRows();
                ValorantUsersExtension.InsertRow(new ValorantUsers("Example", "TEST", "na", Player, Discord, last_polled_at: Now.UtcDateTime.AddMinutes(-1)));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(Player, 12346));
                SeedMatch(matches[0], Now.AddDays(-1).AddHours(-7));
                SeedMatch(matches[1], Now.AddHours(-7));
                DailyReportStatusExtension.SetLastSuccess(Now.AddDays(-2).ToUnixTimeSeconds());
                using var program = new BaseValorantProgram(new RecordingNotifier(), Mock.Of<IHenrikApi>(), NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(Now), true);
                Assert.AreEqual(0, await program.RunDailyReportJobAsync());
                program.Start(pollInitialDelay: TimeSpan.FromHours(1));
                await program.RunPollTickAsync();
                var reports = OutboxExtension.GetAllRows();
                Assert.AreEqual(2, reports.Count);
                Assert.AreEqual(1, reports.Count(x => x.Dedupe_key.Contains("2026-11-22:daily")));
                Assert.AreEqual(1, reports.Count(x => x.Dedupe_key.Contains("2026-11-23:daily")));
            }
            finally
            {
                foreach (var match in matches.Take(2)) DevToolsExtension.DeleteMatchEverywhere(match.Metadata!.MatchId!);
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(Player, 12346));
                ValorantUsersExtension.DeleteRow(Player, Discord);
                OutboxExtension.DeleteAllRows();
                RestoreStatus(previous);
            }
        }

        [DataTestMethod]
        [DataRow(false, true)]
        [DataRow(false, false)]
        [DataRow(true, true)]
        [DataRow(true, false)]
        public async Task CatchUpRespectsReportAge(bool act, bool inside)
        {
            var boundary = new DateTimeOffset(2024, 1, 9, 11, 0, 0, TimeSpan.Zero); // E7A3 end date
            var now = boundary.AddDays(act ? 7 : 3).AddSeconds(inside ? -1 : 1);
            var match = Matches()[0];
            long? previous = DailyReportStatusExtension.GetLastSuccess();
            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Example", "TEST", "na", Player, Discord));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(Player, 12346));
                SeedMatch(match, boundary.AddHours(-12)); // before the act ends at 00:00 UTC
                DailyReportStatusExtension.SetLastSuccess(boundary.AddHours(-1).ToUnixTimeSeconds());
                using var program = new BaseValorantProgram(new RecordingNotifier(), Mock.Of<IHenrikApi>(), NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(now), true);
                program.Start(pollInitialDelay: TimeSpan.FromHours(1));
                await program.RunPollTickAsync();
                string key = act ? "2024-01-09:act" : "2024-01-09:daily";
                Assert.AreEqual(inside, OutboxExtension.GetAllRows().Any(x => x.Dedupe_key.Contains(key)));
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(match.Metadata!.MatchId!);
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(Player, 12346));
                ValorantUsersExtension.DeleteRow(Player, Discord);
                OutboxExtension.DeleteAllRows();
                RestoreStatus(previous);
            }
        }

        [TestMethod]
        public async Task MixedRrAndRestartDoNotPostAgainToNewChannel()
        {
            var matches = Matches();
            long? previous = DailyReportStatusExtension.GetLastSuccess();
            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Example", "TEST", "na", Player, Discord));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(Player, 12346));
                SeedMatch(matches[0], Now.AddHours(-7), new MmrHistoryJson { Currenttier = 15, Mmr_change_to_last_game = 23 });
                SeedMatch(matches[1], Now.AddHours(-6));
                Sql("UPDATE MatchStats SET rr_change = 99 WHERE match_id = 'backfill-test-1'");
                Sql("UPDATE MatchStats SET current_tier = 18 WHERE match_id = 'backfill-test-1'");
                DailyReportStatusExtension.SetLastSuccess(Now.AddDays(-1).ToUnixTimeSeconds());
                using (var first = new BaseValorantProgram(new RecordingNotifier(), Mock.Of<IHenrikApi>(), NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(Now), true))
                {
                    first.Start(pollInitialDelay: TimeSpan.FromHours(1));
                    await first.RunPollTickAsync();
                    var report = OutboxExtension.GetAllRows().Single();
                    StringAssert.Contains(report.Payload_json, "+23 RR (1 unknown)");
                    StringAssert.Contains(report.Payload_json, $"{MemeEmojisEnum.ArrowRight.Id()} {((RankEmojis)18).Id()}");
                    await first.RunPollTickAsync();
                    Assert.AreEqual(1, OutboxExtension.GetAllRows().Count);
                }
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(Player, 12347));
                using var restarted = new BaseValorantProgram(new RecordingNotifier(), Mock.Of<IHenrikApi>(), NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(Now), true);
                restarted.Start(pollInitialDelay: TimeSpan.FromHours(1));
                await restarted.RunPollTickAsync();
                await restarted.RunPollTickAsync();
                Assert.AreEqual(1, OutboxExtension.GetAllRows().Count);
            }
            finally
            {
                foreach (var match in matches.Take(2)) DevToolsExtension.DeleteMatchEverywhere(match.Metadata!.MatchId!);
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(Player, 12346));
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(Player, 12347));
                ValorantUsersExtension.DeleteRow(Player, Discord);
                OutboxExtension.DeleteAllRows();
                RestoreStatus(previous);
            }
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task BackfillConnectionFailurePreservesCursorButRateLimitAdvances(bool connectionFailure)
        {
            var api = new Mock<IHenrikApi>();
            var request = api.Setup(x => x.Match(It.IsAny<string>(), Player, Modes.Unknown, Maps.Unknown, 10, It.IsAny<CancellationToken>()));
            if (connectionFailure) request.ThrowsAsync(new HttpRequestException(HttpRequestError.ConnectionError));
            else request.ReturnsAsync(new HenrikResult<List<MatchJson>>(HenrikStatus.RateLimited, null));
            var old = Now.UtcDateTime.AddHours(-1);
            long? previous = DailyReportStatusExtension.GetLastSuccess();
            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Example", "TEST", "na", Player, Discord, last_polled_at: old));
                DailyReportStatusExtension.SetLastSuccess(Now.AddDays(-1).ToUnixTimeSeconds());
                using var program = new BaseValorantProgram(new RecordingNotifier(), api.Object, NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(Now), true);
                await program.RunPollTickAsync();
                Assert.AreEqual(connectionFailure ? old : Now.UtcDateTime, ValorantUsersExtension.GetRow(Player)!.Last_polled_at);
                Assert.AreEqual(0, OutboxExtension.GetAllRows().Count);
                api.Verify(x => x.Match(It.IsAny<string>(), Player, Modes.Unknown, Maps.Unknown, 10, It.IsAny<CancellationToken>()), Times.Once);
            }
            finally { ValorantUsersExtension.DeleteRow(Player, Discord); OutboxExtension.DeleteAllRows(); RestoreStatus(previous); }
        }

        [TestMethod]
        public void LastCompetitiveStatsKeepsPlacementAndLegacyRows()
        {
            var matches = Matches();
            try
            {
                SeedMatch(matches[0], Now.AddHours(-2));
                SeedMatch(matches[1], Now.AddHours(-1));
                Sql("UPDATE MatchStats SET current_tier = 0, new_tier = 0 WHERE match_id = 'backfill-test-0'");
                Assert.AreEqual(matches[0].Metadata!.MatchId, MatchStatsExtension.GetLastCompMatchStats(Player)!.Match_id);
                Sql("UPDATE MatchStats SET new_tier = NULL WHERE match_id = 'backfill-test-1'");
                Assert.AreEqual(matches[1].Metadata!.MatchId, MatchStatsExtension.GetLastCompMatchStats(Player)!.Match_id);
            }
            finally { foreach (var match in matches.Take(2)) DevToolsExtension.DeleteMatchEverywhere(match.Metadata!.MatchId!); }
        }
    }
}
