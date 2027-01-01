using Discord;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.DiscordBot;
using ValorantApp.Valorant;

namespace ValorantAppTests
{
    [TestClass]
    [DoNotParallelize]
    public class OutboxE2ETests
    {
        private const string EthanPuuid = "aaaaaaaa-0000-4000-8000-000000000501";
        private const ulong TestChannelId = 987654321UL;
        private const ulong EthanDiscordId = 111222333UL;

        private sealed class StubHttpMessageHandler : HttpMessageHandler
        {
            private readonly string _matchesJson;
            private readonly string _mmrHistoryJson;

            public StubHttpMessageHandler(string matchesJson, string mmrHistoryJson)
            {
                _matchesJson = matchesJson;
                _mmrHistoryJson = mmrHistoryJson;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string url = request.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(_matchesJson, System.Text.Encoding.UTF8, "application/json")
                    });
                }

                if (url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(_mmrHistoryJson, System.Text.Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{\"status\":404,\"message\":\"Not Found\"}", System.Text.Encoding.UTF8, "application/json")
                });
            }
        }

        private static (string Json, string MatchId) LoadRewrittenMatchFixture(DateTime matchTime)
        {
            string path = File.Exists(Path.Combine("../../../MockJsonResponse", "Matches_11_4_2023.json"))
                ? Path.Combine("../../../MockJsonResponse", "Matches_11_4_2023.json")
                : Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse", "Matches_11_4_2023.json");

            var root = JObject.Parse(File.ReadAllText(path));
            var metadata = root["data"]![0]!["metadata"]!;
            string matchId = metadata["matchid"]!.ToString();
            metadata["game_start"] = new DateTimeOffset(matchTime).ToUnixTimeSeconds();
            metadata["game_start_patched"] = matchTime.ToString("dddd, MMMM d, yyyy h:mm tt", CultureInfo.InvariantCulture);

            return (root.ToString(Newtonsoft.Json.Formatting.None), matchId);
        }

        private static string LoadRewrittenMmrHistoryFixture(string matchId, int newTier, int rrChange)
        {
            string path = File.Exists(Path.Combine("../../../MockJsonResponse", "MmrHistory.json"))
                ? Path.Combine("../../../MockJsonResponse", "MmrHistory.json")
                : Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse", "MmrHistory.json");

            var root = JObject.Parse(File.ReadAllText(path));
            var item = root["data"]![0]!;
            item["match_id"] = matchId;
            item["currenttier"] = newTier;
            item["mmr_change_to_last_game"] = rrChange;

            return root.ToString(Newtonsoft.Json.Formatting.None);
        }

        [TestMethod]
        [DataRow("Team Deathmatch", true, 0)]
        [DataRow("Team Deathmatch", false, 0)]
        [DataRow("Deathmatch", true, 1)]
        [DataRow("Deathmatch", false, 1)]
        public async Task Poller_FiltersOnlyTeamDeathmatchRecaps(string mode, bool outboxEnabled, int expectedRecaps)
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
            DateTime matchTime = new(2026, 11, 23, 11, 30, 0, DateTimeKind.Utc);
            var (matchesJson, matchId) = LoadRewrittenMatchFixture(matchTime);
            var root = JObject.Parse(matchesJson);
            root["data"]![0]!["metadata"]!["mode"] = mode;
            matchesJson = root.ToString(Newtonsoft.Json.Formatting.None);
            string mmrHistoryJson = LoadRewrittenMmrHistoryFixture(matchId, newTier: 22, rrChange: 0);

            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Player01", "NA1", "na", EthanPuuid, EthanDiscordId));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));

                var httpClient = new HttpClient(new LegacyWireHandler(new StubHttpMessageHandler(matchesJson, mmrHistoryJson))) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
                var henrikApi = new ValorantApp.HenrikApi(httpClient, NullLogger<BaseValorantProgram>.Instance);
                var notifier = new RecordingNotifier();
                using var program = new BaseValorantProgram(notifier, henrikApi, NullLogger<BaseValorantProgram>.Instance, clock, outboxEnabled: outboxEnabled);

                await program.RunPollTickAsync();

                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(matchId, EthanPuuid));
                Assert.AreEqual(outboxEnabled ? expectedRecaps : 0, OutboxExtension.GetAllRows().Count(r => r.Kind == Outbox.KindMatchRecap));
                await program.RunOutboxDispatchAsync();
                Assert.AreEqual(expectedRecaps, notifier.Sent.Count);
            }
            finally
            {
                OutboxExtension.DeleteAllRows();
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));
                ValorantUsersExtension.DeleteRow(EthanPuuid, EthanDiscordId);
            }
        }

        [TestMethod]
        public async Task PollerToOutboxToDispatcher_SendsRecapAndRankChangeViaRecordingNotifier()
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
            DateTime matchTime = new(2026, 11, 23, 11, 30, 0, DateTimeKind.Utc);
            var (matchesJson, matchId) = LoadRewrittenMatchFixture(matchTime);
            // Matches_11_4_2023.json has CurrentTier = 22; newTier = 23 triggers a promotion rank_change too.
            string mmrHistoryJson = LoadRewrittenMmrHistoryFixture(matchId, newTier: 23, rrChange: 21);

            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Player01", "NA1", "na", EthanPuuid, EthanDiscordId));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));

                var handler = new StubHttpMessageHandler(matchesJson, mmrHistoryJson);
                var httpClient = new HttpClient(new LegacyWireHandler(handler)) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
                var henrikApi = new ValorantApp.HenrikApi(httpClient, NullLogger<BaseValorantProgram>.Instance);

                var notifier = new RecordingNotifier();
                using var program = new BaseValorantProgram(notifier, henrikApi, NullLogger<BaseValorantProgram>.Instance, clock, outboxEnabled: true);

                var gauges = new Dictionary<string, double>();
                using var listener = new MeterListener();
                listener.InstrumentPublished = (i, l) => { if (i.Meter == program.Meter) l.EnableMeasurementEvents(i); };
                listener.SetMeasurementEventCallback<long>((i, v, _, _) => gauges[i.Name] = v);
                listener.SetMeasurementEventCallback<double>((i, v, _, _) => gauges[i.Name] = v);
                listener.Start();

                // 1. Poller writes outbox rows instead of calling Discord directly.
                await program.RunPollTickAsync();

                Assert.AreEqual(0, notifier.Sent.Count, "Poller must not call IDiscordNotifier directly when Outbox:Enabled is true");
                List<Outbox> pendingRows = OutboxExtension.GetAllRows();
                Assert.AreEqual(2, pendingRows.Count, "Expected match_recap and rank_change outbox rows");
                Assert.IsTrue(pendingRows.All(r => r.Status == Outbox.StatusPending));
                CollectionAssert.AreEquivalent(new[] { Outbox.KindMatchRecap, Outbox.KindRankChange }, pendingRows.Select(r => r.Kind).ToArray());

                listener.RecordObservableInstruments();
                Assert.AreEqual(2, gauges["outbox.pending.count"]);
                Assert.IsTrue(gauges["outbox.pending.oldest.age"] >= 0);

                // 2. Dispatcher claims and sends via RecordingNotifier.
                int attempted = await program.RunOutboxDispatchAsync();
                Assert.AreEqual(2, attempted);
                Assert.AreEqual(2, notifier.Sent.Count);

                Assert.IsTrue(notifier.Sent.Any(s => s.Embed.Title == "Competitive - Lotus" && s.ChannelId == TestChannelId && s.Text == $"<@{EthanDiscordId}>"));
                Assert.IsTrue(notifier.Sent.Any(s => s.Embed.Title!.StartsWith("Player01#TAG01") && s.ChannelId == TestChannelId && s.Text == $"<@{EthanDiscordId}>"));

                List<Outbox> sentRows = OutboxExtension.GetAllRows();
                Assert.IsTrue(sentRows.All(r => r.Status == Outbox.StatusSent && r.Sent_at != null));

                listener.RecordObservableInstruments();
                Assert.AreEqual(0, gauges["outbox.pending.count"]);

                // 3. Re-running dispatcher or poller does not duplicate.
                Assert.AreEqual(0, await program.RunOutboxDispatchAsync());
                await program.RunPollTickAsync();
                Assert.AreEqual(0, await program.RunOutboxDispatchAsync());
                Assert.AreEqual(2, notifier.Sent.Count);
            }
            finally
            {
                OutboxExtension.DeleteAllRows();
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));
                ValorantUsersExtension.DeleteRow(EthanPuuid, EthanDiscordId);
            }
        }

        [TestMethod]
        public async Task OutboxDisabled_TakesDirectPathUnchanged_AndWritesNoOutboxRows()
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
            DateTime matchTime = new(2026, 11, 23, 11, 30, 0, DateTimeKind.Utc);
            var (matchesJson, matchId) = LoadRewrittenMatchFixture(matchTime);
            string mmrHistoryJson = LoadRewrittenMmrHistoryFixture(matchId, newTier: 23, rrChange: 21);

            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Player01", "NA1", "na", EthanPuuid, EthanDiscordId));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));

                var handler = new StubHttpMessageHandler(matchesJson, mmrHistoryJson);
                var httpClient = new HttpClient(new LegacyWireHandler(handler)) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
                var henrikApi = new ValorantApp.HenrikApi(httpClient, NullLogger<BaseValorantProgram>.Instance);

                var notifier = new RecordingNotifier();
                using var program = new BaseValorantProgram(notifier, henrikApi, NullLogger<BaseValorantProgram>.Instance, clock, outboxEnabled: false);

                var publishedInstruments = new List<string>();
                using var listener = new MeterListener();
                listener.InstrumentPublished = (i, l) =>
                {
                    if (i.Meter == program.Meter)
                    {
                        publishedInstruments.Add(i.Name);
                        l.EnableMeasurementEvents(i);
                    }
                };
                listener.Start();

                await program.RunPollTickAsync();

                Assert.AreEqual(2, notifier.Sent.Count, "Direct path must post recap and rank change immediately");
                Assert.AreEqual(0, OutboxExtension.GetAllRows().Count, "Direct path must not write any outbox rows");
                Assert.IsFalse(publishedInstruments.Contains("outbox.pending.count"), "Pending gauge must not be registered when Outbox:Enabled is false");
                Assert.IsFalse(publishedInstruments.Contains("outbox.pending.oldest.age"), "Pending age gauge must not be registered when Outbox:Enabled is false");
            }
            finally
            {
                OutboxExtension.DeleteAllRows();
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));
                ValorantUsersExtension.DeleteRow(EthanPuuid, EthanDiscordId);
            }
        }

        [TestMethod]
        public async Task OutboxEmbeds_MatchDirectBuilder_AndDoNotUseAuthorFooterOrTimestamp()
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
            DateTime matchTime = new(2026, 11, 23, 11, 30, 0, DateTimeKind.Utc);
            var (matchesJson, matchId) = LoadRewrittenMatchFixture(matchTime);
            string mmrHistoryJson = LoadRewrittenMmrHistoryFixture(matchId, newTier: 23, rrChange: 21);

            var directNotifier = new RecordingNotifier();
            var outboxNotifier = new RecordingNotifier();

            // 1. Capture direct-path embeds
            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Player01", "NA1", "na", EthanPuuid, EthanDiscordId));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));
                var httpClient = new HttpClient(new LegacyWireHandler(new StubHttpMessageHandler(matchesJson, mmrHistoryJson))) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
                var henrikApi = new ValorantApp.HenrikApi(httpClient, NullLogger<BaseValorantProgram>.Instance);
                using var directProgram = new BaseValorantProgram(directNotifier, henrikApi, NullLogger<BaseValorantProgram>.Instance, clock, outboxEnabled: false);
                await directProgram.RunPollTickAsync();
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));
                ValorantUsersExtension.DeleteRow(EthanPuuid, EthanDiscordId);
            }

            // 2. Capture outbox-path embeds
            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Player01", "NA1", "na", EthanPuuid, EthanDiscordId));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));
                var httpClient = new HttpClient(new LegacyWireHandler(new StubHttpMessageHandler(matchesJson, mmrHistoryJson))) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
                var henrikApi = new ValorantApp.HenrikApi(httpClient, NullLogger<BaseValorantProgram>.Instance);
                using var outboxProgram = new BaseValorantProgram(outboxNotifier, henrikApi, NullLogger<BaseValorantProgram>.Instance, clock, outboxEnabled: true);
                await outboxProgram.RunPollTickAsync();
                await outboxProgram.RunOutboxDispatchAsync();
            }
            finally
            {
                OutboxExtension.DeleteAllRows();
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));
                ValorantUsersExtension.DeleteRow(EthanPuuid, EthanDiscordId);
            }

            Assert.AreEqual(2, directNotifier.Sent.Count);
            Assert.AreEqual(directNotifier.Sent.Count, outboxNotifier.Sent.Count);
            for (int i = 0; i < directNotifier.Sent.Count; i++)
            {
                var d = directNotifier.Sent[i];
                var o = outboxNotifier.Sent[i];
                Assert.IsNull(d.Embed.Author, "Direct embed started using Author; update OutboxEmbedPayload");
                Assert.IsNull(d.Embed.Footer, "Direct embed started using Footer; update OutboxEmbedPayload");
                Assert.IsNull(d.Embed.Timestamp, "Direct embed started using Timestamp; update OutboxEmbedPayload");
                Assert.AreEqual(d.ChannelId, o.ChannelId);
                Assert.AreEqual(d.Text, o.Text);
                Assert.AreEqual(d.Embed.Title, o.Embed.Title);
                Assert.AreEqual(d.Embed.Description, o.Embed.Description);
                Assert.AreEqual(d.Embed.Url, o.Embed.Url);
                Assert.AreEqual(d.Embed.Color, o.Embed.Color);
                Assert.AreEqual(d.Embed.Thumbnail?.Url, o.Embed.Thumbnail?.Url);
                Assert.AreEqual(d.Embed.Fields.Length, o.Embed.Fields.Length);
                for (int f = 0; f < d.Embed.Fields.Length; f++)
                {
                    Assert.AreEqual(d.Embed.Fields[f].Name, o.Embed.Fields[f].Name);
                    Assert.AreEqual(d.Embed.Fields[f].Value, o.Embed.Fields[f].Value);
                    Assert.AreEqual(d.Embed.Fields[f].Inline, o.Embed.Fields[f].Inline);
                }
            }
        }

        [TestMethod]
        public async Task Poller_InsertThrowsForOneChannel_StillQueuesOtherChannelsAndUpdatesRank()
        {
            const ulong failingChannelId = 111111111UL;
            const ulong healthyChannelId = 222222222UL;
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
            DateTime matchTime = new(2026, 11, 23, 11, 30, 0, DateTimeKind.Utc);
            var (matchesJson, matchId) = LoadRewrittenMatchFixture(matchTime);
            string mmrHistoryJson = LoadRewrittenMmrHistoryFixture(matchId, newTier: 23, rrChange: 21);

            using (var conn = new SqliteConnection(DbSettings.Sqlite))
            {
                conn.Open();
                using var cmd = new SqliteCommand(
                    $"CREATE TRIGGER tr_test_fail_channel BEFORE INSERT ON outbox WHEN NEW.target_channel_id = {failingChannelId} AND NEW.kind = '{Outbox.KindMatchRecap}' BEGIN SELECT RAISE(ABORT, 'simulated insert failure'); END;",
                    conn);
                cmd.ExecuteNonQuery();
            }

            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Player01", "NA1", "na", EthanPuuid, EthanDiscordId));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(EthanPuuid, failingChannelId));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(EthanPuuid, healthyChannelId));

                var httpClient = new HttpClient(new LegacyWireHandler(new StubHttpMessageHandler(matchesJson, mmrHistoryJson))) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
                var henrikApi = new ValorantApp.HenrikApi(httpClient, NullLogger<BaseValorantProgram>.Instance);

                var notifier = new RecordingNotifier();
                using var program = new BaseValorantProgram(notifier, henrikApi, NullLogger<BaseValorantProgram>.Instance, clock, outboxEnabled: true);

                await program.RunPollTickAsync();

                List<Outbox> rows = OutboxExtension.GetAllRows();
                Assert.IsTrue(rows.Any(r => r.Kind == Outbox.KindMatchRecap && r.Target_channel_id == healthyChannelId), "Healthy channel recap must still be queued");
                Assert.IsFalse(rows.Any(r => r.Kind == Outbox.KindMatchRecap && r.Target_channel_id == failingChannelId), "Failing channel recap must not be queued");
                Assert.IsTrue(rows.Any(r => r.Kind == Outbox.KindRankChange), "Rank change update must still run after one channel's recap insert fails");
            }
            finally
            {
                using (var conn = new SqliteConnection(DbSettings.Sqlite))
                {
                    conn.Open();
                    using var cmd = new SqliteCommand("DROP TRIGGER IF EXISTS tr_test_fail_channel;", conn);
                    cmd.ExecuteNonQuery();
                }
                OutboxExtension.DeleteAllRows();
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(EthanPuuid, failingChannelId));
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(EthanPuuid, healthyChannelId));
                ValorantUsersExtension.DeleteRow(EthanPuuid, EthanDiscordId);
            }
        }

        [TestMethod]
        public async Task Poller_SecondPlayerInSameMatchLaterTick_QueuesSeparateRecap()
        {
            const string secondPuuid = "aaaaaaaa-0000-4000-8000-000000000502";
            const ulong secondDiscordId = 444555666UL;
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
            DateTime matchTime = new(2026, 11, 23, 11, 30, 0, DateTimeKind.Utc);
            var (rawMatchesJson, matchId) = LoadRewrittenMatchFixture(matchTime);

            // Ensure secondPuuid is also in the match's players list
            var root = JObject.Parse(rawMatchesJson);
            root["data"]![0]!["players"]!["all_players"]![1]!["puuid"] = secondPuuid;
            string matchesJson = root.ToString(Newtonsoft.Json.Formatting.None);
            string mmrHistoryJson = LoadRewrittenMmrHistoryFixture(matchId, newTier: 22, rrChange: 18);

            try
            {
                // Tick 1: only Ethan is tracked
                ValorantUsersExtension.InsertRow(new ValorantUsers("Player01", "NA1", "na", EthanPuuid, EthanDiscordId));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));

                var httpClient = new HttpClient(new LegacyWireHandler(new StubHttpMessageHandler(matchesJson, mmrHistoryJson))) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
                var henrikApi = new ValorantApp.HenrikApi(httpClient, NullLogger<BaseValorantProgram>.Instance);

                var notifier = new RecordingNotifier();
                using var program = new BaseValorantProgram(notifier, henrikApi, NullLogger<BaseValorantProgram>.Instance, clock, outboxEnabled: true);

                await program.RunPollTickAsync();
                Assert.AreEqual(1, OutboxExtension.GetAllRows().Count(r => r.Kind == Outbox.KindMatchRecap));

                // Tick 2: second tracked player is added and their CheckMatch succeeds for the same match
                ValorantUsersExtension.InsertRow(new ValorantUsers("Player02", "NA1", "na", secondPuuid, secondDiscordId));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(secondPuuid, TestChannelId));
                await program.ReloadFromDB();

                await program.RunPollTickAsync();

                List<Outbox> recaps = OutboxExtension.GetAllRows().Where(r => r.Kind == Outbox.KindMatchRecap).ToList();
                Assert.AreEqual(2, recaps.Count, "Second tracked player in a later tick must get their own recap row");
                Assert.AreNotEqual(recaps[0].Dedupe_key, recaps[1].Dedupe_key);
                Assert.IsFalse(recaps[0].Dedupe_key.Contains(EthanPuuid) || recaps[1].Dedupe_key.Contains(secondPuuid), "Dedupe key must not contain raw PUUIDs");
            }
            finally
            {
                OutboxExtension.DeleteAllRows();
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(secondPuuid, TestChannelId));
                ValorantUsersExtension.DeleteRow(EthanPuuid, EthanDiscordId);
                ValorantUsersExtension.DeleteRow(secondPuuid, secondDiscordId);
            }
        }

        [TestMethod]
        public async Task PollerAndDispatcher_AcrossSimulatedRestart_DoesNotDuplicateSentAndReclaimsStuckSending()
        {
            string originalSqlite = DbSettings.Sqlite;
            string restartDbPath = Path.Combine(Path.GetTempPath(), $"valorantapp-outbox-restart-{Guid.NewGuid():N}.db");

            DateTime t0 = new(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);
            var clock1 = new FixedTimeProvider(new DateTimeOffset(t0));
            DateTime matchTime = new(2026, 11, 23, 11, 30, 0, DateTimeKind.Utc);
            var (matchesJson, matchId) = LoadRewrittenMatchFixture(matchTime);
            string mmrHistoryJson = LoadRewrittenMmrHistoryFixture(matchId, newTier: 22, rrChange: 18);

            try
            {
                DbSettings.Sqlite = $"Data Source={restartDbPath}";
                Assert.IsTrue(ITable.CreateTables(DbSettings.Sqlite));

                ValorantUsersExtension.InsertRow(new ValorantUsers("Player01", "NA1", "na", EthanPuuid, EthanDiscordId));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));

                var henrikApi1 = new ValorantApp.HenrikApi(new HttpClient(new LegacyWireHandler(new StubHttpMessageHandler(matchesJson, mmrHistoryJson))) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") }, NullLogger<BaseValorantProgram>.Instance);

                // (a) Process 1: poll, enqueue, dispatch -> sent
                var notifier1 = new RecordingNotifier();
                using (var program1 = new BaseValorantProgram(notifier1, henrikApi1, NullLogger<BaseValorantProgram>.Instance, clock1, outboxEnabled: true))
                {
                    await program1.RunPollTickAsync();
                    Assert.AreEqual(1, await program1.RunOutboxDispatchAsync());
                    Assert.AreEqual(1, notifier1.Sent.Count);
                }

                List<Outbox> afterFirstDispatch = OutboxExtension.GetAllRows();
                Assert.AreEqual(1, afterFirstDispatch.Count);
                Assert.AreEqual(Outbox.StatusSent, afterFirstDispatch[0].Status, "Process 1 must mark match 1 outbox row as sent");

                // Delete ONLY MatchStats for this user so the restarted poller re-processes the match and hits outbox ON CONFLICT(dedupe_key).
                using (var conn = new SqliteConnection(DbSettings.Sqlite))
                {
                    conn.Open();
                    using var cmd = new SqliteCommand("DELETE FROM MatchStats WHERE match_id = @matchId AND val_puuid = @puuid;", conn);
                    cmd.Parameters.AddWithValue("@matchId", matchId);
                    cmd.Parameters.AddWithValue("@puuid", EthanPuuid);
                    Assert.AreEqual(1, cmd.ExecuteNonQuery());
                }

                // Simulated restart: new program/dispatcher instance on the same SQLite file
                var notifier2 = new RecordingNotifier();
                var henrikApi2 = new ValorantApp.HenrikApi(new HttpClient(new LegacyWireHandler(new StubHttpMessageHandler(matchesJson, mmrHistoryJson))) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") }, NullLogger<BaseValorantProgram>.Instance);

                using (var program2 = new BaseValorantProgram(notifier2, henrikApi2, NullLogger<BaseValorantProgram>.Instance, clock1, outboxEnabled: true))
                {
                    await program2.RunPollTickAsync();
                    Assert.AreEqual(0, await program2.RunOutboxDispatchAsync());
                    Assert.AreEqual(0, notifier2.Sent.Count, "Restarted process must not re-post an already sent match");
                    List<Outbox> afterRestart = OutboxExtension.GetAllRows();
                    Assert.AreEqual(1, afterRestart.Count, "Dedupe must prevent a second outbox row after restart");
                    Assert.AreEqual(afterFirstDispatch[0].Dedupe_key, afterRestart[0].Dedupe_key);
                }

                // (b) Queue a second match, claim it (simulating a crash mid-send before MarkSent), then restart after lease timeout
                const string matchId2 = "restart-crash-match-002";
                var root2 = JObject.Parse(matchesJson);
                root2["data"]![0]!["metadata"]!["matchid"] = matchId2;
                string matchesJson2 = root2.ToString(Newtonsoft.Json.Formatting.None);
                string mmrHistoryJson2 = LoadRewrittenMmrHistoryFixture(matchId2, newTier: 22, rrChange: 15);

                var henrikApi3 = new ValorantApp.HenrikApi(new HttpClient(new LegacyWireHandler(new StubHttpMessageHandler(matchesJson2, mmrHistoryJson2))) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") }, NullLogger<BaseValorantProgram>.Instance);

                using (var program3 = new BaseValorantProgram(new RecordingNotifier(), henrikApi3, NullLogger<BaseValorantProgram>.Instance, clock1, outboxEnabled: true))
                {
                    await program3.RunPollTickAsync();
                    Outbox? claimed = OutboxExtension.ClaimNextDueRow(t0, OutboxDispatcher.DefaultLeaseTimeout, OutboxDispatcher.DefaultMaxAttempts);
                    Assert.IsNotNull(claimed);
                    Assert.AreEqual(Outbox.StatusSending, claimed.Status);
                    // Process 'dies' here while row is in 'sending' before MarkSent runs.
                }

                // Restart after the 5-minute lease expires; delivery is at-least-once (if the crash happened after Discord
                // accepted the message, one duplicate is possible), so we only assert the reclaim sends and ends 'sent'.
                var clockAfterLease = new FixedTimeProvider(new DateTimeOffset(t0.Add(OutboxDispatcher.DefaultLeaseTimeout).AddSeconds(1)));
                var notifier4 = new RecordingNotifier();
                using (var program4 = new BaseValorantProgram(notifier4, henrikApi3, NullLogger<BaseValorantProgram>.Instance, clockAfterLease, outboxEnabled: true))
                {
                    Assert.AreEqual(1, await program4.RunOutboxDispatchAsync());
                    Assert.AreEqual(1, notifier4.Sent.Count, "Reclaimed row must be posted once by the restarted dispatcher");
                }

                Outbox? finalRow = OutboxExtension.GetAllRows().SingleOrDefault(r => r.Dedupe_key.Contains(matchId2));
                Assert.IsNotNull(finalRow);
                Assert.AreEqual(Outbox.StatusSent, finalRow.Status);
            }
            finally
            {
                DbSettings.Sqlite = originalSqlite;
                SqliteConnection.ClearAllPools();
                try { if (File.Exists(restartDbPath)) File.Delete(restartDbPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        [TestMethod]
        public async Task OutboxPath_RecordsRecapDelayFromMatchEnd_AndInitializesOutboxOutcomes()
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
            // Matches_11_4_2023.json has game_length = 1871s; starting at 11:25:00Z ends at 11:56:11Z (229s before 12:00:00Z).
            DateTime matchTime = new(2026, 11, 23, 11, 25, 0, DateTimeKind.Utc);
            var (matchesJson, matchId) = LoadRewrittenMatchFixture(matchTime);
            string mmrHistoryJson = LoadRewrittenMmrHistoryFixture(matchId, newTier: 23, rrChange: 21);

            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Player01", "NA1", "na", EthanPuuid, EthanDiscordId));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));

                var handler = new StubHttpMessageHandler(matchesJson, mmrHistoryJson);
                var httpClient = new HttpClient(new LegacyWireHandler(handler)) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
                var henrikApi = new ValorantApp.HenrikApi(httpClient, NullLogger<BaseValorantProgram>.Instance);

                var initializedOutcomes = new List<(string Outcome, long Value)>();
                var recapDelays = new List<double>();
                using var listener = new MeterListener();
                listener.InstrumentPublished = (i, l) =>
                {
                    if (i.Meter.Name == "ValorantApp" && (i.Name == "outbox.sends" || i.Name == "match.recap.delay"))
                    {
                        l.EnableMeasurementEvents(i);
                    }
                };
                listener.SetMeasurementEventCallback<long>((i, v, tags, _) =>
                {
                    if (i.Name != "outbox.sends") return;
                    foreach (var t in tags)
                    {
                        if (t.Key == "outcome") initializedOutcomes.Add(((string)t.Value!, v));
                    }
                });
                listener.SetMeasurementEventCallback<double>((i, v, _, _) =>
                {
                    if (i.Name == "match.recap.delay") recapDelays.Add(v);
                });
                listener.Start();

                using var program = new BaseValorantProgram(new RecordingNotifier(), henrikApi, NullLogger<BaseValorantProgram>.Instance, clock, outboxEnabled: true);
                global::ValorantApp.ValorantApp.InitializeMetrics(program);

                CollectionAssert.IsSubsetOf(
                    new[] { ("sent", 0L), ("retry", 0L), ("dead", 0L) },
                    initializedOutcomes);

                using var stream = new MemoryStream();
                await Prometheus.Metrics.DefaultRegistry.CollectAndExportAsTextAsync(stream);
                string scrape = System.Text.Encoding.UTF8.GetString(stream.ToArray());
                StringAssert.Contains(scrape, "valorantapp_outbox_sends{outcome=\"retry\"} 0");
                StringAssert.Contains(scrape, "valorantapp_outbox_sends{outcome=\"dead\"} 0");

                await program.RunPollTickAsync();
                Assert.AreEqual(0, recapDelays.Count, "Delay must be recorded when posted to Discord, not when enqueued");

                int attempted = await program.RunOutboxDispatchAsync();
                Assert.AreEqual(2, attempted);
                Assert.AreEqual(1, recapDelays.Count, "Only match_recap (not rank_change) should record match.recap.delay");
                Assert.AreEqual(229.0, recapDelays[0], 0.001);
            }
            finally
            {
                OutboxExtension.DeleteAllRows();
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));
                ValorantUsersExtension.DeleteRow(EthanPuuid, EthanDiscordId);
            }
        }
    }
}
