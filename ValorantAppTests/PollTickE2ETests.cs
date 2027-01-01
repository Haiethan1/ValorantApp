using Discord;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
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
    /// <summary>
    /// Deterministic end-to-end tests driving BaseValorantProgram through poll ticks.
    /// Uses a stubbed HenrikDev HTTP client, temp SQLite DB, and RecordingNotifier.
    /// Note: These tests share static DB state (SQLite connection), so MSTest runs them sequentially.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class PollTickE2ETests
    {
        private const string EthanPuuid = "aaaaaaaa-0000-4000-8000-000000000501";
        private const string OreoZPuuid = "aaaaaaaa-0000-4000-8000-000000000502";
        private const ulong TestChannelId = 987654321UL;
        private const ulong EthanDiscordId = 111222333UL;
        private const ulong OreoZDiscordId = 444555666UL;

        #region Helpers

        private static (string Json, string MatchId, long Epoch) LoadRewrittenFixture(DateTime matchTime)
        {
            string path = File.Exists(Path.Combine("../../../MockJsonResponse", "Matches_10_31_2023.json"))
                ? Path.Combine("../../../MockJsonResponse", "Matches_10_31_2023.json")
                : Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse", "Matches_10_31_2023.json");

            string raw = File.ReadAllText(path);
            var root = JObject.Parse(raw);
            var metadata = root["data"]![0]!["metadata"]!;
            string matchId = metadata["matchid"]!.ToString();

            long epoch = new DateTimeOffset(matchTime).ToUnixTimeSeconds();
            string gameStartPatched = matchTime.ToString("dddd, MMMM d, yyyy h:mm tt", CultureInfo.InvariantCulture);

            metadata["game_start"] = epoch;
            metadata["game_start_patched"] = gameStartPatched;

            return (root.ToString(Newtonsoft.Json.Formatting.None), matchId, epoch);
        }

        private class StubHttpMessageHandler : HttpMessageHandler
        {
            private readonly string _matchesJson;
            public string? AccountJson { get; set; }
            public string? HistoryJson { get; set; }
            // The poller fans out one Task.Run per user, so SendAsync runs concurrently: this must be thread-safe.
            public ConcurrentQueue<string> RequestedUrls { get; } = new();

            // Per-player response, for tests where players' last matches differ.
            public Dictionary<string, string> MatchesByPuuid { get; } = new();

            public StubHttpMessageHandler(string matchesJson)
            {
                _matchesJson = matchesJson;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string url = request.RequestUri?.ToString() ?? string.Empty;
                RequestedUrls.Enqueue(url);

                if (AccountJson != null && url.Contains("v2/account", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(AccountJson, System.Text.Encoding.UTF8, "application/json") });

                if (HistoryJson != null && url.Contains("mmr-history", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(HistoryJson, System.Text.Encoding.UTF8, "application/json") });

                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase))
                {
                    var response = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(MatchesByPuuid.FirstOrDefault(m => url.Contains(m.Key)).Value ?? _matchesJson, System.Text.Encoding.UTF8, "application/json")
                    };
                    return Task.FromResult(response);
                }

                // Any other endpoint (e.g. mmr-history): HenrikApi tolerates 404 cleanly by returning null
                var notFound = new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{\"status\":404,\"message\":\"Not Found\"}", System.Text.Encoding.UTF8, "application/json")
                };
                return Task.FromResult(notFound);
            }
        }

        private static (BaseValorantProgram Program, RecordingNotifier Notifier, StubHttpMessageHandler Handler) CreateProgram(string matchesJson, TimeProvider? timeProvider = null, ILogger<BaseValorantProgram>? logger = null, IDiscordNotifier? sendThrough = null, bool? outboxEnabled = null)
        {
            var handler = new StubHttpMessageHandler(matchesJson);
            var httpClient = new HttpClient(new LegacyWireHandler(handler))
            {
                BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/")
            };

            var henrikApi = new ValorantApp.HenrikApi(httpClient, logger ?? NullLogger<BaseValorantProgram>.Instance);

            var notifier = new RecordingNotifier();
            var program = outboxEnabled.HasValue
                ? new BaseValorantProgram(sendThrough ?? notifier, henrikApi, logger ?? NullLogger<BaseValorantProgram>.Instance, timeProvider, outboxEnabled.Value)
                : new BaseValorantProgram(sendThrough ?? notifier, henrikApi, logger ?? NullLogger<BaseValorantProgram>.Instance, timeProvider);
            return (program, notifier, handler);
        }

        private static void SeedUser(string puuid, string username, string tag, string affinity, ulong discordId, ulong channelId)
        {
            ValorantUsersExtension.InsertRow(new ValorantUsers(username, tag, affinity, puuid, discordId));
            ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuid, channelId));
        }

        private static void CleanUser(string puuid, ulong discordId, ulong channelId)
        {
            ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(puuid, channelId));
            ValorantUsersExtension.DeleteRow(puuid, discordId);
        }

        #endregion

        #region Tests

        [TestMethod]
        [DataRow(ValorantApp.HenrikStatus.Ok, LogLevel.Debug)]
        [DataRow(ValorantApp.HenrikStatus.RateLimited, LogLevel.Warning)]
        [DataRow(ValorantApp.HenrikStatus.ServerError, LogLevel.Warning)]
        public async Task PollTick_EmptyOrFailedMatch_LogsStatusAtExpectedLevel(ValorantApp.HenrikStatus status, LogLevel expectedLevel)
        {
            try
            {
                SeedUser(EthanPuuid, "Player01", "NA1", "na", EthanDiscordId, TestChannelId);
                var api = new Mock<ValorantApp.IHenrikApi>();
                api.Setup(a => a.Match(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ValorantApp.Valorant.Enums.Modes>(), It.IsAny<ValorantApp.Valorant.Enums.Maps>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new ValorantApp.HenrikResult<List<ValorantApp.MatchJson>>(status, status == ValorantApp.HenrikStatus.Ok ? new List<ValorantApp.MatchJson>() : null));
                var entries = new List<(LogLevel Level, string Message)>();
                var logger = new Mock<ILogger<BaseValorantProgram>>();
                logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
                logger.Setup(l => l.Log(It.IsAny<LogLevel>(), It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(), (Func<It.IsAnyType, Exception?, string>)It.IsAny<object>()))
                    .Callback(new InvocationAction(invocation => entries.Add(((LogLevel)invocation.Arguments[0], invocation.Arguments[2].ToString()!))));
                using var program = new BaseValorantProgram(new RecordingNotifier(), api.Object, logger.Object);
                await program.RunPollTickAsync();
                string expectedMessage = status == ValorantApp.HenrikStatus.Ok
                    ? $"No matches returned. PUUID: {EthanPuuid}"
                    : $"MatchJson is null or incorrect. PUUID: {EthanPuuid}, status: {status}";
                var entry = entries.Single(e => e.Message == expectedMessage);
                Assert.AreEqual(expectedLevel, entry.Level);
                Assert.AreEqual(expectedMessage, entry.Message);
            }
            finally
            {
                CleanUser(EthanPuuid, EthanDiscordId, TestChannelId);
            }
        }

        [TestMethod]
        public async Task PollTick_OneAndTwoTrackedPlayers_LogSameRecapAndMatchShapes()
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
            var (fixtureJson, matchId, _) = LoadRewrittenFixture(clock.GetUtcNow().UtcDateTime.AddMinutes(-30));
            var singleLogger = new ListLogger<BaseValorantProgram>();
            var multiLogger = new ListLogger<BaseValorantProgram>();

            try
            {
                SeedUser(EthanPuuid, "Player01", "NA1", "na", EthanDiscordId, TestChannelId);
                using (var single = CreateProgram(fixtureJson, clock, singleLogger, outboxEnabled: false).Program)
                    await single.RunPollTickAsync();

                DevToolsExtension.DeleteMatchEverywhere(matchId);
                SeedUser(OreoZPuuid, "Player02", "TAG02", "na", OreoZDiscordId, TestChannelId);
                using (var multi = CreateProgram(fixtureJson, clock, multiLogger, outboxEnabled: false).Program)
                    await multi.RunPollTickAsync();

                string Success(ListLogger<BaseValorantProgram> logger) => logger.Lines.Single(l => l.Contains("Successfully sending"));
                string singleSuccess = Success(singleLogger).Replace(matchId, "<match-id>");
                string multiSuccess = Success(multiLogger).Replace(matchId, "<match-id>");
                Assert.AreEqual("SendScheduledMessage: Successfully sending users data for match id <match-id>", singleSuccess);
                Assert.AreEqual(singleSuccess, multiSuccess);

                string[] singleBlocks = singleLogger.Lines.Where(l => l.StartsWith("LogMatch: Match data for ")).ToArray();
                string[] multiBlocks = multiLogger.Lines.Where(l => l.StartsWith("LogMatch: Match data for ")).ToArray();
                Assert.AreEqual(1, singleBlocks.Length);
                Assert.AreEqual(2, multiBlocks.Length);
                StringAssert.Contains(singleBlocks[0], "Player01#");
                Assert.AreEqual(1, multiBlocks.Count(l => l.Contains("Player01#")));
                Assert.AreEqual(1, multiBlocks.Count(l => l.Contains("Player02#")));
                // The labels of each line, without the player or the values.
                string Shape(string block) => string.Join("\n", block.Split('\n').Skip(1).Select(l => l.Split('=')[0].Trim()));
                foreach (string block in multiBlocks)
                    Assert.AreEqual(Shape(singleBlocks[0]), Shape(block));
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser(EthanPuuid, EthanDiscordId, TestChannelId);
                CleanUser(OreoZPuuid, OreoZDiscordId, TestChannelId);
            }
        }

        [DataTestMethod]
        [DataRow("matches_v4_competitive.json", "bbbbbbbb-0000-4000-8000-000000000001", "Summit", "Competitive", 4, 17, 7)]
        [DataRow("matches_v4_deathmatch.json", "bbbbbbbb-0000-4000-8000-000000000002", "Bind", "Deathmatch", 20, 25, 13)]
        public async Task PollTick_RawRecordedMatch_StoresStatsAndPostsRecap(
            string file, string matchId, string map, string mode, int kills, int deaths, int assists)
        {
            const string puuid = "aaaaaaaa-0000-4000-8000-000000000001";
            string Fixture(string name)
            {
                string path = Path.Combine("../../../MockJsonResponse/Recorded", name);
                if (!File.Exists(path)) path = Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse/Recorded", name);
                return File.ReadAllText(path);
            }

            string matches = Fixture(file);
            string? history = mode == "Competitive" ? Fixture("mmr_history_v2.json") : null;
            var clock = new FixedTimeProvider(new DateTimeOffset(2027, 1, 1, 3, 0, 0, TimeSpan.Zero));
            try
            {
                SeedUser(puuid, "Player01", "TAG01", "na", EthanDiscordId, TestChannelId);
                var handler = new StubHttpMessageHandler(matches) { HistoryJson = history };
                using var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
                var api = new ValorantApp.HenrikApi(client, NullLogger<BaseValorantProgram>.Instance);
                var notifier = new RecordingNotifier();
                using var program = new BaseValorantProgram(notifier, api, NullLogger<BaseValorantProgram>.Instance, clock, false);
                await program.RunPollTickAsync();

                var match = MatchesExtension.GetRow(matchId);
                Assert.IsNotNull(match);
                Assert.AreEqual(map, match.Map);
                Assert.AreEqual(mode, match.Mode);
                var stats = MatchStatsExtension.GetRow(matchId, puuid);
                Assert.IsNotNull(stats);
                Assert.AreEqual(kills, (int)stats.Kills);
                Assert.AreEqual(deaths, (int)stats.Deaths);
                Assert.AreEqual(assists, (int)stats.Assists);
                if (mode == "Competitive")
                {
                    Assert.AreEqual((byte)3, stats.First_Bloods);
                    Assert.AreEqual(-16, stats.Rr_change);
                    Assert.IsTrue(handler.RequestedUrls.Any(url => url.Contains("mmr-history")));
                }
                // The recorded history goes from Diamond 2 to Diamond 1, so a competitive recap is followed by the derank post.
                Assert.AreEqual(mode == "Competitive" ? 2 : 1, notifier.Sent.Count);
                if (mode == "Competitive") StringAssert.Contains(notifier.Sent[1].Embed.Description, ":arrow_down:");
                Assert.AreEqual(TestChannelId, notifier.Sent[0].ChannelId);
                StringAssert.EndsWith(notifier.Sent[0].Embed.Url, matchId);
                StringAssert.Contains(notifier.Sent[0].Text!, $"<@{EthanDiscordId}>");
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser(puuid, EthanDiscordId, TestChannelId);
            }
        }

        [TestMethod]
        public async Task PollTick_NewMatch_StoresRowsAndPostsOneRecap()
        {
            DateTime matchTime = new(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day, DateTime.UtcNow.Hour, DateTime.UtcNow.Minute, 0, DateTimeKind.Utc);
            var (fixtureJson, matchId, epoch) = LoadRewrittenFixture(matchTime);
            var root = JObject.Parse(fixtureJson);
            var partyPlayers = (JArray)root["data"]![0]!["players"]!["all_players"]!;
            for (int i = 0; i < partyPlayers.Count; i++) partyPlayers[i]!["party_id"] = $"poll-solo-{i}";
            var tracked = partyPlayers.Single(player => (string?)player["puuid"] == EthanPuuid);
            tracked["party_id"] = "poll-party";
            partyPlayers.First(player => (string?)player["puuid"] != EthanPuuid)["party_id"] = "poll-party";
            fixtureJson = root.ToString(Newtonsoft.Json.Formatting.None);

            try
            {
                SeedUser(EthanPuuid, "Player01", "NA1", "na", EthanDiscordId, TestChannelId);
                var logger = new ListLogger<BaseValorantProgram>();
                var (program, notifier, handler) = CreateProgram(fixtureJson, logger: logger);

                await program.RunPollTickAsync();

                StringAssert.EndsWith(logger.Lines.Single(l => l.StartsWith("Poll tick finished")), "1 new matches, 0 failed.");

                // DB state assertions
                Assert.IsTrue(MatchesExtension.MatchIdExists(matchId), "Matches row should exist in SQLite");
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(matchId, EthanPuuid), "MatchStats row should exist for user");
                var stored = MatchStatsExtension.GetRow(matchId, EthanPuuid)!;
                Assert.AreEqual("poll-party", stored.Party_Id);
                Assert.AreEqual(2, stored.Party_Size);

                // Outbound notification assertions
                Assert.AreEqual(1, notifier.Sent.Count, "Exactly one embed should be sent");
                var sent = notifier.Sent[0];
                Assert.AreEqual(TestChannelId, sent.ChannelId);
                Assert.AreEqual($"<@{EthanDiscordId}>", sent.Text);

                // Golden values characterization lock
                var embed = sent.Embed;
                Assert.AreEqual("Swiftplay - Ascent", embed.Title);
                Assert.IsNull(embed.Author);
                Assert.AreEqual($"https://tracker.gg/valorant/match/{matchId}", embed.Url);
                Assert.AreEqual(Color.Red, embed.Color);
                Assert.AreEqual("https://static.wikia.nocookie.net/valorant/images/3/36/Reyna_Artwork_Full.png/revision/latest/scale-to-width-down/1000?cb=20220810202820", embed.Thumbnail?.Url);

                Assert.AreEqual(2, embed.Fields.Length);
                Assert.AreEqual("<:reyna:1251243990582300712> Player01 | <:unr:1214734089165475850>", embed.Fields[0].Name);
                Assert.AreEqual("Combat Score: 227, K/D/A: 6/6/1\nHeadshot: 63.64%, RR: 0", embed.Fields[0].Value);

                Assert.AreEqual($"__{new string(' ', 40)}__\n\nMatch Stats", embed.Fields[1].Name);
                // The tracked player's team is shown first in the round score.
                Assert.AreEqual($"<t:{epoch}:f>, 11 minutes\nRounds 3 : 5\nAverage Ranks <:unr:1214734089165475850> : <:unr:1214734089165475850>", embed.Fields[1].Value);

                // HTTP endpoints requested
                Assert.IsTrue(handler.RequestedUrls.Any(u => u.Contains($"v4/by-puuid/matches/na/pc/{EthanPuuid}")), "Expected matches endpoint request");
                Assert.AreEqual(1, handler.RequestedUrls.Count(u => u.Contains("mmr-history")), "One mmr-history read looks for a hidden competitive match (#67)");
                Assert.IsFalse(handler.RequestedUrls.Any(u => u.Contains("mode=competitive")), "No competitive list request without a missing match (#67)");
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser(EthanPuuid, EthanDiscordId, TestChannelId);
            }
        }

        // #176: what Prometheus scrapes after a tick, and nothing in it identifies a player.
        [TestMethod]
        public async Task PollTick_RecordsMetrics_WithoutPlayerIdentifiers()
        {
            var (fixtureJson, matchId, _) = LoadRewrittenFixture(DateTime.UtcNow.AddMinutes(-30));
            try
            {
                SeedUser(EthanPuuid, "Player01", "NA1", "na", EthanDiscordId, TestChannelId);
                var (program, _, _) = CreateProgram(fixtureJson);
                var values = new Dictionary<string, double>();
                using var listener = new MeterListener();
                listener.InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Meter == program.Meter) l.EnableMeasurementEvents(instrument);
                };
                listener.SetMeasurementEventCallback<long>((i, v, _, _) => values[i.Name] = v);
                listener.SetMeasurementEventCallback<int>((i, v, _, _) => values[i.Name] = v);
                listener.SetMeasurementEventCallback<double>((i, v, _, _) => values[i.Name] = v);
                listener.Start();
                await ExportAsync(); // starts prometheus-net's adapter, which only sees what is recorded after this

                await program.RunPollTickAsync();
                listener.RecordObservableInstruments();

                Assert.AreEqual(1, values["players.tracked"]);
                Assert.AreEqual(1, values["matches.found"]);
                Assert.AreEqual(0, values["poll.player.failures"]);
                Assert.IsTrue(values.ContainsKey("poll.tick.duration"));
                string scrape = await ExportAsync();
                StringAssert.Contains(scrape, "poll_tick_duration");
                StringAssert.Contains(scrape, "poll_seconds_since_last_tick");
                string MatchesFound(string s) => s.Split('\n').Single(l => l.StartsWith("valorantapp_matches_found ")); // the registry is process-wide, so compare instead of expecting 1
                string before = MatchesFound(scrape);
                await program.RunPollTickAsync(); // finds nothing new, so the running total must not move
                string scrape2 = await ExportAsync();
                Assert.AreEqual(before, MatchesFound(scrape2));
                foreach (string s in new[] { scrape, scrape2 })
                    Assert.IsFalse(s.Contains(EthanPuuid) || s.Contains("Player01") || s.Contains(EthanDiscordId.ToString()), "No player identifiers in metrics");
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser(EthanPuuid, EthanDiscordId, TestChannelId);
            }
        }

        private static async Task<string> ExportAsync()
        {
            using var stream = new MemoryStream();
            await Prometheus.Metrics.DefaultRegistry.CollectAndExportAsTextAsync(stream);
            return System.Text.Encoding.UTF8.GetString(stream.ToArray());
        }

        // #193: one failing send must not drop the other channels' recaps, and the failure is logged with match and channel.
        [TestMethod]
        public async Task PollTick_OneChannelSendFails_OtherChannelStillPosts()
        {
            const ulong SecondChannelId = 987654322UL;
            var (fixtureJson, matchId, _) = LoadRewrittenFixture(DateTime.UtcNow.AddMinutes(-30));
            try
            {
                SeedUser(EthanPuuid, "Player01", "NA1", "na", EthanDiscordId, TestChannelId);
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(EthanPuuid, SecondChannelId));
                var sentTo = new List<ulong>();
                int calls = 0;
                var flaky = new Mock<IDiscordNotifier>();
                flaky.Setup(x => x.SendEmbedAsync(It.IsAny<ulong>(), It.IsAny<string?>(), It.IsAny<EmbedBuilder>()))
                    .Returns<ulong, string?, EmbedBuilder>((channelId, _, _) =>
                    {
                        // The first attempt fails, whichever channel it is for.
                        if (calls++ == 0) throw new InvalidOperationException("send failed");
                        sentTo.Add(channelId);
                        return Task.FromResult<ulong?>(1UL);
                    });
                var logger = new ListLogger<BaseValorantProgram>();
                var (program, _, _) = CreateProgram(fixtureJson, logger: logger, sendThrough: flaky.Object);
                long recapFailures = 0;
                using var listener = new MeterListener();
                listener.InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Meter == program.Meter && instrument.Name == "discord.send.failures") l.EnableMeasurementEvents(instrument);
                };
                listener.SetMeasurementEventCallback<long>((_, v, tags, _) =>
                {
                    if (tags.ToArray().Any(t => t.Key == "kind" && (string?)t.Value == "recap")) recapFailures += v;
                });
                listener.Start();

                await program.RunPollTickAsync();

                Assert.AreEqual(1, recapFailures, "The failed send must count as one recap failure");
                Assert.AreEqual(2, calls, "Both channels must be attempted");
                Assert.AreEqual(1, sentTo.Count, "The channel after the failing one must still post");
                Assert.IsTrue(logger.Lines.Any(l => l.Contains($"match id {matchId}") && l.Contains("to channel") && l.Contains("send failed")), "The failure must be logged with match and channel");
                StringAssert.EndsWith(logger.Lines.Single(l => l.StartsWith("Poll tick finished")), "failed.");
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(EthanPuuid, SecondChannelId));
                CleanUser(EthanPuuid, EthanDiscordId, TestChannelId);
            }
        }

        [TestMethod]
        public async Task PollTick_SameMatchTwice_PostsOnlyOnce()
        {
            DateTime matchTime = new(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day, DateTime.UtcNow.Hour, DateTime.UtcNow.Minute, 0, DateTimeKind.Utc);
            var (fixtureJson, matchId, _) = LoadRewrittenFixture(matchTime);

            try
            {
                SeedUser(EthanPuuid, "Player01", "NA1", "na", EthanDiscordId, TestChannelId);
                var (program, notifier, handler) = CreateProgram(fixtureJson);
                int MatchesRequests() => handler.RequestedUrls.Count(u => u.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase));

                // Tick 1 processes the match and re-enqueues user in finally block
                await program.RunPollTickAsync();
                Assert.AreEqual(1, notifier.Sent.Count);
                Assert.AreEqual(1, MatchesRequests());

                // Tick 2 polls the user again, sees match already in DB, and skips it
                await program.RunPollTickAsync();
                Assert.AreEqual(2, MatchesRequests(), "Tick 2 must actually poll the user again, otherwise this test proves nothing");
                Assert.AreEqual(1, notifier.Sent.Count, "Second poll tick must not re-post the match");
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser(EthanPuuid, EthanDiscordId, TestChannelId);
            }
        }

        // The poller ignores matches that started more than 3 days ago (BaseValorantProgram, "too old" check).
        // A fixed clock makes both sides of that boundary testable.
        [DataTestMethod]
        [DataRow(-3 * 24 * 60 - 1, false, DisplayName = "1 minute outside the 3 day window: ignored")]
        [DataRow(-3 * 24 * 60 + 1, true, DisplayName = "1 minute inside the 3 day window: processed")]
        public async Task PollTick_ThreeDayCutoff_UsesInjectedClock(int matchStartOffsetMinutes, bool expectProcessed)
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
            DateTime matchTime = clock.GetUtcNow().UtcDateTime.AddMinutes(matchStartOffsetMinutes);
            var (fixtureJson, matchId, _) = LoadRewrittenFixture(matchTime);

            try
            {
                SeedUser(EthanPuuid, "Player01", "NA1", "na", EthanDiscordId, TestChannelId);
                var (program, notifier, handler) = CreateProgram(fixtureJson, clock);

                await program.RunPollTickAsync();

                // Prove the user really was polled, so "ignored" is the cutoff and not an empty queue.
                Assert.AreEqual(1, handler.RequestedUrls.Count(u => u.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase)));
                Assert.AreEqual(expectProcessed, MatchesExtension.MatchIdExists(matchId));
                Assert.AreEqual(expectProcessed ? 1 : 0, notifier.Sent.Count);
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser(EthanPuuid, EthanDiscordId, TestChannelId);
            }
        }

        [TestMethod]
        public async Task Reactivation_DoesNotBackfillAndFriendsRecapPostsOnNextTick()
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
            var (fixture, matchId, _) = LoadRewrittenFixture(clock.GetUtcNow().UtcDateTime);
            DateTime old = clock.GetUtcNow().UtcDateTime.AddDays(-20);
            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Player01", "NA1", "na", EthanPuuid, EthanDiscordId,
                    next_poll_at: old, last_polled_at: old, expires_at: old));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));
                SeedUser(OreoZPuuid, "Player02", "TAG02", "na", OreoZDiscordId, TestChannelId);
                var (program, notifier, handler) = CreateProgram(fixture, clock, outboxEnabled: false);
                using (program)
                {
                    handler.AccountJson = $"{{\"status\":200,\"data\":{{\"puuid\":\"{EthanPuuid}\",\"region\":\"na\",\"account_level\":50,\"name\":\"Player01\",\"tag\":\"NA1\"}}}}";
                    var api = new ValorantApp.HenrikApi(new HttpClient(new LegacyWireHandler(handler)) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") }, NullLogger<BaseValorantProgram>.Instance);
                    var services = new ServiceCollection().AddSingleton<ILogger<BaseValorantProgram>>(NullLogger<BaseValorantProgram>.Instance).BuildServiceProvider();
                    var links = new LinkCommandService(program, api, services, NullLogger<LinkCommandService>.Instance);
                    Assert.IsTrue((await links.AddUser(EthanDiscordId, "Player01", "NA1", TestChannelId, 2)).Success);
                    Assert.IsNull(ValorantUsersExtension.GetRow(EthanPuuid)!.Last_polled_at);
                    Assert.IsNull(ValorantUsersExtension.GetRow(EthanPuuid)!.Next_poll_at);
                    await program.RunPollTickAsync();
                    Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(matchId, OreoZPuuid));
                    Assert.AreEqual(1, notifier.Sent.Count);
                    StringAssert.Contains(notifier.Sent[0].Text!, $"<@{OreoZDiscordId}>");
                }
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser(EthanPuuid, EthanDiscordId, TestChannelId);
                CleanUser(OreoZPuuid, OreoZDiscordId, TestChannelId);
            }
        }

        [TestMethod]
        public async Task Reactivation_SkipsExpiredMatchAfterRestartAndGapButPostsLaterMatch()
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
            var (expiredMatch, expiredId, _) = LoadRewrittenFixture(clock.GetUtcNow().UtcDateTime.AddHours(-2));
            string laterId = "reactivated-later-match-74";
            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Player01", "NA1", "na", EthanPuuid, EthanDiscordId,
                    expires_at: clock.GetUtcNow().UtcDateTime.AddHours(-3)));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));
                SeedUser(OreoZPuuid, "Player02", "TAG02", "na", OreoZDiscordId, TestChannelId);
                var (program, notifier, handler) = CreateProgram(expiredMatch, clock, outboxEnabled: false);
                using (program)
                {
                    await program.RunPollTickAsync();
                    Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(expiredId, OreoZPuuid));
                    Assert.IsFalse(MatchStatsExtension.MatchIdExistsForUser(expiredId, EthanPuuid));
                    Assert.AreEqual(1, notifier.Sent.Count);
                    handler.AccountJson = $"{{\"status\":200,\"data\":{{\"puuid\":\"{EthanPuuid}\",\"region\":\"na\",\"account_level\":50,\"name\":\"Player01\",\"tag\":\"NA1\"}}}}";
                    var api = new ValorantApp.HenrikApi(new HttpClient(new LegacyWireHandler(handler)) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") }, NullLogger<BaseValorantProgram>.Instance);
                    var services = new ServiceCollection().AddSingleton<ILogger<BaseValorantProgram>>(NullLogger<BaseValorantProgram>.Instance).BuildServiceProvider();
                    var links = new LinkCommandService(program, api, services, NullLogger<LinkCommandService>.Instance);
                    Assert.IsTrue((await links.AddUser(EthanDiscordId, "Player01", "NA1", TestChannelId, 2)).Success);
                    clock.Set(clock.GetUtcNow().AddMinutes(1));
                    await program.RunPollTickAsync();
                    Assert.IsTrue(handler.RequestedUrls.Any(url => url.Contains($"v4/by-puuid/matches/na/pc/{EthanPuuid}")));
                    Assert.IsFalse(MatchStatsExtension.MatchIdExistsForUser(expiredId, EthanPuuid));
                    Assert.AreEqual(1, notifier.Sent.Count);
                }
                var (restarted, restartedNotifier, restartedHandler) = CreateProgram(expiredMatch, clock, outboxEnabled: false);
                using (restarted)
                {
                    DateTime gap = clock.GetUtcNow().UtcDateTime.AddHours(-1);
                    ValorantUsersExtension.UpdatePollCursor(new[] { EthanPuuid }, gap, gap);
                    await restarted.RunPollTickAsync();
                    Assert.IsTrue(restartedHandler.RequestedUrls.Any(url => url.Contains($"v4/by-puuid/matches/na/pc/{EthanPuuid}") && url.Contains("size=10")));
                    Assert.IsFalse(MatchStatsExtension.MatchIdExistsForUser(expiredId, EthanPuuid));
                    Assert.AreEqual(0, restartedNotifier.Sent.Count);
                    var (laterJson, _, _) = LoadRewrittenFixture(clock.GetUtcNow().UtcDateTime.AddMinutes(1));
                    var root = JObject.Parse(laterJson);
                    root["data"]![0]!["metadata"]!["matchid"] = laterId;
                    restartedHandler.MatchesByPuuid[EthanPuuid] = root.ToString(Newtonsoft.Json.Formatting.None);
                    restartedHandler.MatchesByPuuid[OreoZPuuid] = root.ToString(Newtonsoft.Json.Formatting.None);
                    clock.Set(clock.GetUtcNow().AddMinutes(30));
                    DateTime recent = clock.GetUtcNow().UtcDateTime.AddMinutes(-1);
                    ValorantUsersExtension.UpdatePollCursor(new[] { EthanPuuid, OreoZPuuid }, recent, recent);
                    await restarted.RunPollTickAsync();
                    Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(laterId, EthanPuuid));
                    Assert.AreEqual(1, restartedNotifier.Sent.Count);
                }
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(expiredId);
                DevToolsExtension.DeleteMatchEverywhere(laterId);
                CleanUser(EthanPuuid, EthanDiscordId, TestChannelId);
                CleanUser(OreoZPuuid, OreoZDiscordId, TestChannelId);
            }
        }

        [TestMethod]
        public async Task PollTick_ExpiredPlayerIsExcludedFromFriendsNewMatchButKeepsOldStats()
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
            var (oldJson, oldId, _) = LoadRewrittenFixture(clock.GetUtcNow().UtcDateTime);
            string newId = "expiry-friend-match-74";
            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Player01", "NA1", "na", EthanPuuid, EthanDiscordId,
                    expires_at: clock.GetUtcNow().UtcDateTime.AddMinutes(1)));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(EthanPuuid, TestChannelId));
                SeedUser(OreoZPuuid, "Player02", "TAG02", "na", OreoZDiscordId, TestChannelId);
                var (program, notifier, handler) = CreateProgram(oldJson, clock, outboxEnabled: false);
                using (program)
                {
                    await program.RunPollTickAsync();
                    Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(oldId, EthanPuuid));
                    notifier.Sent.Clear();
                    while (handler.RequestedUrls.TryDequeue(out _)) { }
                    clock.Set(clock.GetUtcNow().AddMinutes(2));
                    var (newJson, _, _) = LoadRewrittenFixture(clock.GetUtcNow().UtcDateTime);
                    var root = JObject.Parse(newJson);
                    root["data"]![0]!["metadata"]!["matchid"] = newId;
                    handler.MatchesByPuuid[OreoZPuuid] = root.ToString(Newtonsoft.Json.Formatting.None);
                    await program.RunPollTickAsync();
                    Assert.IsFalse(ValorantUsersExtension.GetRow(EthanPuuid)!.Is_active);
                    Assert.IsFalse(handler.RequestedUrls.Any(url => url.Contains($"v4/by-puuid/matches/na/pc/{EthanPuuid}")));
                    Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(oldId, EthanPuuid));
                    Assert.IsFalse(MatchStatsExtension.MatchIdExistsForUser(newId, EthanPuuid));
                    Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(newId, OreoZPuuid));
                    Assert.AreEqual(1, notifier.Sent.Count);
                    StringAssert.Contains(notifier.Sent[0].Text!, $"<@{OreoZDiscordId}>");
                    Assert.IsFalse(notifier.Sent[0].Text!.Contains($"<@{EthanDiscordId}>"));
                }
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(oldId);
                DevToolsExtension.DeleteMatchEverywhere(newId);
                CleanUser(EthanPuuid, EthanDiscordId, TestChannelId);
                CleanUser(OreoZPuuid, OreoZDiscordId, TestChannelId);
            }
        }

        [TestMethod]
        public async Task PollTick_TwoTrackedUsersInSameMatch_PostsOneCombinedRecap()
        {
            DateTime matchTime = new(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day, DateTime.UtcNow.Hour, DateTime.UtcNow.Minute, 0, DateTimeKind.Utc);
            var (fixtureJson, matchId, epoch) = LoadRewrittenFixture(matchTime);

            try
            {
                SeedUser(EthanPuuid, "Player01", "NA1", "na", EthanDiscordId, TestChannelId);
                SeedUser(OreoZPuuid, "Player02", "TAG02", "na", OreoZDiscordId, TestChannelId);
                var (program, notifier, _) = CreateProgram(fixtureJson);

                await program.RunPollTickAsync();

                Assert.IsTrue(MatchesExtension.MatchIdExists(matchId));
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(matchId, EthanPuuid));
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(matchId, OreoZPuuid));

                // SendMatchRecap sends exactly ONE combined recap embed
                Assert.AreEqual(1, notifier.Sent.Count, "Exactly one combined embed should be posted");
                var sent = notifier.Sent[0];
                Assert.AreEqual(TestChannelId, sent.ChannelId);
                StringAssert.Contains(sent.Text, $"<@{EthanDiscordId}>");
                StringAssert.Contains(sent.Text, $"<@{OreoZDiscordId}>");

                var embed = sent.Embed;
                Assert.AreEqual("Swiftplay - Ascent", embed.Title);
                // Combined embed contains 2 player fields (sorted by score descending: OreoZ first, Ethan second) + 1 match info field
                Assert.AreEqual(3, embed.Fields.Length);
                StringAssert.Contains(embed.Fields[0].Name, "Player02");
                StringAssert.Contains(embed.Fields[1].Name, "Player01");
                Assert.AreEqual($"__{new string(' ', 40)}__\n\nMatch Stats", embed.Fields[2].Name);
                Assert.AreEqual($"<t:{epoch}:f>, 11 minutes\nRounds 3 : 5\nAverage Ranks <:unr:1214734089165475850> : <:unr:1214734089165475850>", embed.Fields[2].Value);
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanUser(EthanPuuid, EthanDiscordId, TestChannelId);
                CleanUser(OreoZPuuid, OreoZDiscordId, TestChannelId);
            }
        }

        // #287: a friend's last match contains both players, one of them has a newer match of their own. Both must post.
        [TestMethod]
        public async Task PollTick_PlayerWithTwoNewMatches_PostsBothOldestFirst()
        {
            var (olderJson, olderId, olderEpoch) = LoadRewrittenFixture(DateTime.UtcNow.AddHours(-3));
            var (newerFixture, _, newerEpoch) = LoadRewrittenFixture(DateTime.UtcNow.AddHours(-1));
            string newerId = "bbbbbbbb-0000-4000-8000-000000000287";
            string newerJson = newerFixture.Replace(olderId, newerId).Replace(OreoZPuuid, "cccccccc-0000-4000-8000-000000000287");

            try
            {
                SeedUser(EthanPuuid, "Player01", "NA1", "na", EthanDiscordId, TestChannelId);
                SeedUser(OreoZPuuid, "Player02", "TAG02", "na", OreoZDiscordId, TestChannelId);
                var (program, notifier, handler) = CreateProgram(olderJson);
                handler.MatchesByPuuid[EthanPuuid] = newerJson;

                await program.RunPollTickAsync();

                Assert.AreEqual(2, notifier.Sent.Count, "One recap per match");
                StringAssert.EndsWith(notifier.Sent[0].Embed.Url, olderId);
                StringAssert.EndsWith(notifier.Sent[1].Embed.Url, newerId);
                StringAssert.Contains(notifier.Sent[0].Text, $"<@{EthanDiscordId}>");
                Assert.AreEqual($"<@{EthanDiscordId}>", notifier.Sent[1].Text);
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(olderId);
                DevToolsExtension.DeleteMatchEverywhere(newerId);
                CleanUser(EthanPuuid, EthanDiscordId, TestChannelId);
                CleanUser(OreoZPuuid, OreoZDiscordId, TestChannelId);
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task PollTick_TwoCompetitiveMatchesForPlayer_StreakIncludesEarlierMatch(bool outboxEnabled)
        {
            const string friendPuuid = "aaaaaaaa-0000-4000-8000-000000000550";
            const ulong friendDiscordId = 444555666UL;
            const string historyId = "bbbbbbbb-0000-4000-8000-000000000651";
            const string olderId = "bbbbbbbb-0000-4000-8000-000000000652";
            const string newerId = "bbbbbbbb-0000-4000-8000-000000000653";
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
            string path = File.Exists(Path.Combine("../../../MockJsonResponse", "Matches_11_4_2023.json"))
                ? Path.Combine("../../../MockJsonResponse", "Matches_11_4_2023.json")
                : Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse", "Matches_11_4_2023.json");
            string Fixture(string id, DateTime time, bool includeFriend)
            {
                var root = JObject.Parse(File.ReadAllText(path));
                var match = root["data"]![0]!;
                match["metadata"]!["matchid"] = id;
                match["metadata"]!["game_start"] = new DateTimeOffset(time).ToUnixTimeSeconds();
                match["metadata"]!["game_start_patched"] = time.ToString("dddd, MMMM d, yyyy h:mm tt", CultureInfo.InvariantCulture);
                foreach (var player in match["players"]!["all_players"]!)
                {
                    player["currenttier"] = 0;
                    if (!includeFriend && player["puuid"]!.ToString() == friendPuuid)
                        player["puuid"] = "cccccccc-0000-4000-8000-000000000650";
                }
                return root.ToString(Newtonsoft.Json.Formatting.None);
            }

            DateTime now = clock.GetUtcNow().UtcDateTime;
            string olderJson = Fixture(olderId, now.AddHours(-2), true);
            string newerJson = Fixture(newerId, now.AddHours(-1), false);
            long historyStart = clock.GetUtcNow().AddHours(-3).ToUnixTimeSeconds();
            try
            {
                SeedUser(EthanPuuid, "Player01", "NA1", "na", EthanDiscordId, TestChannelId);
                SeedUser(friendPuuid, "Player02", "TAG02", "na", friendDiscordId, TestChannelId);
                MatchesExtension.InsertRow(new Matches(historyId, "Lotus", "Competitive", "", 1000, historyStart, DateTime.UnixEpoch, 21, 13, 8, 0, 0, true, ""));
                MatchStatsExtension.InsertRow(new MatchStats(historyId, EthanPuuid, "Lotus", "Competitive", 21, "Skye", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 100, 0, 0, 0, 0, 0, 0, 0, 1000, DateTime.UnixEpoch, false, 1, "Blue", 0, true));
                var (program, notifier, handler) = CreateProgram(olderJson, clock, outboxEnabled: outboxEnabled);
                using (program)
                {
                    handler.MatchesByPuuid[EthanPuuid] = newerJson;
                    await program.RunPollTickAsync();
                    Assert.IsTrue(handler.RequestedUrls.Any(u => u.Contains(EthanPuuid) && u.Contains("v4/by-puuid/matches")));
                    Assert.IsTrue(handler.RequestedUrls.Any(u => u.Contains(friendPuuid) && u.Contains("v4/by-puuid/matches")));
                    Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(olderId, EthanPuuid));
                    Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(newerId, EthanPuuid));
                    Assert.AreEqual(outboxEnabled ? 2 : 0, OutboxExtension.GetAllRows().Count(r => r.Kind == Outbox.KindMatchRecap));
                    if (outboxEnabled) await program.RunOutboxDispatchAsync();
                    Assert.AreEqual(2, notifier.Sent.Count);
                    var older = notifier.Sent.Single(m => m.Embed.Url.EndsWith(olderId));
                    var newer = notifier.Sent.Single(m => m.Embed.Url.EndsWith(newerId));
                    string olderPlayer = older.Embed.Fields.Single(f => f.Name.Contains("Player01")).Value;
                    string newerPlayer = newer.Embed.Fields.Single(f => f.Name.Contains("Player01")).Value;
                    Assert.IsFalse(olderPlayer.Contains("streak:"));
                    StringAssert.Contains(newerPlayer, "Win streak: 3");
                }
            }
            finally
            {
                OutboxExtension.DeleteAllRows();
                DevToolsExtension.DeleteMatchEverywhere(historyId);
                DevToolsExtension.DeleteMatchEverywhere(olderId);
                DevToolsExtension.DeleteMatchEverywhere(newerId);
                CleanUser(EthanPuuid, EthanDiscordId, TestChannelId);
                CleanUser(friendPuuid, friendDiscordId, TestChannelId);
            }
        }

        [TestMethod]
        public async Task PollTick_RecordsLastMatchDbSizeAndRecapDelayMetrics()
        {
            global::ValorantApp.ValorantApp.ConfigureMeterAdapter();
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
            // Fixture game_length is 676s, so match starts 676 + 45s before clock -> match ends 45s before recap send.
            DateTime matchTime = clock.GetUtcNow().UtcDateTime.AddSeconds(-676 - 45);
            var (fixtureJson, matchId, _) = LoadRewrittenFixture(matchTime);
            var (olderFixture, _, _) = LoadRewrittenFixture(clock.GetUtcNow().UtcDateTime.AddHours(-2));
            string olderMatchId = "bbbbbbbb-0000-4000-8000-000000000321";
            string olderJson = olderFixture.Replace(matchId, olderMatchId);

            try
            {
                SeedUser(EthanPuuid, "Player01", "NA1", "na", EthanDiscordId, TestChannelId);
                var (program, _, handler) = CreateProgram(fixtureJson, clock);
                int touchCallbackCount = 0;
                program.SetCounterTouchCallback(() => touchCallbackCount++);

                long? lastMatchAfter = null;
                long? dbSize = null;
                var recapDelays = new List<double>();
                using var listener = new MeterListener();
                listener.InstrumentPublished = (i, l) =>
                {
                    if (i.Meter == program.Meter) l.EnableMeasurementEvents(i);
                };
                listener.SetMeasurementEventCallback<long>((i, v, _, _) =>
                {
                    if (i.Name == "match.last.found.timestamp") lastMatchAfter = v;
                    if (i.Name == "db.size.bytes") dbSize = v;
                });
                listener.SetMeasurementEventCallback<double>((i, v, _, _) =>
                {
                    if (i.Name == "match.recap.delay") recapDelays.Add(v);
                });
                listener.Start();
                await ExportAsync();

                listener.RecordObservableInstruments();
                Assert.IsNull(lastMatchAfter, "No match timestamp should be emitted when the DB has no matches");
                Assert.IsNotNull(dbSize);
                Assert.IsTrue(dbSize > 0, "SQLite DB size should be positive");

                await program.RunPollTickAsync();
                listener.RecordObservableInstruments();

                long expectedEndUnix = clock.GetUtcNow().ToUnixTimeSeconds() - 45;
                Assert.AreEqual(expectedEndUnix, lastMatchAfter);
                Assert.AreEqual(1, touchCallbackCount, "Poll tick must re-touch external counters to prevent 1-day expiration");
                Assert.AreEqual(1, recapDelays.Count);
                Assert.AreEqual(45.0, recapDelays[0], 0.001);

                // Finding an older match later must never move match.last.found.timestamp backwards.
                handler.MatchesByPuuid[EthanPuuid] = olderJson;
                await program.RunPollTickAsync();
                listener.RecordObservableInstruments();
                Assert.AreEqual(expectedEndUnix, lastMatchAfter);

                string scrape = await ExportAsync();
                StringAssert.Contains(scrape, "valorantapp_db_size_bytes ");
                StringAssert.Contains(scrape, "valorantapp_match_last_found_timestamp ");
                StringAssert.Contains(scrape, "valorantapp_match_recap_delay_bucket{le=\"60\"}");

                // Restarting a program against the populated DB initializes match.last.found.timestamp to the same value.
                using var restarted = new BaseValorantProgram(new RecordingNotifier(), Mock.Of<ValorantApp.IHenrikApi>(), NullLogger<BaseValorantProgram>.Instance, clock);
                long? restartedLastMatch = null;
                using var restartedListener = new MeterListener();
                restartedListener.InstrumentPublished = (i, l) => { if (i.Meter == restarted.Meter && i.Name == "match.last.found.timestamp") l.EnableMeasurementEvents(i); };
                restartedListener.SetMeasurementEventCallback<long>((_, v, _, _) => restartedLastMatch = v);
                restartedListener.Start();
                restartedListener.RecordObservableInstruments();
                Assert.AreEqual(expectedEndUnix, restartedLastMatch);
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                DevToolsExtension.DeleteMatchEverywhere(olderMatchId);
                CleanUser(EthanPuuid, EthanDiscordId, TestChannelId);
            }
        }

        [TestMethod]
        public void GetDatabaseSizeBytes_IncludesWalAndNeverThrows()
        {
            string dir = Path.Combine(Path.GetTempPath(), $"val-dbsize-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            string dbPath = Path.Combine(dir, "test.db");
            string walPath = dbPath + "-wal";

            try
            {
                File.WriteAllBytes(dbPath, new byte[1024]);
                Assert.AreEqual(1024L, BaseValorantProgram.GetDatabaseSizeBytes($"Data Source={dbPath}"));

                File.WriteAllBytes(walPath, new byte[512]);
                Assert.AreEqual(1536L, BaseValorantProgram.GetDatabaseSizeBytes($"Data Source={dbPath}"));

                Assert.AreEqual(0L, BaseValorantProgram.GetDatabaseSizeBytes("Data Source=:memory:"));
                Assert.AreEqual(0L, BaseValorantProgram.GetDatabaseSizeBytes($"Data Source={Path.Combine(dir, "missing.db")}"));
                Assert.AreEqual(0L, BaseValorantProgram.GetDatabaseSizeBytes("not a valid connection string ===;"));
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        #endregion
    }
}
