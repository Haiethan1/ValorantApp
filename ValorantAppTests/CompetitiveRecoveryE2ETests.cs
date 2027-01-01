using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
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
    public class CompetitiveRecoveryE2ETests
    {
        private const string Player = "aaaaaaaa-0000-4000-8000-000000000501";
        private const string SecondPlayer = "aaaaaaaa-0000-4000-8000-000000000502";
        private const string CompetitiveId = "bbbbbbbb-0000-4000-8000-000000000611";
        private const string UnratedId = "bbbbbbbb-0000-4000-8000-000000000612";
        private const ulong Channel = 987654321UL;
        private const ulong DiscordId = 111222333UL;
        private const ulong SecondDiscordId = 444555666UL;
        private static readonly DateTime Now = new(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);

        private static JObject Fixture(string name) => JObject.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse", name)));

        private static string Match(string id, string mode, DateTime time)
        {
            var root = Fixture("Matches_11_4_2023.json");
            var match = root["data"]![0]!;
            var metadata = match["metadata"]!;
            metadata["matchid"] = id;
            metadata["mode"] = mode;
            metadata["mode_id"] = mode.ToLowerInvariant();
            metadata["game_start"] = new DateTimeOffset(time).ToUnixTimeSeconds();
            metadata["game_start_patched"] = time.ToString("dddd, MMMM d, yyyy h:mm tt", CultureInfo.InvariantCulture);
            match["players"]!["all_players"]![1]!["puuid"] = SecondPlayer;
            match["players"]!["all_players"]![1]!["currenttier"] = 22;
            return root.ToString(Formatting.None);
        }

        private static string History()
        {
            var root = Fixture("MmrHistory.json");
            var item = root["data"]![0]!;
            item["match_id"] = CompetitiveId;
            item["date_raw"] = new DateTimeOffset(Now.AddHours(-2)).ToUnixTimeSeconds();
            item["currenttier"] = 22;
            item["mmr_change_to_last_game"] = 18;
            return root.ToString(Formatting.None);
        }

        private sealed class Handler : HttpMessageHandler
        {
            public string Latest = "";
            public string Filtered = "";
            public string Mmr = "";
            public ConcurrentQueue<string> Requests = new();
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string url = request.RequestUri!.ToString();
                Requests.Enqueue(url);
                string json = url.Contains("mmr-history") ? Mmr : url.Contains("mode=competitive") ? Filtered : Latest;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            }
            public int FilteredCount => Requests.Count(url => url.Contains("mode=competitive"));
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task HiddenCompetitive_IsStoredAndPosted(bool outbox)
        {
            await RunScenario(outbox, false, false, false);
        }

        [TestMethod]
        public async Task AlreadyStored_DoesNotFetchFilteredList() => await RunScenario(false, true, false, false);

        [TestMethod]
        public async Task MissingFromFilteredList_IsNotRetriedNextTick() => await RunScenario(false, false, true, false);

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task TwoTrackedPlayers_ShareOneCompetitiveRecap(bool outbox) => await RunScenario(outbox, false, false, true);

        private static async Task RunScenario(bool outbox, bool alreadyStored, bool missing, bool twoPlayers)
        {
            var handler = new Handler
            {
                Latest = Match(UnratedId, "Unrated", Now.AddMinutes(-40)),
                Filtered = missing ? Match(UnratedId, "Unrated", Now.AddMinutes(-40)) : Match(CompetitiveId, "Competitive", Now.AddHours(-2)),
                Mmr = History()
            };
            var notifier = new RecordingNotifier();
            var api = new ValorantApp.HenrikApi(new HttpClient(new LegacyWireHandler(handler)) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") }, NullLogger<BaseValorantProgram>.Instance);
            try
            {
                ValorantUsersExtension.InsertRow(new ValorantUsers("Player01", "NA1", "na", Player, DiscordId));
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(Player, Channel));
                if (twoPlayers)
                {
                    ValorantUsersExtension.InsertRow(new ValorantUsers("Player02", "NA1", "na", SecondPlayer, SecondDiscordId));
                    ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(SecondPlayer, Channel));
                }
                using var program = new BaseValorantProgram(notifier, api, NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(new DateTimeOffset(Now)), outboxEnabled: outbox);
                if (alreadyStored)
                {
                    string latest = handler.Latest;
                    handler.Latest = handler.Filtered;
                    await program.RunPollTickAsync();
                    handler.Latest = latest;
                    notifier.Sent.Clear();
                }
                await program.RunPollTickAsync();
                if (outbox) await program.RunOutboxDispatchAsync();
                Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(UnratedId, Player));
                Assert.AreEqual(1, notifier.Sent.Count(s => s.Embed.Url?.EndsWith(UnratedId) == true));
                if (!missing)
                {
                    Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(CompetitiveId, Player));
                    Assert.AreEqual(18, MatchStatsExtension.GetRow(CompetitiveId, Player)!.Rr_change);
                    if (!alreadyStored)
                    {
                        Assert.AreEqual(1, notifier.Sent.Count(s => s.Embed.Url?.EndsWith(CompetitiveId) == true));
                        var recap = notifier.Sent.Single(s => s.Embed.Url?.EndsWith(CompetitiveId) == true);
                        Assert.IsTrue(recap.Embed.Fields.Any(f => f.Value.Contains("RR: 18")));
                    }
                    if (twoPlayers) Assert.IsTrue(MatchStatsExtension.MatchIdExistsForUser(CompetitiveId, SecondPlayer));
                }
                else Assert.IsFalse(MatchStatsExtension.MatchIdExistsForUser(CompetitiveId, Player));
                Assert.AreEqual(alreadyStored ? 0 : 1, handler.FilteredCount);
                int histories = handler.Requests.Count(url => url.Contains("mmr-history"));
                await program.RunPollTickAsync();
                Assert.AreEqual(histories, handler.Requests.Count(url => url.Contains("mmr-history")));
                Assert.AreEqual(alreadyStored ? 0 : 1, handler.FilteredCount);
            }
            finally
            {
                OutboxExtension.DeleteAllRows();
                DevToolsExtension.DeleteMatchEverywhere(UnratedId);
                DevToolsExtension.DeleteMatchEverywhere(CompetitiveId);
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(Player, Channel));
                ValorantUsersExtension.DeleteRow(Player, DiscordId);
                if (twoPlayers)
                {
                    ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(SecondPlayer, Channel));
                    ValorantUsersExtension.DeleteRow(SecondPlayer, SecondDiscordId);
                }
            }
        }
    }
}
