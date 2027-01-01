using Discord;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.Net;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.DiscordBot;
using ValorantApp.Valorant;

namespace ValorantAppTests
{
    [TestClass]
    [DoNotParallelize] // shares temp SQLite DB
    public class PollConcurrencyE2ETests
    {
        private const string Puuid1 = "00000000-0000-4000-8000-000000001621";
        private const string Puuid2 = "00000000-0000-4000-8000-000000001622";
        private const ulong Discord1 = 162001UL;
        private const ulong Discord2 = 162002UL;
        private const ulong Channel1 = 162101UL;
        private const ulong Channel2 = 162102UL;
        private const ulong Channel3 = 162103UL;
        private const string MatchId1 = "val162-match-001";
        private const string MatchId2 = "val162-match-002";

        private static readonly DateTime Now = new(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);

        private static string LoadMatchJson(string matchId, string puuid, string? mode = null, int? currentTier = null)
        {
            string path = File.Exists(Path.Combine("../../../MockJsonResponse", "Matches_10_31_2023.json"))
                ? Path.Combine("../../../MockJsonResponse", "Matches_10_31_2023.json")
                : Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse", "Matches_10_31_2023.json");

            DateTime matchTime = Now.AddMinutes(-30);
            var root = JObject.Parse(File.ReadAllText(path));
            var match = root["data"]![0]!;
            match["metadata"]!["matchid"] = matchId;
            match["metadata"]!["game_start"] = new DateTimeOffset(matchTime).ToUnixTimeSeconds();
            match["metadata"]!["game_start_patched"] = matchTime.ToString("dddd, MMMM d, yyyy h:mm tt", CultureInfo.InvariantCulture);
            if (mode != null)
            {
                match["metadata"]!["mode"] = mode;
            }
            match["players"]!["all_players"]![0]!["puuid"] = puuid;
            if (currentTier.HasValue)
            {
                match["players"]!["all_players"]![0]!["currenttier"] = currentTier.Value;
            }
            return root.ToString(Newtonsoft.Json.Formatting.None);
        }

        private static string BuildMmrHistoryJson(string matchId, int newTier)
        {
            string path = File.Exists(Path.Combine("../../../MockJsonResponse", "MmrHistory.json"))
                ? Path.Combine("../../../MockJsonResponse", "MmrHistory.json")
                : Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse", "MmrHistory.json");

            var root = JObject.Parse(File.ReadAllText(path));
            var entry = root["data"]![0]!;
            entry["match_id"] = matchId;
            entry["currenttier"] = newTier;
            return root.ToString(Newtonsoft.Json.Formatting.None);
        }

        private static BaseValorantProgram CreateProgram(
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond,
            IDiscordNotifier? notifier = null,
            ILogger<BaseValorantProgram>? logger = null)
        {
            var client = new HttpClient(new LegacyWireHandler(new AsyncStubHandler(respond))) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
            var api = new ValorantApp.HenrikApi(client, logger ?? NullLogger<BaseValorantProgram>.Instance);
            return new BaseValorantProgram(
                notifier ?? new RecordingNotifier(),
                api,
                logger ?? NullLogger<BaseValorantProgram>.Instance,
                new FixedTimeProvider(Now),
                outboxEnabled: false);
        }

        private static void SeedUser(string puuid, string name, ulong discordId, params ulong[] channelIds)
        {
            ValorantUsersExtension.InsertRow(new ValorantUsers(name, "NA1", "na", puuid, discordId));
            foreach (ulong ch in channelIds)
            {
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuid, ch));
            }
        }

        private static void CleanUser(string puuid, ulong discordId, params ulong[] channelIds)
        {
            foreach (ulong ch in channelIds)
            {
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(puuid, ch));
            }
            ValorantUsersExtension.DeleteRow(puuid, discordId);
        }

        private static HttpResponseMessage JsonResponse(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

        private static HttpResponseMessage NotFound() =>
            new(HttpStatusCode.NotFound) { Content = new StringContent("{\"status\":404,\"message\":\"Not Found\"}", System.Text.Encoding.UTF8, "application/json") };

        [TestMethod]
        [Timeout(30000)]
        public async Task ReloadFromDB_WhileTickHangsInHttp_CompletesPromptly()
        {
            var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SeedUser(Puuid1, "ConcOne", Discord1);
            try
            {
                using var program = CreateProgram(async (_, ct) =>
                {
                    requested.TrySetResult();
                    await release.Task.WaitAsync(ct);
                    return NotFound();
                });

                Task tick = program.RunPollTickAsync();
                try
                {
                    await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await program.ReloadFromDB().WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.IsFalse(tick.IsCompleted);
                }
                finally
                {
                    release.TrySetResult();
                    await tick.WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
            finally
            {
                CleanUser(Puuid1, Discord1);
            }
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task GetValorantUser_WhileReloadFromDBRunsConcurrently_NeverReturnsNull()
        {
            SeedUser(Puuid1, "ConcOne", Discord1);
            try
            {
                using var program = CreateProgram((_, _) => Task.FromResult(NotFound()));
                var reloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var stop = new CancellationTokenSource();
                int reloads = 0;

                Task reloader = Task.Run(async () =>
                {
                    reloadStarted.TrySetResult();
                    while (!stop.IsCancellationRequested)
                    {
                        await program.ReloadFromDB();
                        Interlocked.Increment(ref reloads);
                    }
                });

                int reads = 0;
                try
                {
                    await reloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    int initialReloads = Volatile.Read(ref reloads);
                    while (!reloader.IsCompleted && (reads < 100 || Volatile.Read(ref reloads) - initialReloads < 100))
                    {
                        Assert.IsNotNull(program.GetValorantUser(Puuid1), $"GetValorantUser returned null on read {reads}");
                        reads++;
                    }
                }
                finally
                {
                    stop.Cancel();
                    await reloader;
                }

                Assert.IsTrue(reads > 0);
                Assert.IsNotNull(program.GetValorantUser(Puuid1));
            }
            finally
            {
                CleanUser(Puuid1, Discord1);
            }
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task TierChange_AddChannelIdDuringMessageLoop_FinishesAndPostsToAllOriginalChannels()
        {
            string match1 = LoadMatchJson(MatchId1, Puuid1, mode: "Competitive", currentTier: 21);
            string mmr1 = BuildMmrHistoryJson(MatchId1, newTier: 22);
            BaseValorantProgram? programRef = null;
            bool added = false;
            var tierChannels = new List<ulong>();

            var notifier = new CallbackNotifier((channelId, _, embed) =>
            {
                if (embed.Title?.Contains('#') == true)
                {
                    tierChannels.Add(channelId);
                    if (!added)
                    {
                        added = true;
                        programRef!.GetValorantUser(Puuid1)!.AddChannelId(Channel3);
                    }
                }
            });

            SeedUser(Puuid1, "ConcOne", Discord1, Channel1, Channel2);
            try
            {
                using var program = CreateProgram((req, _) =>
                {
                    string url = req.RequestUri?.ToString() ?? string.Empty;
                    if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase))
                    {
                        return Task.FromResult(JsonResponse(match1));
                    }
                    if (url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase))
                    {
                        return Task.FromResult(JsonResponse(mmr1));
                    }
                    return Task.FromResult(NotFound());
                }, notifier);
                programRef = program;

                await program.RunPollTickAsync();

                Assert.IsTrue(added);
                CollectionAssert.AreEquivalent(new[] { Channel1, Channel2 }, tierChannels);
                CollectionAssert.Contains(program.GetValorantUser(Puuid1)!.ChannelIds.ToList(), Channel3);
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(MatchId1);
                CleanUser(Puuid1, Discord1, Channel1, Channel2, Channel3);
            }
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task PollTick_DeadlineTripped_PostsStoredMatchAdvancesCursorLogsOnceAndCountsFailed()
        {
            string match1 = LoadMatchJson(MatchId1, Puuid1);
            string match2 = LoadMatchJson(MatchId2, Puuid2, mode: "Competitive", currentTier: 0);
            var secondMmrArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var notifier = new RecordingNotifier();
            var logger = new LevelListLogger<BaseValorantProgram>();

            SeedUser(Puuid1, "ConcOne", Discord1, Channel1);
            SeedUser(Puuid2, "ConcTwo", Discord2, Channel1);
            try
            {
                using var program = CreateProgram(async (req, ct) =>
                {
                    string url = req.RequestUri?.ToString() ?? string.Empty;
                    if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase))
                    {
                        return JsonResponse(url.Contains(Puuid1) ? match1 : match2);
                    }
                    if (url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase) && url.Contains(Puuid2))
                    {
                        secondMmrArrived.TrySetResult();
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    return NotFound();
                }, notifier, logger);

                program.TickDeadline = TimeSpan.FromSeconds(3);
                await program.RunPollTickAsync();

                Assert.IsTrue(secondMmrArrived.Task.IsCompleted, "Second player MMR request should have started");
                Assert.AreEqual(1, notifier.Sent.Count);
                Assert.AreEqual($"<@{Discord1}>", notifier.Sent[0].Text);
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(MatchId1, Puuid1));
                Assert.IsFalse(MatchStatsExtension.MatchIdExistsForUser(MatchId2, Puuid2));

                Assert.IsNotNull(ValorantUsersExtension.GetRow(Puuid1)!.Last_polled_at);
                Assert.IsNotNull(ValorantUsersExtension.GetRow(Puuid2)!.Last_polled_at);

                var deadlineErrors = logger.Entries
                    .Where(e => e.Level == LogLevel.Error && e.Message.Contains("deadline", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                Assert.AreEqual(1, deadlineErrors.Count, "Expected exactly one deadline error log");
                StringAssert.Contains(deadlineErrors[0].Message, "1 of 2 players");

                var finishedLine = logger.Entries.Single(e => e.Message.Contains("Poll tick finished"));
                StringAssert.Contains(finishedLine.Message, "1 failed.");
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(MatchId1);
                DevToolsExtension.DeleteMatchEverywhere(MatchId2);
                CleanUser(Puuid1, Discord1, Channel1);
                CleanUser(Puuid2, Discord2, Channel1);
            }
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task PollTick_FirstPlayerHangsOnDeadline_NextTickProcessesLaterPlayerFirst()
        {
            string match1 = LoadMatchJson(MatchId1, Puuid1, mode: "Competitive", currentTier: 0);
            string match2 = LoadMatchJson(MatchId2, Puuid2);
            var notifier = new RecordingNotifier();

            SeedUser(Puuid1, "ConcOne", Discord1, Channel1);
            SeedUser(Puuid2, "ConcTwo", Discord2, Channel1);
            try
            {
                using var program = CreateProgram(async (req, ct) =>
                {
                    string url = req.RequestUri?.ToString() ?? string.Empty;
                    if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase))
                    {
                        return JsonResponse(url.Contains(Puuid1) ? match1 : match2);
                    }
                    if (url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase) && url.Contains(Puuid1))
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    return NotFound();
                }, notifier);

                program.TickDeadline = TimeSpan.FromSeconds(3);

                await program.RunPollTickAsync();
                Assert.IsFalse(MatchStatsExtension.MatchIdExistsForUser(MatchId2, Puuid2));

                await program.RunPollTickAsync();
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(MatchId2, Puuid2));
                Assert.IsTrue(notifier.Sent.Any(s => s.Text == $"<@{Discord2}>"));
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(MatchId1);
                DevToolsExtension.DeleteMatchEverywhere(MatchId2);
                CleanUser(Puuid1, Discord1, Channel1);
                CleanUser(Puuid2, Discord2, Channel1);
            }
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task RunPollTickAsync_SecondTickWhileRunning_ReturnsWithoutHttpCall()
        {
            var firstRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int requests = 0;
            var logger = new LevelListLogger<BaseValorantProgram>();

            SeedUser(Puuid1, "ConcOne", Discord1);
            try
            {
                using var program = CreateProgram(async (_, ct) =>
                {
                    Interlocked.Increment(ref requests);
                    firstRequested.TrySetResult();
                    await release.Task.WaitAsync(ct);
                    return NotFound();
                }, logger: logger);

                Task firstTick = program.RunPollTickAsync();
                try
                {
                    await firstRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));

                    await program.RunPollTickAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.AreEqual(1, Volatile.Read(ref requests));
                    Assert.IsTrue(logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("still running", StringComparison.OrdinalIgnoreCase)));
                }
                finally
                {
                    release.TrySetResult();
                    await firstTick.WaitAsync(TimeSpan.FromSeconds(10));
                }

                Assert.IsTrue(firstTick.IsCompletedSuccessfully);
                Assert.AreEqual(1, Volatile.Read(ref requests));
            }
            finally
            {
                CleanUser(Puuid1, Discord1);
            }
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task DailyLoop_EarlyWakeAndExactly11_RunsOncePerDay()
        {
            var clock = new FixedTimeProvider(new DateTime(2026, 11, 23, 10, 59, 59, 900, DateTimeKind.Utc));
            var notifier = new RecordingNotifier(); // the daily job sets the bot status once per run
            using var program = new BaseValorantProgram(notifier, Moq.Mock.Of<ValorantApp.IHenrikApi>(), NullLogger<BaseValorantProgram>.Instance, clock, outboxEnabled: false);

            program.Start(TimeSpan.FromMinutes(5));
            await Task.Delay(TimeSpan.FromMilliseconds(700));
            Assert.AreEqual(0, notifier.Statuses.Count, "The delay is over but the clock is still before 11:00");

            clock.Set(new DateTime(2026, 11, 23, 11, 0, 0, DateTimeKind.Utc));
            Assert.IsTrue(SpinWait.SpinUntil(() => notifier.Statuses.Count > 0, TimeSpan.FromSeconds(10)));
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            Assert.AreEqual(1, notifier.Statuses.Count);
        }

        private sealed class AsyncStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                respond(request, cancellationToken);
        }

        private sealed class CallbackNotifier(Action<ulong, string?, Embed> onSend) : IDiscordNotifier
        {
            public int GuildCount => 1;

            public Task<ulong?> SendEmbedAsync(ulong channelId, string? text, EmbedBuilder embed)
            {
                onSend(channelId, text, embed.Build());
                return Task.FromResult<ulong?>(1UL);
            }

            public Task<bool> EditEmbedAsync(ulong channelId, ulong messageId, EmbedBuilder embed) => Task.FromResult(false);

            public Task SetStatusAsync(string text) => Task.CompletedTask;
        }

        private sealed class LevelListLogger<T> : ILogger<T>
        {
            public List<(LogLevel Level, string Message)> Entries { get; } = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (Entries)
                {
                    Entries.Add((logLevel, formatter(state, exception)));
                }
            }
        }
    }
}
