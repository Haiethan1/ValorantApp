using Discord;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.DiscordBot;
using ValorantApp.Valorant;

namespace ValorantAppTests
{
    [TestClass]
    [DoNotParallelize] // shares temp SQLite DB and static queue lock
    public class ShutdownE2ETests
    {
        private const string Puuid1 = "00000000-0000-4000-8000-000000000901";
        private const string Puuid2 = "00000000-0000-4000-8000-000000000902";
        private const ulong Discord1 = 910001UL;
        private const ulong Discord2 = 910002UL;
        private const ulong Channel1 = 920001UL;
        private const string MatchId1 = "shutdown-match-001";
        private const string MatchId2 = "shutdown-match-002";

        private static readonly DateTime Now = new(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);

        private static string LoadMatchJson(string matchId, string puuid, bool competitive = false, int? currentTier = null)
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
            if (competitive)
            {
                match["metadata"]!["mode"] = "Competitive";
            }
            var player = match["players"]!["all_players"]![0]!;
            player["puuid"] = puuid;
            if (currentTier.HasValue)
            {
                player["currenttier"] = currentTier.Value;
            }
            return root.ToString(Newtonsoft.Json.Formatting.None);
        }

        private static BaseValorantProgram CreateProgram(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond, IDiscordNotifier? notifier = null, bool outboxEnabled = false)
        {
            var client = new HttpClient(new LegacyWireHandler(new AsyncStubHandler(respond))) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
            var api = new ValorantApp.HenrikApi(client, NullLogger<BaseValorantProgram>.Instance);
            return new BaseValorantProgram(notifier ?? new RecordingNotifier(), api, NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(Now), outboxEnabled: outboxEnabled);
        }

        private static void SeedUser(string puuid, string name, ulong discordId, ulong? channelId = null)
        {
            ValorantUsersExtension.InsertRow(new ValorantUsers(name, "NA1", "na", puuid, discordId));
            if (channelId is ulong ch)
            {
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuid, ch));
            }
        }

        private static void CleanUser(string puuid, ulong discordId, ulong? channelId = null)
        {
            if (channelId is ulong ch)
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
        public async Task PollTick_WhileFetchIsPending_DoesNotBlockTheCaller()
        {
            var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SeedUser(Puuid1, "ShutdownOne", Discord1);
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
                    Assert.IsFalse(tick.IsCompleted);
                }
                finally
                {
                    release.TrySetResult();
                    await tick.WaitAsync(TimeSpan.FromSeconds(10));
                }

                Assert.IsTrue(tick.IsCompletedSuccessfully);
            }
            finally
            {
                CleanUser(Puuid1, Discord1);
            }
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task StopAsync_DuringHungFetch_ReturnsPromptly()
        {
            var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int requests = 0;
            SeedUser(Puuid1, "ShutdownOne", Discord1);
            try
            {
                using var program = CreateProgram(async (_, ct) =>
                {
                    Interlocked.Increment(ref requests);
                    requested.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return NotFound();
                });

                program.Start(TimeSpan.Zero, TimeSpan.FromMinutes(5));
                await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));

                var sw = Stopwatch.StartNew();
                await program.StopAsync(TimeSpan.FromSeconds(10));
                sw.Stop();

                Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(5), $"StopAsync took {sw.Elapsed}");
                Assert.IsNull(ValorantUsersExtension.GetRow(Puuid1)!.Last_polled_at);
                Assert.AreEqual(1, Volatile.Read(ref requests));
            }
            finally
            {
                CleanUser(Puuid1, Discord1);
            }
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task StopAsync_MidBatch_StillPostsTheStoredMatch()
        {
            string match1 = LoadMatchJson(MatchId1, Puuid1);
            string match2 = LoadMatchJson(MatchId2, Puuid2, competitive: true, currentTier: 0);
            var secondMmrArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool hangSecondMmr = true;
            var notifier = new RecordingNotifier();

            SeedUser(Puuid1, "ShutdownOne", Discord1, Channel1);
            SeedUser(Puuid2, "ShutdownTwo", Discord2, Channel1);
            try
            {
                using var program = CreateProgram(async (req, ct) =>
                {
                    string url = req.RequestUri?.ToString() ?? string.Empty;
                    if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase))
                    {
                        return JsonResponse(url.Contains(Puuid1) ? match1 : match2);
                    }
                    if (hangSecondMmr && url.Contains("v2/by-puuid/mmr-history", StringComparison.OrdinalIgnoreCase) && url.Contains(Puuid2))
                    {
                        secondMmrArrived.TrySetResult();
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    return NotFound();
                }, notifier);

                program.Start(TimeSpan.Zero, TimeSpan.FromMinutes(5));
                await secondMmrArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await program.StopAsync(TimeSpan.FromSeconds(10));

                Assert.AreEqual(1, notifier.Sent.Count);
                Assert.AreEqual($"<@{Discord1}>", notifier.Sent[0].Text);
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(MatchId1, Puuid1));
                Assert.IsFalse(MatchStatsExtension.MatchIdExistsForUser(MatchId2, Puuid2));

                hangSecondMmr = false;
                await program.RunPollTickAsync();

                Assert.AreEqual(2, notifier.Sent.Count);
                Assert.AreEqual($"<@{Discord2}>", notifier.Sent[1].Text);
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(MatchId2, Puuid2));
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
        public async Task StopAsync_WaitsForARecapBeingSent()
        {
            string match1 = LoadMatchJson(MatchId1, Puuid1);
            var sendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sendFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var notifier = new BlockingNotifier(sendStarted, releaseSend, sendFinished);

            SeedUser(Puuid1, "ShutdownOne", Discord1, Channel1);
            try
            {
                using var program = CreateProgram((req, _) =>
                {
                    string url = req.RequestUri?.ToString() ?? string.Empty;
                    return Task.FromResult(url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase)
                        ? JsonResponse(match1)
                        : NotFound());
                }, notifier);

                program.Start(TimeSpan.Zero, TimeSpan.FromMinutes(5));
                await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Gives up when the work outlasts the timeout.
                await program.StopAsync(TimeSpan.FromMilliseconds(200)).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsFalse(sendFinished.Task.IsCompleted);

                Task stop = program.StopAsync(TimeSpan.FromSeconds(10));
                try
                {
                    await Assert.ThrowsExactlyAsync<TimeoutException>(() => stop.WaitAsync(TimeSpan.FromMilliseconds(500)));
                }
                finally
                {
                    releaseSend.TrySetResult();
                    await stop.WaitAsync(TimeSpan.FromSeconds(10));
                }

                Assert.IsTrue(sendFinished.Task.IsCompleted);
            }
            finally
            {
                releaseSend.TrySetResult();
                DevToolsExtension.DeleteMatchEverywhere(MatchId1);
                CleanUser(Puuid1, Discord1, Channel1);
            }
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task StopAsync_DuringOutboxDispatch_FinishesTheRowAndKeepsTheRestPending()
        {
            var sendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sendFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string nowIso = OutboxExtension.FormatUtc(Now);
            OutboxExtension.DeleteAllRows();
            try
            {
                OutboxExtension.InsertRows(new[] { "shutdown-row-1", "shutdown-row-2" }.Select(key => new Outbox(
                    kind: Outbox.KindMatchRecap,
                    target_channel_id: Channel1,
                    payload_json: OutboxEmbedPayload.FromEmbedBuilder(null, new EmbedBuilder().WithTitle(key)).ToJson(),
                    dedupe_key: key,
                    status: Outbox.StatusPending,
                    attempts: 0,
                    next_attempt_at: nowIso,
                    last_error: null,
                    created_at: nowIso,
                    sent_at: null)).ToList());

                using var program = CreateProgram((_, _) => Task.FromResult(NotFound()), new BlockingNotifier(sendStarted, releaseSend, sendFinished), outboxEnabled: true);
                program.Start(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
                await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));

                Task stop = program.StopAsync(TimeSpan.FromSeconds(10));
                await Task.Delay(200);
                releaseSend.TrySetResult();
                await stop.WaitAsync(TimeSpan.FromSeconds(10));

                CollectionAssert.AreEquivalent(
                    new[] { Outbox.StatusSent, Outbox.StatusPending },
                    OutboxExtension.GetAllRows().Select(r => r.Status).ToArray());
            }
            finally
            {
                releaseSend.TrySetResult();
                OutboxExtension.DeleteAllRows();
            }
        }

        [TestMethod]
        [Timeout(30000)]
        public async Task NextPoll_StartsAFullIntervalAfterASlowTickFinishes()
        {
            var firstArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int requests = 0;

            SeedUser(Puuid1, "ShutdownOne", Discord1);
            try
            {
                using var program = CreateProgram(async (_, ct) =>
                {
                    int n = Interlocked.Increment(ref requests);
                    if (n == 1)
                    {
                        firstArrived.TrySetResult();
                        await releaseFirst.Task.WaitAsync(ct);
                    }
                    else if (n == 2)
                    {
                        secondArrived.TrySetResult();
                    }
                    return NotFound();
                });

                program.Start(TimeSpan.Zero, TimeSpan.FromSeconds(1));
                try
                {
                    await firstArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await Task.Delay(TimeSpan.FromMilliseconds(1500));

                    var sw = Stopwatch.StartNew();
                    releaseFirst.TrySetResult();
                    await secondArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    sw.Stop();

                    Assert.IsTrue(sw.Elapsed >= TimeSpan.FromMilliseconds(900), $"Second poll arrived too soon: {sw.Elapsed}");
                }
                finally
                {
                    releaseFirst.TrySetResult();
                    await program.StopAsync(TimeSpan.FromSeconds(10));
                }
            }
            finally
            {
                CleanUser(Puuid1, Discord1);
            }
        }

        private sealed class AsyncStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                respond(request, cancellationToken);
        }

        private sealed class BlockingNotifier(TaskCompletionSource started, TaskCompletionSource release, TaskCompletionSource finished) : IDiscordNotifier
        {
            public int GuildCount => 1;

            public async Task<ulong?> SendEmbedAsync(ulong channelId, string? text, EmbedBuilder embed)
            {
                started.TrySetResult();
                await release.Task;
                finished.TrySetResult();
                return 1UL;
            }

            public Task<bool> EditEmbedAsync(ulong channelId, ulong messageId, EmbedBuilder embed) => Task.FromResult(false);

            public Task SetStatusAsync(string text) => Task.CompletedTask;
        }
    }
}
