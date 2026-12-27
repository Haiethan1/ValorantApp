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
using ValorantApp.Valorant.Enums;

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
            int newTier = 19,
            string? mode = null, string puuid = EthanPuuid, byte currentTier = 18,
            byte aces = 1, byte kills = 10, byte deaths = 5, byte assists = 2,
            double headshots = 20, double bodyshots = 70, string character = "Skye")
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

            if (mode != null) metadata["mode"] = mode;
            metadata["game_start"] = epoch;
            metadata["game_start_patched"] = gameStartPatched;

            var matchJson = root["data"]![0]!.ToObject<MatchJson>()!;
            var mmr = new MmrHistoryJson { Mmr_change_to_last_game = rrChange, Currenttier = newTier };

            var matches = MatchesExtension.CreateFromJson(matchJson)!;
            var stats = MatchStatsExtension.CreateFromJson(matchJson, mmr, puuid)!;

            if (mode != null)
            {
                stats = new MatchStats(matchId, puuid, matches.Map!, mode, 10, character, rrChange,
                    0, 0, 0, aces, kills, 0, deaths, 0, assists, bodyshots, headshots,
                    0, 0, 0, 0, 0, 0, 0, 0, matches.Game_Length, matchTime, false, currentTier, "Blue", (byte)newTier);
            }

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
            var (unratedMatch, unratedStats, unratedId) = CreateTestMatch(new DateTime(2023, 11, 5, 20, 0, 0, DateTimeKind.Utc), "direct-act-unrated", mode: "Unrated");
            try
            {
                SeedUser();
                MatchesExtension.InsertRow(actMatch); MatchStatsExtension.InsertRow(actStats);
                MatchesExtension.InsertRow(dayMatch); MatchStatsExtension.InsertRow(dayStats);
                MatchesExtension.InsertRow(unratedMatch); MatchStatsExtension.InsertRow(unratedStats);
                var users = new ConcurrentDictionary<string, BaseValorantUser>();
                users[EthanPuuid] = new BaseValorantUser(ValorantUsersExtension.GetRow(EthanPuuid), Mock.Of<IHenrikApi>(), NullLogger<BaseValorantProgram>.Instance);
                var notifier = new RecordingNotifier();
                var reports = CreateReports(new DateTimeOffset(2024, 1, 9, 11, 0, 0, TimeSpan.Zero), false, () => true, () => [], users, notifier);
                await reports.RunDailyCheckAsync();
                Assert.AreEqual(2, notifier.Sent.Count);
                Assert.AreEqual("Daily Report Summary - Page 1", notifier.Sent[0].Embed.Title);
                Assert.AreEqual("Episode 7 Act 3 Report Summary - Page 1", notifier.Sent[1].Embed.Title);
                StringAssert.Contains(notifier.Sent[1].Embed.Fields.Single().Value, "Matches: 2");
            }
            finally { DevToolsExtension.DeleteMatchEverywhere(actId); DevToolsExtension.DeleteMatchEverywhere(dayId); DevToolsExtension.DeleteMatchEverywhere(unratedId); CleanUser(); }
        }

        [TestMethod]
        public async Task MixedModesCountParticipationButKeepRankAndShotsScoped()
        {
            var time = new DateTime(2023, 11, 4, 20, 0, 0, DateTimeKind.Utc);
            var matches = new[]
            {
                CreateTestMatch(time, "modes-comp", mode: "Competitive", character: "Jett"),
                CreateTestMatch(time.AddMinutes(1), "modes-unrated", rrChange: 99, newTier: 27, mode: "Unrated", currentTier: 27, headshots: 40, bodyshots: 50),
                CreateTestMatch(time.AddMinutes(2), "modes-teamdm", rrChange: 99, newTier: 27, mode: "Team Deathmatch", currentTier: 27, headshots: 30, bodyshots: 60),
                CreateTestMatch(time.AddMinutes(3), "modes-dm", rrChange: 99, newTier: 27, mode: "Deathmatch", currentTier: 27, aces: 9, headshots: 0, bodyshots: 0)
            };
            try
            {
                SeedUser();
                foreach (var match in matches) { MatchesExtension.InsertRow(match.Match); MatchStatsExtension.InsertRow(match.Stats); }
                var users = new ConcurrentDictionary<string, BaseValorantUser>();
                users[EthanPuuid] = new BaseValorantUser(ValorantUsersExtension.GetRow(EthanPuuid), Mock.Of<IHenrikApi>(), NullLogger<BaseValorantProgram>.Instance);
                var notifier = new RecordingNotifier();
                var reports = CreateReports(new DateTimeOffset(2023, 11, 5, 11, 0, 0, TimeSpan.Zero), false, () => true, () => [], users, notifier);
                await reports.SendDevReport(1);
                await reports.SendDevReport(1, actReport: true);
                Assert.AreEqual(2, notifier.Sent.Count);
                foreach (var sent in notifier.Sent)
                {
                    var field = sent.Embed.Fields.Single();
                    StringAssert.Contains(field.Name, RankEmojis.Diamond1.Id());
                    StringAssert.Contains(field.Name, RankEmojis.Diamond2.Id());
                    Assert.IsFalse(field.Name.Contains(RankEmojis.Radiant.Id()));
                    StringAssert.Contains(field.Name, "+18 RR");
                    StringAssert.Contains(field.Value, "Matches: 4 | Minutes: 124 | Aces: 2");
                    StringAssert.Contains(field.Value, $"K/D/A: 40/20/8 | Most Played: {Agents.Skye.Id()}");
                    StringAssert.Contains(field.Value, "Headshot: 30% | Bodyshot: 60%");
                    Assert.IsFalse(field.Name.Contains(MemeEmojisEnum.ToeShooter.Id()));
                }
                StringAssert.Contains(notifier.Sent[1].Embed.Title, "Episode 7 Act 3");
            }
            finally
            {
                foreach (var match in matches) DevToolsExtension.DeleteMatchEverywhere(match.MatchId);
                CleanUser();
            }
        }

        [TestMethod]
        public async Task MissingShotDataIsExcludedFromDailyAndActAverages()
        {
            const string secondPuuid = "aaaaaaaa-0000-4000-8000-000000000504";
            var time = new DateTime(2023, 11, 4, 20, 0, 0, DateTimeKind.Utc);
            var matches = new[]
            {
                CreateTestMatch(time, "shots-recorded", mode: "Unrated", headshots: 20, bodyshots: 70),
                CreateTestMatch(time.AddMinutes(1), "shots-missing", mode: "Unrated", headshots: 0, bodyshots: 0),
                CreateTestMatch(time, "shots-only-missing", mode: "Unrated", puuid: secondPuuid, headshots: 0, bodyshots: 0)
            };
            try
            {
                SeedUser(); SeedUser(secondPuuid, "Player02", discordId: 222UL);
                foreach (var match in matches) { MatchesExtension.InsertRow(match.Match); MatchStatsExtension.InsertRow(match.Stats); }
                var users = new ConcurrentDictionary<string, BaseValorantUser>();
                foreach (string puuid in new[] { EthanPuuid, secondPuuid })
                    users[puuid] = new BaseValorantUser(ValorantUsersExtension.GetRow(puuid), Mock.Of<IHenrikApi>(), NullLogger<BaseValorantProgram>.Instance);
                var notifier = new RecordingNotifier();
                var reports = CreateReports(new DateTimeOffset(2023, 11, 5, 11, 0, 0, TimeSpan.Zero), false, () => true, () => [], users, notifier);
                await reports.SendDevReport(1);
                await reports.SendDevReport(1, actReport: true);
                Assert.AreEqual(2, notifier.Sent.Count);
                foreach (var sent in notifier.Sent)
                {
                    var mixed = sent.Embed.Fields.Single(x => x.Name.StartsWith("Player01#"));
                    StringAssert.Contains(mixed.Value, "Headshot: 20% | Bodyshot: 70%");
                    StringAssert.Contains(mixed.Value, "Aces: 2");
                    Assert.IsFalse(mixed.Name.Contains(MemeEmojisEnum.ToeShooter.Id()));
                    var missing = sent.Embed.Fields.Single(x => x.Name.StartsWith("Player02#"));
                    StringAssert.Contains(missing.Value, "Headshot: n/a | Bodyshot: n/a");
                    Assert.IsFalse(missing.Name.Contains(MemeEmojisEnum.ToeShooter.Id()));
                }
            }
            finally
            {
                foreach (var match in matches) DevToolsExtension.DeleteMatchEverywhere(match.MatchId);
                CleanUser(); CleanUser(secondPuuid, 222UL);
            }
        }

        [TestMethod]
        public async Task DeathmatchAndNonCompetitivePlayersAppearWithoutRank()
        {
            const string secondPuuid = "aaaaaaaa-0000-4000-8000-000000000502";
            const string thirdPuuid = "aaaaaaaa-0000-4000-8000-000000000503";
            var time = new DateTime(2023, 11, 4, 20, 0, 0, DateTimeKind.Utc);
            var matches = new[]
            {
                CreateTestMatch(time, "only-dm", mode: "Deathmatch", rrChange: 90, newTier: 27, currentTier: 27, aces: 7),
                CreateTestMatch(time, "normal-comp", mode: "Competitive", puuid: secondPuuid),
                CreateTestMatch(time, "only-swift", mode: "Swiftplay", puuid: thirdPuuid, rrChange: 90, newTier: 27, currentTier: 27)
            };
            try
            {
                SeedUser(); SeedUser(secondPuuid, "Player02", discordId: 222UL); SeedUser(thirdPuuid, "Player03", discordId: 333UL);
                foreach (var match in matches) { MatchesExtension.InsertRow(match.Match); MatchStatsExtension.InsertRow(match.Stats); }
                var users = new ConcurrentDictionary<string, BaseValorantUser>();
                foreach (string puuid in new[] { EthanPuuid, secondPuuid, thirdPuuid })
                    users[puuid] = new BaseValorantUser(ValorantUsersExtension.GetRow(puuid), Mock.Of<IHenrikApi>(), NullLogger<BaseValorantProgram>.Instance);
                var notifier = new RecordingNotifier();
                var reports = CreateReports(new DateTimeOffset(2023, 11, 5, 11, 0, 0, TimeSpan.Zero), false, () => true, () => [], users, notifier);
                await reports.SendDevReport(1);
                var fields = notifier.Sent.Single().Embed.Fields;
                Assert.AreEqual(3, fields.Count());
                var dm = fields.Single(x => x.Name.StartsWith("Player01#"));
                Assert.AreEqual("Player01#NA1", dm.Name);
                StringAssert.Contains(dm.Value, "Matches: 1 | Minutes: 31 | Aces: 0");
                StringAssert.Contains(dm.Value, "K/D/A: 10/5/2");
                StringAssert.Contains(dm.Value, "Headshot: n/a | Bodyshot: n/a");
                var normal = fields.Single(x => x.Name.StartsWith("Player02#"));
                StringAssert.Contains(normal.Name, "+18 RR");
                var swift = fields.Single(x => x.Name.StartsWith("Player03#"));
                Assert.AreEqual("Player03#NA1", swift.Name);
                StringAssert.Contains(swift.Value, "Headshot: 20% | Bodyshot: 70%");
            }
            finally
            {
                foreach (var match in matches) DevToolsExtension.DeleteMatchEverywhere(match.MatchId);
                CleanUser(); CleanUser(secondPuuid, 222UL); CleanUser(thirdPuuid, 333UL);
            }
        }

        [TestMethod]
        public async Task TeamDeathmatchIsExcludedFromShotsAndAcesInDailyAndActReports()
        {
            const string secondPuuid = "aaaaaaaa-0000-4000-8000-000000000505";
            var time = new DateTime(2023, 11, 4, 20, 0, 0, DateTimeKind.Utc);
            var matches = new[]
            {
                CreateTestMatch(time, "teamdm-mixed", mode: "Team Deathmatch", aces: 7, headshots: 80, bodyshots: 10),
                CreateTestMatch(time.AddMinutes(1), "teamdm-normal", mode: "Unrated", aces: 2, headshots: 20, bodyshots: 70),
                CreateTestMatch(time, "teamdm-only", mode: "Team Deathmatch", puuid: secondPuuid, aces: 7, headshots: 80, bodyshots: 10)
            };
            try
            {
                SeedUser(); SeedUser(secondPuuid, "Player02", discordId: 222UL);
                foreach (var match in matches) { MatchesExtension.InsertRow(match.Match); MatchStatsExtension.InsertRow(match.Stats); }
                var users = new ConcurrentDictionary<string, BaseValorantUser>();
                foreach (string puuid in new[] { EthanPuuid, secondPuuid })
                    users[puuid] = new BaseValorantUser(ValorantUsersExtension.GetRow(puuid), Mock.Of<IHenrikApi>(), NullLogger<BaseValorantProgram>.Instance);
                var notifier = new RecordingNotifier();
                var reports = CreateReports(new DateTimeOffset(2023, 11, 5, 11, 0, 0, TimeSpan.Zero), false, () => true, () => [], users, notifier);
                await reports.SendDevReport(1);
                await reports.SendDevReport(1, actReport: true);
                Assert.AreEqual(2, notifier.Sent.Count);
                foreach (var sent in notifier.Sent)
                {
                    var mixed = sent.Embed.Fields.Single(x => x.Name.StartsWith("Player01#"));
                    StringAssert.Contains(mixed.Value, "Matches: 2 | Minutes: 62 | Aces: 2");
                    StringAssert.Contains(mixed.Value, $"K/D/A: 20/10/4 | Most Played: {Agents.Skye.Id()}");
                    StringAssert.Contains(mixed.Value, "Headshot: 20% | Bodyshot: 70%");
                    var only = sent.Embed.Fields.Single(x => x.Name.StartsWith("Player02#"));
                    StringAssert.Contains(only.Value, "Matches: 1 | Minutes: 31 | Aces: 0");
                    StringAssert.Contains(only.Value, "Headshot: n/a | Bodyshot: n/a");
                }
            }
            finally
            {
                foreach (var match in matches) DevToolsExtension.DeleteMatchEverywhere(match.MatchId);
                CleanUser(); CleanUser(secondPuuid, 222UL);
            }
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
