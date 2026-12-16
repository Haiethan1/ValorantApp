using Discord;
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
                if (url.Contains("v3/by-puuid/matches", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(_matchesJson, System.Text.Encoding.UTF8, "application/json")
                    });
                }

                if (url.Contains("v1/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase))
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
                var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
                var factoryMock = new Mock<IHttpClientFactory>();
                factoryMock.Setup(x => x.CreateClient("HenrikApiClient")).Returns(httpClient);

                var notifier = new RecordingNotifier();
                using var program = new BaseValorantProgram(notifier, factoryMock.Object, NullLogger<BaseValorantProgram>.Instance, clock, outboxEnabled: true);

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
    }
}
