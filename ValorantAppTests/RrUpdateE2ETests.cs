using Discord;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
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
    public class RrUpdateE2ETests
    {
        private const string Player1Puuid = "aaaaaaaa-0000-4000-8000-000000000501";
        private const string Player2Puuid = "aaaaaaaa-0000-4000-8000-000000000542";
        private const ulong Player1Discord = 210001UL;
        private const ulong Player2Discord = 210002UL;
        private const ulong Channel1 = 220001UL;
        private const ulong Channel2 = 220002UL;
        private const string DefaultMatchId = "bbbbbbbb-0000-4000-8000-000000000511";

        private sealed class MutableTimeProvider : TimeProvider
        {
            private DateTimeOffset _utcNow;
            public MutableTimeProvider(DateTimeOffset initial) => _utcNow = initial;
            public override DateTimeOffset GetUtcNow() => _utcNow;
            public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
        }

        private sealed class RouterHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
        {
            public List<string> MmrCalls { get; } = new();
            private readonly object _lock = new();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string url = request.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase))
                {
                    lock (_lock)
                    {
                        MmrCalls.Add(url);
                    }
                }
                return respond(request, cancellationToken);
            }

            public int MmrCallCount(string? puuid = null)
            {
                lock (_lock)
                {
                    return puuid == null ? MmrCalls.Count : MmrCalls.Count(u => u.Contains(puuid, StringComparison.OrdinalIgnoreCase));
                }
            }
        }

        private static string FixturePath(string name) =>
            File.Exists(Path.Combine("../../../MockJsonResponse", name))
                ? Path.Combine("../../../MockJsonResponse", name)
                : Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse", name);

        private static string LoadCompMatch(DateTime matchTime, string mode = "Competitive", string matchId = DefaultMatchId, int? player1Tier = null, int? player2Tier = null)
        {
            var root = JObject.Parse(File.ReadAllText(FixturePath("Matches_11_4_2023.json")));
            var match = root["data"]![0]!;
            var metadata = match["metadata"]!;
            metadata["matchid"] = matchId;
            metadata["mode"] = mode;
            metadata["game_start"] = new DateTimeOffset(matchTime).ToUnixTimeSeconds();
            metadata["game_start_patched"] = matchTime.ToString("dddd, MMMM d, yyyy h:mm tt", CultureInfo.InvariantCulture);

            foreach (var p in match["players"]!["all_players"]!)
            {
                string? id = p["puuid"]?.ToString();
                if (id == Player1Puuid && player1Tier.HasValue) p["currenttier"] = player1Tier.Value;
                if (id == Player2Puuid && player2Tier.HasValue) p["currenttier"] = player2Tier.Value;
            }

            return root.ToString(Newtonsoft.Json.Formatting.None);
        }

        private static string LoadMmrHistory(string matchId, int newTier, int rrChange)
        {
            var root = JObject.Parse(File.ReadAllText(FixturePath("MmrHistory.json")));
            var item = root["data"]![0]!;
            item["match_id"] = matchId;
            item["currenttier"] = newTier;
            item["mmr_change_to_last_game"] = rrChange;
            return root.ToString(Newtonsoft.Json.Formatting.None);
        }

        private static HttpResponseMessage JsonOk(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

        private static HttpResponseMessage NotFound() =>
            new(HttpStatusCode.NotFound) { Content = new StringContent("{\"status\":404,\"message\":\"Not Found\"}", System.Text.Encoding.UTF8, "application/json") };

        private static BaseValorantProgram CreateProgram(RouterHttpHandler handler, RecordingNotifier notifier, TimeProvider clock, bool outboxEnabled = true, ILogger<BaseValorantProgram>? logger = null)
        {
            var client = new HttpClient(new LegacyWireHandler(handler)) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
            var api = new ValorantApp.HenrikApi(client, NullLogger<BaseValorantProgram>.Instance);
            return new BaseValorantProgram(notifier, api, logger ?? NullLogger<BaseValorantProgram>.Instance, clock, outboxEnabled: outboxEnabled);
        }

        private static void SeedUser(string puuid, string name, ulong discordId, params ulong[] channels)
        {
            ValorantUsersExtension.InsertRow(new ValorantUsers(name, "NA1", "na", puuid, discordId));
            foreach (ulong ch in channels)
            {
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuid, ch));
            }
        }

        private static void CleanAll(string matchId = DefaultMatchId)
        {
            OutboxExtension.DeleteAllRows();
            DevToolsExtension.DeleteMatchEverywhere(matchId);
            foreach (ulong ch in new[] { Channel1, Channel2 })
            {
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(Player1Puuid, ch));
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(Player2Puuid, ch));
            }
            ValorantUsersExtension.DeleteRow(Player1Puuid, Player1Discord);
            ValorantUsersExtension.DeleteRow(Player2Puuid, Player2Discord);
        }

        [TestMethod]
        public async Task PendingThenNumber_TwoChannels_PostsPendingThenEditsOncePerChannel()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            string matchJson = LoadCompMatch(clock.GetUtcNow().UtcDateTime.AddMinutes(-20));
            bool mmrReady = false;
            string mmrJson = LoadMmrHistory(DefaultMatchId, newTier: 22, rrChange: 21);

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1, Channel2);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(JsonOk(matchJson));
                if (url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(mmrReady ? JsonOk(mmrJson) : NotFound());
                return Task.FromResult(NotFound());
            });
            var notifier = new RecordingNotifier();
            using var program = CreateProgram(handler, notifier, clock);

            try
            {
                await program.RunPollTickAsync();
                Assert.AreEqual(1, handler.MmrCallCount(Player1Puuid));

                MatchStats storedPending = MatchStatsExtension.GetRow(DefaultMatchId, Player1Puuid)!;
                Assert.AreEqual(0, storedPending.Rr_change);
                Assert.AreEqual((byte)0, storedPending.New_Tier);

                await program.RunOutboxDispatchAsync();
                Assert.AreEqual(2, notifier.Sent.Count);
                Assert.IsTrue(notifier.Sent.All(s => s.Text == $"<@{Player1Discord}>"));
                Assert.IsTrue(notifier.Sent.All(s => s.Embed.Fields[0].Value.EndsWith("RR: ⏳ pending")));
                Assert.AreEqual(0, notifier.Edits.Count);

                mmrReady = true;
                clock.Advance(OutboxDispatcher.RrUpdateFirstDelay);
                await program.RunOutboxDispatchAsync();

                Assert.AreEqual(2, handler.MmrCallCount(Player1Puuid));
                Assert.AreEqual(2, notifier.Edits.Count);
                Assert.IsTrue(notifier.Edits.All(e => e.Embed.Fields[0].Value.EndsWith("RR: 21")));
                CollectionAssert.AreEquivalent(new[] { Channel1, Channel2 }, notifier.Edits.Select(e => e.ChannelId).ToArray());
                Assert.IsTrue(notifier.Sent.All(s => s.Text == $"<@{Player1Discord}>"));

                MatchStats storedFinal = MatchStatsExtension.GetRow(DefaultMatchId, Player1Puuid)!;
                Assert.AreEqual(21, storedFinal.Rr_change);
                Assert.AreEqual((byte)22, storedFinal.New_Tier);

                Outbox rrRow = OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRrUpdate);
                Assert.AreEqual(Outbox.StatusSent, rrRow.Status);
            }
            finally
            {
                CleanAll();
            }
        }

        [TestMethod]
        public async Task UnavailableAt32Minutes_ThenLateRr_EditsOnceToUnavailableThenNumberAndQueuesOneRankNotice()
        {
            DateTime start = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(start));
            string matchJson = LoadCompMatch(start.AddMinutes(-20));
            bool mmrReady = false;
            string mmrJson = LoadMmrHistory(DefaultMatchId, newTier: 23, rrChange: 24);

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(JsonOk(matchJson));
                if (url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(mmrReady ? JsonOk(mmrJson) : NotFound());
                return Task.FromResult(NotFound());
            });
            var notifier = new RecordingNotifier();
            using var program = CreateProgram(handler, notifier, clock);

            try
            {
                await program.RunPollTickAsync();
                await program.RunOutboxDispatchAsync();
                Assert.AreEqual(1, notifier.Sent.Count);
                Assert.IsTrue(notifier.Sent[0].Embed.Fields[0].Value.EndsWith("RR: ⏳ pending"));

                // Run attempts 1..7 (before 32 min): no edits yet.
                for (int i = 0; i < 7; i++)
                {
                    Outbox rr = OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRrUpdate);
                    DateTime due = DateTime.Parse(rr.Next_attempt_at).ToUniversalTime();
                    clock.Advance(due - clock.GetUtcNow().UtcDateTime);
                    await program.RunOutboxDispatchAsync();
                }
                Assert.AreEqual(0, notifier.Edits.Count);

                // Attempt 8 at 32 min: edited once to unavailable.
                Outbox rr8 = OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRrUpdate);
                DateTime due8 = DateTime.Parse(rr8.Next_attempt_at).ToUniversalTime();
                Assert.AreEqual(start.AddMinutes(32), due8);
                clock.Advance(due8 - clock.GetUtcNow().UtcDateTime);
                await program.RunOutboxDispatchAsync();

                Assert.AreEqual(1, notifier.Edits.Count);
                Assert.IsTrue(notifier.Edits[0].Embed.Fields[0].Value.EndsWith("RR: unavailable"));

                // Hourly attempts 9 & 10 cause no further edits.
                for (int i = 0; i < 2; i++)
                {
                    Outbox rr = OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRrUpdate);
                    clock.Advance(DateTime.Parse(rr.Next_attempt_at).ToUniversalTime() - clock.GetUtcNow().UtcDateTime);
                    await program.RunOutboxDispatchAsync();
                }
                Assert.AreEqual(1, notifier.Edits.Count);

                // Late RR arrives: edits to number and queues exactly one rank notice.
                mmrReady = true;
                Outbox rrLate = OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRrUpdate);
                clock.Advance(DateTime.Parse(rrLate.Next_attempt_at).ToUniversalTime() - clock.GetUtcNow().UtcDateTime);
                await program.RunOutboxDispatchAsync();

                Assert.AreEqual(2, notifier.Edits.Count);
                Assert.IsTrue(notifier.Edits[1].Embed.Fields[0].Value.EndsWith("RR: 24"));
                Assert.AreEqual(1, OutboxExtension.GetAllRows().Count(r => r.Kind == Outbox.KindRankChange));
                Assert.AreEqual(Outbox.StatusSent, OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRrUpdate).Status);
            }
            finally
            {
                CleanAll();
            }
        }

        [TestMethod]
        public async Task NeverArrives_GivesUpAt24Hours_NoFurtherCalls()
        {
            DateTime start = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(start));
            string matchJson = LoadCompMatch(start.AddMinutes(-20));

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                return Task.FromResult(url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase) ? JsonOk(matchJson) : NotFound());
            });
            var notifier = new RecordingNotifier();
            using var program = CreateProgram(handler, notifier, clock);

            try
            {
                await program.RunPollTickAsync();
                await program.RunOutboxDispatchAsync();

                while (true)
                {
                    Outbox rr = OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRrUpdate);
                    if (rr.Status == Outbox.StatusDead)
                    {
                        Assert.AreEqual(start.AddHours(24), clock.GetUtcNow().UtcDateTime);
                        break;
                    }
                    clock.Advance(DateTime.Parse(rr.Next_attempt_at).ToUniversalTime() - clock.GetUtcNow().UtcDateTime);
                    await program.RunOutboxDispatchAsync();
                }

                int callsAtDeath = handler.MmrCallCount();
                clock.Advance(TimeSpan.FromHours(24));
                Assert.AreEqual(0, await program.RunOutboxDispatchAsync());
                Assert.AreEqual(callsAtDeath, handler.MmrCallCount());
            }
            finally
            {
                CleanAll();
            }
        }

        [TestMethod]
        public async Task RrArrivesBeforeRecapSent_UpdatesPayloadAndPostsNumberWithoutEdit()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            string matchJson = LoadCompMatch(clock.GetUtcNow().UtcDateTime.AddMinutes(-20));
            bool mmrReady = false;
            string mmrJson = LoadMmrHistory(DefaultMatchId, newTier: 22, rrChange: 17);

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(JsonOk(matchJson));
                if (url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(mmrReady ? JsonOk(mmrJson) : NotFound());
                return Task.FromResult(NotFound());
            });
            var notifier = new RecordingNotifier();
            using var program = CreateProgram(handler, notifier, clock);

            try
            {
                await program.RunPollTickAsync();

                // Simulate the recap's first send failing so it stays pending past rr_update's first due time.
                Outbox recap = OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindMatchRecap);
                Outbox claimed = OutboxExtension.ClaimNextDueRow(clock.GetUtcNow().UtcDateTime, OutboxDispatcher.DefaultLeaseTimeout, OutboxDispatcher.DefaultMaxAttempts)!;
                Assert.AreEqual(recap.Id, claimed.Id);
                Assert.IsTrue(OutboxExtension.MarkRetry(claimed.Id, claimed.Attempts, clock.GetUtcNow().UtcDateTime.AddMinutes(1), "transient"));

                mmrReady = true;
                clock.Advance(OutboxDispatcher.RrUpdateFirstDelay);
                await program.RunOutboxDispatchAsync();

                Assert.AreEqual(0, notifier.Sent.Count);
                Assert.AreEqual(0, notifier.Edits.Count);
                OutboxEmbedPayload updatedPayload = OutboxEmbedPayload.FromJson(OutboxExtension.GetByDedupeKey(recap.Dedupe_key)!.Payload_json)!;
                Assert.IsTrue(updatedPayload.Fields[0].Value.EndsWith("RR: 17"));

                clock.Advance(TimeSpan.FromMinutes(1));
                await program.RunOutboxDispatchAsync();
                Assert.AreEqual(1, notifier.Sent.Count);
                Assert.IsTrue(notifier.Sent[0].Embed.Fields[0].Value.EndsWith("RR: 17"));
                Assert.AreEqual(0, notifier.Edits.Count);
            }
            finally
            {
                CleanAll();
            }
        }

        [TestMethod]
        public async Task DeletedMessage_OnEditReturnsFalse_StillSavesStatsQueuesNoticeAndFinishesRow()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            string matchJson = LoadCompMatch(clock.GetUtcNow().UtcDateTime.AddMinutes(-20));
            bool mmrReady = false;
            string mmrJson = LoadMmrHistory(DefaultMatchId, newTier: 23, rrChange: 25);

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(JsonOk(matchJson));
                if (url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(mmrReady ? JsonOk(mmrJson) : NotFound());
                return Task.FromResult(NotFound());
            });
            var notifier = new RecordingNotifier { OnEdit = (_, _, _) => Task.FromResult(false) };
            using var program = CreateProgram(handler, notifier, clock);

            try
            {
                await program.RunPollTickAsync();
                await program.RunOutboxDispatchAsync();

                mmrReady = true;
                clock.Advance(OutboxDispatcher.RrUpdateFirstDelay);
                await program.RunOutboxDispatchAsync();

                MatchStats stored = MatchStatsExtension.GetRow(DefaultMatchId, Player1Puuid)!;
                Assert.AreEqual(25, stored.Rr_change);
                Assert.AreEqual((byte)23, stored.New_Tier);
                Assert.AreEqual(1, OutboxExtension.GetAllRows().Count(r => r.Kind == Outbox.KindRankChange));
                Assert.AreEqual(Outbox.StatusSent, OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRrUpdate).Status);
            }
            finally
            {
                CleanAll();
            }
        }

        [TestMethod]
        public async Task StatsAlreadySavedBeforeDispatch_QueuesRankNoticeWithoutMmrCall()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            string matchJson = LoadCompMatch(clock.GetUtcNow().UtcDateTime.AddMinutes(-20));

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                return Task.FromResult(url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase) ? JsonOk(matchJson) : NotFound());
            });
            var notifier = new RecordingNotifier();
            using var program = CreateProgram(handler, notifier, clock);

            try
            {
                await program.RunPollTickAsync();
                await program.RunOutboxDispatchAsync();
                int mmrCallsAfterPoll = handler.MmrCallCount();

                // Simulate crash after saving stats and before queuing rank notice.
                MatchStatsExtension.UpdateRrAndTier(DefaultMatchId, Player1Puuid, 23, 23);

                clock.Advance(OutboxDispatcher.RrUpdateFirstDelay);
                await program.RunOutboxDispatchAsync();

                Assert.AreEqual(mmrCallsAfterPoll, handler.MmrCallCount());
                Assert.AreEqual(1, OutboxExtension.GetAllRows().Count(r => r.Kind == Outbox.KindRankChange));
                Assert.AreEqual(1, notifier.Edits.Count);
                Assert.IsTrue(notifier.Edits[0].Embed.Fields[0].Value.EndsWith("RR: 23"));
                Assert.AreEqual(Outbox.StatusSent, OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRrUpdate).Status);
            }
            finally
            {
                CleanAll();
            }
        }

        [TestMethod]
        public async Task OneChannelEditThrowsOnce_RetriesWithoutNewMmrCallAndDoesNotEditOtherChannelTwice()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            string matchJson = LoadCompMatch(clock.GetUtcNow().UtcDateTime.AddMinutes(-20));
            bool mmrReady = false;
            string mmrJson = LoadMmrHistory(DefaultMatchId, newTier: 23, rrChange: 19);
            var logger = new ListLogger();

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1, Channel2);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(JsonOk(matchJson));
                if (url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(mmrReady ? JsonOk(mmrJson) : NotFound());
                return Task.FromResult(NotFound());
            });
            bool throwOnce = true;
            var notifier = new RecordingNotifier
            {
                OnEdit = (ch, _, _) =>
                {
                    if (ch == Channel1 && throwOnce)
                    {
                        throwOnce = false;
                        throw new InvalidOperationException("transient edit error");
                    }
                    return Task.FromResult(true);
                }
            };
            using var program = CreateProgram(handler, notifier, clock, logger: logger);

            try
            {
                await program.RunPollTickAsync();
                await program.RunOutboxDispatchAsync();

                mmrReady = true;
                clock.Advance(OutboxDispatcher.RrUpdateFirstDelay);
                await program.RunOutboxDispatchAsync();

                int mmrCallsAfterFirstRr = handler.MmrCallCount();
                Assert.AreEqual(1, notifier.Edits.Count(e => e.ChannelId == Channel2));
                Assert.AreEqual(0, notifier.Edits.Count(e => e.ChannelId == Channel1));
                Outbox rr = OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRrUpdate);
                Assert.AreEqual(Outbox.StatusPending, rr.Status);

                clock.Advance(DateTime.Parse(rr.Next_attempt_at).ToUniversalTime() - clock.GetUtcNow().UtcDateTime);
                await program.RunOutboxDispatchAsync();

                Assert.AreEqual(mmrCallsAfterFirstRr, handler.MmrCallCount());
                Assert.AreEqual(1, notifier.Edits.Count(e => e.ChannelId == Channel1));
                Assert.AreEqual(1, notifier.Edits.Count(e => e.ChannelId == Channel2));
                Assert.AreEqual(2, OutboxExtension.GetAllRows().Count(r => r.Kind == Outbox.KindRankChange));
                Assert.AreEqual(1, logger.Lines.Count(l => l.Contains("PreviousTier =")), "The retry must not build the rank notice again");
                Assert.AreEqual(Outbox.StatusSent, OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRrUpdate).Status);
            }
            finally
            {
                CleanAll();
            }
        }

        [DataTestMethod]
        [DataRow("http500")]
        [DataRow("timeout")]
        [DataRow("malformed")]
        public async Task OneOfTwoPlayersMmrThrows_SavesBothRowsAndEditsOnlyPendingLine(string failureMode)
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            string matchJson = LoadCompMatch(clock.GetUtcNow().UtcDateTime.AddMinutes(-20));
            string mmrP1 = LoadMmrHistory(DefaultMatchId, newTier: 22, rrChange: 18);
            string mmrP2 = LoadMmrHistory(DefaultMatchId, newTier: 16, rrChange: 14);
            bool failP2 = true;

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            SeedUser(Player2Puuid, "Player42", Player2Discord, Channel1);

            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(JsonOk(matchJson));
                if (url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase))
                {
                    if (url.Contains(Player1Puuid, StringComparison.OrdinalIgnoreCase)) return Task.FromResult(JsonOk(mmrP1));
                    if (failP2)
                    {
                        return failureMode switch
                        {
                            "http500" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("server error") }),
                            "timeout" => Task.FromException<HttpResponseMessage>(new TaskCanceledException("simulated timeout")),
                            _ => Task.FromResult(JsonOk("{not-valid-json")),
                        };
                    }
                    return Task.FromResult(JsonOk(mmrP2));
                }
                return Task.FromResult(NotFound());
            });
            var notifier = new RecordingNotifier();
            using var program = CreateProgram(handler, notifier, clock);

            try
            {
                await program.RunPollTickAsync();
                Assert.IsNotNull(MatchStatsExtension.GetRow(DefaultMatchId, Player1Puuid));
                Assert.IsNotNull(MatchStatsExtension.GetRow(DefaultMatchId, Player2Puuid));
                Assert.AreEqual(18, MatchStatsExtension.GetRow(DefaultMatchId, Player1Puuid)!.Rr_change);
                Assert.AreEqual(0, MatchStatsExtension.GetRow(DefaultMatchId, Player2Puuid)!.Rr_change);

                await program.RunOutboxDispatchAsync();
                Assert.AreEqual(1, notifier.Sent.Count);
                Assert.IsTrue(notifier.Sent[0].Embed.Fields[0].Value.EndsWith("RR: 18"));
                Assert.IsTrue(notifier.Sent[0].Embed.Fields[1].Value.EndsWith("RR: ⏳ pending"));

                failP2 = false;
                clock.Advance(OutboxDispatcher.RrUpdateFirstDelay);
                await program.RunOutboxDispatchAsync();

                Assert.AreEqual(1, notifier.Edits.Count);
                Assert.IsTrue(notifier.Edits[0].Embed.Fields[0].Value.EndsWith("RR: 18"));
                Assert.IsTrue(notifier.Edits[0].Embed.Fields[1].Value.EndsWith("RR: 14"));
                Assert.AreEqual(1, handler.MmrCallCount(Player1Puuid));
                Assert.AreEqual(2, handler.MmrCallCount(Player2Puuid));
            }
            finally
            {
                CleanAll();
            }
        }

        [TestMethod]
        public async Task SecondPlayerFoundInLaterTick_BothMessagesGetNumbers()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            string matchJson = LoadCompMatch(clock.GetUtcNow().UtcDateTime.AddMinutes(-20));
            bool mmrReady = false;
            string mmrP1 = LoadMmrHistory(DefaultMatchId, newTier: 22, rrChange: 18);
            string mmrP2 = LoadMmrHistory(DefaultMatchId, newTier: 16, rrChange: -12);

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(JsonOk(matchJson));
                if (url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase))
                {
                    if (!mmrReady) return Task.FromResult(NotFound());
                    return Task.FromResult(JsonOk(url.Contains(Player1Puuid, StringComparison.OrdinalIgnoreCase) ? mmrP1 : mmrP2));
                }
                return Task.FromResult(NotFound());
            });
            var notifier = new RecordingNotifier();
            using var program = CreateProgram(handler, notifier, clock);

            try
            {
                await program.RunPollTickAsync();
                await program.RunOutboxDispatchAsync();

                SeedUser(Player2Puuid, "Player42", Player2Discord, Channel1);
                await program.ReloadFromDB();
                await program.RunPollTickAsync();
                await program.RunOutboxDispatchAsync();

                Assert.AreEqual(2, notifier.Sent.Count);
                Assert.AreEqual(2, OutboxExtension.GetAllRows().Count(r => r.Kind == Outbox.KindRrUpdate));

                mmrReady = true;
                clock.Advance(OutboxDispatcher.RrUpdateFirstDelay);
                await program.RunOutboxDispatchAsync();

                Assert.AreEqual(2, notifier.Edits.Count);
                Assert.IsTrue(notifier.Edits.Any(e => e.MessageId == notifier.SentMessageIds[0] && e.Embed.Fields[0].Value.EndsWith("RR: 18")));
                Assert.IsTrue(notifier.Edits.Any(e => e.MessageId == notifier.SentMessageIds[1] && e.Embed.Fields[0].Value.EndsWith("RR: -12")));
            }
            finally
            {
                CleanAll();
            }
        }

        [TestMethod]
        public async Task UnrankedAndNonCompetitive_NeverPending_NoRrUpdateRow_OneNonCompMmrCall()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            string unrankedCompId = "rr-unranked-001";
            string swiftplayId = "rr-swiftplay-001";
            string unrankedJson = LoadCompMatch(clock.GetUtcNow().UtcDateTime.AddMinutes(-20), mode: "Competitive", matchId: unrankedCompId, player1Tier: 0);
            string swiftplayJson = LoadCompMatch(clock.GetUtcNow().UtcDateTime.AddMinutes(-10), mode: "Swiftplay", matchId: swiftplayId);
            bool serveSwiftplay = false;
            int compListCalls = 0;

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("mode=competitive", StringComparison.OrdinalIgnoreCase))
                    compListCalls++;
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(JsonOk(serveSwiftplay ? swiftplayJson : unrankedJson));
                return Task.FromResult(NotFound());
            });
            var notifier = new RecordingNotifier();
            using var program = CreateProgram(handler, notifier, clock);

            try
            {
                await program.RunPollTickAsync();
                Assert.AreEqual(0, OutboxExtension.GetAllRows().Count(r => r.Kind == Outbox.KindRrUpdate));

                int mmrCallsAfterComp = handler.MmrCallCount();
                serveSwiftplay = true;
                await program.RunPollTickAsync();
                // One MMR history read to look for a competitive match hidden by this one (#67); no RR for Swiftplay itself.
                Assert.AreEqual(mmrCallsAfterComp + 1, handler.MmrCallCount());
                Assert.AreEqual(0, compListCalls);
                Assert.AreEqual(0, OutboxExtension.GetAllRows().Count(r => r.Kind == Outbox.KindRrUpdate));
            }
            finally
            {
                CleanAll(unrankedCompId);
                CleanAll(swiftplayId);
            }
        }

        [TestMethod]
        public async Task OutboxOff_CompetitiveWithNullMmr_StillNotPostedOrStored()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            string matchJson = LoadCompMatch(clock.GetUtcNow().UtcDateTime.AddMinutes(-20));

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                return Task.FromResult(url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase) ? JsonOk(matchJson) : NotFound());
            });
            var notifier = new RecordingNotifier();
            using var program = CreateProgram(handler, notifier, clock, outboxEnabled: false);

            try
            {
                await program.RunPollTickAsync();
                Assert.AreEqual(0, notifier.Sent.Count);
                Assert.IsFalse(MatchStatsExtension.MatchIdExistsForUser(DefaultMatchId, Player1Puuid));
            }
            finally
            {
                CleanAll();
            }
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task ShutdownDuringSecondPlayerMmrHang_OutboxOn_SavesBothRowsQueuesCombinedRecapAndRrUpdate()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            string matchJson = LoadCompMatch(clock.GetUtcNow().UtcDateTime.AddMinutes(-20));
            string mmrP1 = LoadMmrHistory(DefaultMatchId, newTier: 22, rrChange: 18);
            var secondMmrArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            SeedUser(Player2Puuid, "Player42", Player2Discord, Channel1);
            var handler = new RouterHttpHandler(async (req, ct) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase)) return JsonOk(matchJson);
                if (url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase))
                {
                    if (url.Contains(Player1Puuid, StringComparison.OrdinalIgnoreCase)) return JsonOk(mmrP1);
                    secondMmrArrived.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }
                return NotFound();
            });
            var notifier = new RecordingNotifier();
            using var program = CreateProgram(handler, notifier, clock, outboxEnabled: true);

            try
            {
                program.Start(TimeSpan.Zero, TimeSpan.FromMinutes(5));
                await secondMmrArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await program.StopAsync(TimeSpan.FromSeconds(10));

                MatchStats p1 = MatchStatsExtension.GetRow(DefaultMatchId, Player1Puuid)!;
                MatchStats p2 = MatchStatsExtension.GetRow(DefaultMatchId, Player2Puuid)!;
                Assert.AreEqual(18, p1.Rr_change);
                Assert.AreEqual(0, p2.Rr_change);
                Assert.AreEqual((byte)0, p2.New_Tier);

                List<Outbox> recaps = OutboxExtension.GetAllRows().Where(r => r.Kind == Outbox.KindMatchRecap).ToList();
                Assert.AreEqual(1, recaps.Count);
                OutboxEmbedPayload recapPayload = OutboxEmbedPayload.FromJson(recaps[0].Payload_json)!;
                Assert.IsTrue(recapPayload.Fields[0].Value.EndsWith("RR: 18"));
                Assert.IsTrue(recapPayload.Fields[1].Value.EndsWith("RR: ⏳ pending"));

                Outbox rrRow = OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRrUpdate);
                RrUpdatePayload rrPayload = RrUpdatePayload.FromJson(rrRow.Payload_json)!;
                CollectionAssert.AreEqual(new[] { Player2Puuid }, rrPayload.PendingPlayers);
            }
            finally
            {
                CleanAll();
            }
        }

        [TestMethod]
        public async Task PlayerUnlinkedWhilePending_NoCrashNoMmrCallUnavailableAt32MinDeadAt24Hours()
        {
            DateTime start = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(start));
            string matchJson = LoadCompMatch(start.AddMinutes(-20));

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                return Task.FromResult(url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase) ? JsonOk(matchJson) : NotFound());
            });
            var notifier = new RecordingNotifier();
            using var program = CreateProgram(handler, notifier, clock);

            try
            {
                await program.RunPollTickAsync();
                await program.RunOutboxDispatchAsync();
                int mmrCallsBeforeUnlink = handler.MmrCallCount();

                ValorantUsersExtension.DeleteRow(Player1Puuid, Player1Discord);
                await program.ReloadFromDB();

                while (true)
                {
                    Outbox rr = OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRrUpdate);
                    if (rr.Status == Outbox.StatusDead)
                    {
                        break;
                    }
                    clock.Advance(DateTime.Parse(rr.Next_attempt_at).ToUniversalTime() - clock.GetUtcNow().UtcDateTime);
                    await program.RunOutboxDispatchAsync();
                }

                Assert.AreEqual(mmrCallsBeforeUnlink, handler.MmrCallCount());
                Assert.AreEqual(1, notifier.Edits.Count);
                Assert.IsTrue(notifier.Edits[0].Embed.Fields[0].Value.EndsWith("RR: unavailable"));
                Assert.AreEqual(Outbox.StatusDead, OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRrUpdate).Status);
            }
            finally
            {
                CleanAll();
            }
        }

        [TestMethod]
        public async Task LateRrWithSameTier_DoesNotQueueRankNotice()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            string matchJson = LoadCompMatch(clock.GetUtcNow().UtcDateTime.AddMinutes(-20));
            bool mmrReady = false;
            // Matches_11_4_2023.json has Player01 CurrentTier = 22.
            string mmrJson = LoadMmrHistory(DefaultMatchId, newTier: 22, rrChange: 15);

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(JsonOk(matchJson));
                if (url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(mmrReady ? JsonOk(mmrJson) : NotFound());
                return Task.FromResult(NotFound());
            });
            var notifier = new RecordingNotifier();
            using var program = CreateProgram(handler, notifier, clock);

            try
            {
                await program.RunPollTickAsync();
                await program.RunOutboxDispatchAsync();

                mmrReady = true;
                clock.Advance(OutboxDispatcher.RrUpdateFirstDelay);
                await program.RunOutboxDispatchAsync();

                Assert.AreEqual(1, notifier.Edits.Count);
                Assert.IsTrue(notifier.Edits[0].Embed.Fields[0].Value.EndsWith("RR: 15"));
                Assert.AreEqual(0, OutboxExtension.GetAllRows().Count(r => r.Kind == Outbox.KindRankChange));
            }
            finally
            {
                CleanAll();
            }
        }

        [TestMethod]
        public async Task WholeQueueWriteFailsForOneMatch_LaterRecapAndRankNoticesStillQueued()
        {
            const string failingId = "rr-write-fails-001";
            const string laterId = "rr-write-later-001";
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            DateTime now = clock.GetUtcNow().UtcDateTime;
            // One tracked player per match.
            string failingJson = LoadCompMatch(now.AddMinutes(-90), matchId: failingId, player1Tier: 21).Replace(Player2Puuid, "aaaaaaaa-0000-4000-8000-0000000005f2");
            string laterJson = LoadCompMatch(now.AddMinutes(-20), matchId: laterId, player2Tier: 21).Replace(Player1Puuid, "aaaaaaaa-0000-4000-8000-0000000005f1");
            string mmrP1 = LoadMmrHistory(failingId, newTier: 22, rrChange: 18);
            string mmrP2 = LoadMmrHistory(laterId, newTier: 22, rrChange: 19);

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            SeedUser(Player2Puuid, "Player42", Player2Discord, Channel1);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                bool first = url.Contains(Player1Puuid, StringComparison.OrdinalIgnoreCase);
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(JsonOk(first ? failingJson : laterJson));
                if (url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(JsonOk(first ? mmrP1 : mmrP2));
                return Task.FromResult(NotFound());
            });
            using var program = CreateProgram(handler, new RecordingNotifier(), clock);

            // ROLLBACK ends the transaction, so the commit throws, unlike a single failed insert.
            ExecuteSql($"CREATE TRIGGER tr_test_fail_write BEFORE INSERT ON outbox WHEN NEW.dedupe_key LIKE '%{failingId}%' AND NEW.kind = '{Outbox.KindMatchRecap}' BEGIN SELECT RAISE(ROLLBACK, 'simulated write failure'); END;");
            try
            {
                await program.RunPollTickAsync();

                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(failingId, Player1Puuid));
                List<Outbox> rows = OutboxExtension.GetAllRows();
                StringAssert.Contains(rows.Single(r => r.Kind == Outbox.KindMatchRecap).Dedupe_key, laterId);
                Assert.AreEqual(2, rows.Count(r => r.Kind == Outbox.KindRankChange));
            }
            finally
            {
                ExecuteSql("DROP TRIGGER IF EXISTS tr_test_fail_write;");
                CleanAll(failingId);
                CleanAll(laterId);
            }
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task OnePlayersMmrAlwaysHangs_OtherPlayerStillResolves()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            string matchJson = LoadCompMatch(clock.GetUtcNow().UtcDateTime.AddMinutes(-20));
            string mmrJson = LoadMmrHistory(DefaultMatchId, newTier: 22, rrChange: 18);
            string? hangingPuuid = null;

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            SeedUser(Player2Puuid, "Player42", Player2Discord, Channel1);
            var handler = new RouterHttpHandler(async (req, ct) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase)) return JsonOk(matchJson);
                if (hangingPuuid == null || !url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase)) return NotFound();
                if (url.Contains(hangingPuuid, StringComparison.OrdinalIgnoreCase)) await Task.Delay(Timeout.Infinite, ct);
                return JsonOk(mmrJson);
            });
            using var program = CreateProgram(handler, new RecordingNotifier(), clock);
            program.RrUpdateMmrBudget = TimeSpan.FromSeconds(1);

            try
            {
                await program.RunPollTickAsync();
                Outbox rr = OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRrUpdate);
                List<string> pending = RrUpdatePayload.FromJson(rr.Payload_json)!.PendingPlayers;
                Assert.AreEqual(2, pending.Count);
                hangingPuuid = pending[0];

                for (int i = 0; i < 2; i++)
                {
                    rr = OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRrUpdate);
                    clock.Advance(DateTime.Parse(rr.Next_attempt_at).ToUniversalTime() - clock.GetUtcNow().UtcDateTime);
                    await program.RunOutboxDispatchAsync();
                }

                Assert.AreEqual(18, MatchStatsExtension.GetRow(DefaultMatchId, pending[1])!.Rr_change);
                Assert.AreEqual((byte)0, MatchStatsExtension.GetRow(DefaultMatchId, hangingPuuid)!.New_Tier);
            }
            finally
            {
                CleanAll();
            }
        }

        [TestMethod]
        public Task RrUpdateWriteFails_NothingStored_ThenStoredOnceOnLaterTick() =>
            AssertFailedWriteIsRetried($"BEFORE INSERT ON outbox WHEN NEW.kind = '{Outbox.KindRrUpdate}'");

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task OlderFailedMatchRetriedAfterNewerMatch_DoesNotRestoreOldTier(bool pending)
        {
            const string older = "late-older-393";
            const string newer = "late-newer-393";
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            DateTime now = clock.GetUtcNow().UtcDateTime;
            string olderJson = LoadCompMatch(now.AddMinutes(-90), matchId: older, player1Tier: 21, player2Tier: 21);
            string newerJson = LoadCompMatch(now.AddMinutes(-20), matchId: newer, player1Tier: 22)
                .Replace(Player2Puuid, "aaaaaaaa-0000-4000-8000-0000000005f2");
            bool retry = false;
            bool resolved = false;
            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            SeedUser(Player2Puuid, "Player42", Player2Discord, Channel1);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                bool first = url.Contains(Player1Puuid, StringComparison.OrdinalIgnoreCase);
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(JsonOk(first ? newerJson : olderJson));
                if (first && !retry) return Task.FromResult(JsonOk(LoadMmrHistory(newer, 23, 19)));
                if (pending && !resolved) return Task.FromResult(NotFound());
                return Task.FromResult(JsonOk(LoadMmrHistory(older, 22, 18)));
            });
            var notifier = new RecordingNotifier();
            using var program = CreateProgram(handler, notifier, clock);
            ExecuteSql($"CREATE TRIGGER tr_test_late BEFORE INSERT ON MatchStats WHEN NEW.match_id = '{older}' BEGIN SELECT RAISE(ABORT, 'simulated write failure'); END;");
            try
            {
                await program.RunPollTickAsync();
                Assert.IsFalse(MatchesExtension.MatchIdExists(older));
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(newer, Player1Puuid));
                Assert.AreEqual(23, program.GetValorantUser(Player1Puuid)!.CurrentTier);
                ExecuteSql("DROP TRIGGER tr_test_late;");
                retry = true;
                clock.Advance(TimeSpan.FromMinutes(5));
                await program.RunPollTickAsync();
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(older, Player1Puuid));
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(older, Player2Puuid));
                Assert.AreEqual(23, program.GetValorantUser(Player1Puuid)!.CurrentTier);
                if (pending)
                {
                    await program.RunOutboxDispatchAsync();
                    resolved = true;
                    clock.Advance(OutboxDispatcher.RrUpdateFirstDelay);
                    await program.RunOutboxDispatchAsync();
                    Assert.IsTrue(notifier.Edits.Any(e => e.Embed.Fields.Any(f => f.Value.EndsWith("RR: 18"))));
                }
                Assert.AreEqual((byte)22, MatchStatsExtension.GetRow(older, Player1Puuid)!.New_Tier);
                var rankRows = OutboxExtension.GetAllRows().Where(r => r.Kind == Outbox.KindRankChange).ToList();
                Assert.IsFalse(rankRows.Any(r => r.Dedupe_key.Contains(older) && r.Dedupe_key.Contains(Player1Puuid)));
                Assert.IsTrue(rankRows.Any(r => r.Dedupe_key.Contains(older) && r.Dedupe_key.Contains(Player2Puuid)));
            }
            finally
            {
                ExecuteSql("DROP TRIGGER IF EXISTS tr_test_late;");
                CleanAll(older);
                CleanAll(newer);
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task TwoNewMatchesInOneTick_BothRankNoticesSurvivePendingRr(bool pending)
        {
            const string older = "ordered-older-393";
            const string newer = "ordered-newer-393";
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            DateTime now = clock.GetUtcNow().UtcDateTime;
            string olderJson = LoadCompMatch(now.AddMinutes(-90), matchId: older, player1Tier: 21, player2Tier: 21);
            string newerJson = LoadCompMatch(now.AddMinutes(-20), matchId: newer, player1Tier: 22)
                .Replace(Player2Puuid, "aaaaaaaa-0000-4000-8000-0000000005f2");
            bool resolved = !pending;
            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            SeedUser(Player2Puuid, "Player42", Player2Discord, Channel1);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                bool first = url.Contains(Player1Puuid, StringComparison.OrdinalIgnoreCase);
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(JsonOk(first ? newerJson : olderJson));
                var history = JObject.Parse(LoadMmrHistory(newer, 23, 19));
                if (resolved) ((JArray)history["data"]!).Add(JObject.Parse(LoadMmrHistory(older, 22, 18))["data"]![0]!.DeepClone());
                return Task.FromResult(JsonOk(history.ToString(Newtonsoft.Json.Formatting.None)));
            });
            using var program = CreateProgram(handler, new RecordingNotifier(), clock);
            try
            {
                await program.RunPollTickAsync();
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(older, Player1Puuid));
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(newer, Player1Puuid));
                if (pending)
                {
                    await program.RunOutboxDispatchAsync();
                    resolved = true;
                    clock.Advance(OutboxDispatcher.RrUpdateFirstDelay);
                    await program.RunOutboxDispatchAsync();
                }
                var rankRows = OutboxExtension.GetAllRows().Where(r => r.Kind == Outbox.KindRankChange).ToList();
                Assert.IsTrue(rankRows.Any(r => r.Dedupe_key.Contains(older) && r.Dedupe_key.Contains(Player1Puuid)));
                Assert.IsTrue(rankRows.Any(r => r.Dedupe_key.Contains(newer) && r.Dedupe_key.Contains(Player1Puuid)));
            }
            finally
            {
                CleanAll(older);
                CleanAll(newer);
            }
        }

        [TestMethod]
        public Task SecondStatsWriteFails_NothingStored_ThenStoredOnceOnLaterTick() =>
            AssertFailedWriteIsRetried($"BEFORE INSERT ON MatchStats WHEN EXISTS (SELECT 1 FROM MatchStats WHERE match_id = '{DefaultMatchId}')");

        [TestMethod]
        public Task StatsWriteFailsWithMmrReady_NoRankNotice_ThenQueuedOnLaterTick() =>
            AssertFailedWriteIsRetried($"BEFORE INSERT ON MatchStats", mmrReady: true);

        [TestMethod]
        public async Task OutboxOff_StatsWriteFailsOnce_RetriedInTheSameTick()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            string matchJson = LoadCompMatch(clock.GetUtcNow().UtcDateTime.AddMinutes(-20), player1Tier: 21, player2Tier: 21);
            string mmrJson = LoadMmrHistory(DefaultMatchId, newTier: 22, rrChange: 18);

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            SeedUser(Player2Puuid, "Player42", Player2Discord, Channel1);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                return Task.FromResult(JsonOk(url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase) ? matchJson : mmrJson));
            });
            using var program = CreateProgram(handler, new RecordingNotifier(), clock, outboxEnabled: false);

            ExecuteSql("CREATE TABLE test_fail_once (n INTEGER); INSERT INTO test_fail_once VALUES (1);");
            ExecuteSql("CREATE TRIGGER tr_test_fail_once BEFORE INSERT ON MatchStats WHEN (SELECT n FROM test_fail_once) = 1 " +
                "BEGIN UPDATE test_fail_once SET n = 0; SELECT RAISE(FAIL, 'simulated write failure'); END;");
            try
            {
                await program.RunPollTickAsync();

                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(DefaultMatchId, Player1Puuid));
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(DefaultMatchId, Player2Puuid));
            }
            finally
            {
                ExecuteSql("DROP TRIGGER IF EXISTS tr_test_fail_once; DROP TABLE IF EXISTS test_fail_once;");
                CleanAll();
            }
        }

        /// <summary>Two tracked players in one ranked match, with one write of the first tick failing.</summary>
        private static async Task AssertFailedWriteIsRetried(string failingWrite, bool mmrReady = false)
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            string matchJson = LoadCompMatch(clock.GetUtcNow().UtcDateTime.AddMinutes(-20), player1Tier: 21, player2Tier: 21);
            string mmrJson = LoadMmrHistory(DefaultMatchId, newTier: 22, rrChange: 18);

            SeedUser(Player1Puuid, "Player01", Player1Discord, Channel1);
            SeedUser(Player2Puuid, "Player42", Player2Discord, Channel1);
            var handler = new RouterHttpHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(JsonOk(matchJson));
                return Task.FromResult(mmrReady ? JsonOk(mmrJson) : NotFound());
            });
            using var program = CreateProgram(handler, new RecordingNotifier(), clock);

            ExecuteSql($"CREATE TRIGGER tr_test_fail_save {failingWrite} BEGIN SELECT RAISE(ABORT, 'simulated write failure'); END;");
            try
            {
                await program.RunPollTickAsync();

                Assert.IsFalse(MatchesExtension.MatchIdExists(DefaultMatchId));
                Assert.IsFalse(MatchStatsExtension.MatchIdExistsForUser(DefaultMatchId, Player1Puuid));
                Assert.IsFalse(MatchStatsExtension.MatchIdExistsForUser(DefaultMatchId, Player2Puuid));
                Assert.AreEqual(0, OutboxExtension.GetAllRows().Count);
                // Both players were polled and both found the match; it is processed once.
                Assert.AreEqual(2, handler.MmrCallCount());

                ExecuteSql("DROP TRIGGER tr_test_fail_save;");
                clock.Advance(TimeSpan.FromMinutes(5));
                await program.RunPollTickAsync();

                Assert.IsTrue(MatchesExtension.MatchIdExists(DefaultMatchId));
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(DefaultMatchId, Player1Puuid));
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(DefaultMatchId, Player2Puuid));
                List<Outbox> rows = OutboxExtension.GetAllRows();
                Assert.AreEqual(1, rows.Count(r => r.Kind == Outbox.KindMatchRecap));
                Assert.AreEqual(mmrReady ? 0 : 1, rows.Count(r => r.Kind == Outbox.KindRrUpdate));
                Assert.AreEqual(mmrReady ? 2 : 0, rows.Count(r => r.Kind == Outbox.KindRankChange));
                Assert.AreEqual(4, handler.MmrCallCount());
            }
            finally
            {
                ExecuteSql("DROP TRIGGER IF EXISTS tr_test_fail_save;");
                CleanAll();
            }
        }

        private sealed class ListLogger : ILogger<BaseValorantProgram>
        {
            public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                Lines.Enqueue(formatter(state, exception));
        }

        private static void ExecuteSql(string sql)
        {
            using var conn = new SqliteConnection(DbSettings.Sqlite);
            conn.Open();
            using var cmd = new SqliteCommand(sql, conn);
            cmd.ExecuteNonQuery();
        }
    }
}
