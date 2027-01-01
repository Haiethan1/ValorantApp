using Discord;
using Discord.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ValorantApp;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.DiscordBot;
using ValorantApp.HenrikJson;
using ValorantApp.Valorant;

namespace ValorantAppTests
{
    [TestClass]
    [DoNotParallelize]
    public class RrUpdatesTests
    {
        private const string Player = "aaaaaaaa-0000-4000-8000-000000000501";
        private const string MatchId = "direct-rr-updates-371";
        private const string RecapKey = "direct-rr-recap-371";
        private const ulong Channel = 371001;
        private const ulong Channel2 = 371002;
        private const ulong DiscordId = 371003;
        private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

        private sealed class MmrHandler : HttpMessageHandler
        {
            public int Calls;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Calls++;
                var json = JObject.Parse(File.ReadAllText(Fixture("MmrHistory.json")));
                json["data"]![0]!["match_id"] = MatchId;
                json["data"]![0]!["currenttier"] = 22;
                json["data"]![0]!["mmr_change_to_last_game"] = 18;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json.ToString()) });
            }
        }

        private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse", name);
        private static Outbox Row(string kind, string key, string json, string status = Outbox.StatusPending, ulong? messageId = null, DateTimeOffset? created = null) =>
            new(kind, Channel, json, key, status, 0, OutboxExtension.FormatUtc(Now.UtcDateTime), null,
                OutboxExtension.FormatUtc((created ?? Now).UtcDateTime), null, message_id: messageId);

        private static RrUpdatePayload Payload() => new()
        {
            MatchId = MatchId,
            PendingPlayers = [Player],
            Recaps = [new RrUpdateRecapTarget { DedupeKey = RecapKey, Players = [Player] }]
        };

        private static void SeedMatch()
        {
            var root = JObject.Parse(File.ReadAllText(Fixture("Matches_11_4_2023.json")));
            var match = root["data"]![0]!;
            match["metadata"]!["matchid"] = MatchId;
            match["metadata"]!["mode"] = "Competitive";
            foreach (var player in match["players"]!["all_players"]!)
                if (player["puuid"]!.ToString() == Player) player["currenttier"] = 21;
            var parsed = match.ToObject<MatchJson>()!;
            MatchesExtension.InsertRow(MatchesExtension.CreateFromJson(parsed)!);
            MatchStatsExtension.InsertRow(MatchStatsExtension.CreateFromJson(parsed, null, Player)!);
        }

        private static void SeedRecap()
        {
            var embed = new EmbedBuilder().WithTitle("Recap").AddField("Player", "RR: ⏳ pending");
            OutboxExtension.InsertRows([Row(Outbox.KindMatchRecap, RecapKey, OutboxEmbedPayload.FromEmbedBuilder(null, embed).ToJson(), Outbox.StatusSent, 123)]);
        }

        private static BaseValorantUser SeedUser(MmrHandler handler)
        {
            ValorantUsersExtension.InsertRow(new ValorantUsers("Player01", "NA1", "na", Player, DiscordId));
            ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(Player, Channel));
            ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(Player, Channel2));
            var client = new HttpClient(new LegacyWireHandler(handler)) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
            return new BaseValorantUser(ValorantUsersExtension.GetRow(Player), new HenrikApi(client, NullLogger<BaseValorantProgram>.Instance), NullLogger<BaseValorantProgram>.Instance);
        }

        private static void Clean()
        {
            using var conn = new SqliteConnection(DbSettings.Sqlite);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM outbox WHERE dedupe_key = @recap OR dedupe_key = @rank1 OR dedupe_key = @rank2";
            cmd.Parameters.AddWithValue("@recap", RecapKey);
            cmd.Parameters.AddWithValue("@rank1", BaseValorantProgram.RankChangeKey(MatchId, Player, Channel));
            cmd.Parameters.AddWithValue("@rank2", BaseValorantProgram.RankChangeKey(MatchId, Player, Channel2));
            cmd.ExecuteNonQuery();
            DevToolsExtension.DeleteMatchEverywhere(MatchId);
            ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(Player, Channel));
            ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(Player, Channel2));
            ValorantUsersExtension.DeleteRow(Player, DiscordId);
        }

        [TestMethod]
        public async Task MissingMatchReturnsTrueWithoutCalls()
        {
            var notifier = new RecordingNotifier();
            int calls = 0;
            var updates = new RrUpdates(notifier, NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(Now),
                () => throw new Exception("users accessed"), (m, s, u, a, b) => { calls++; return Task.CompletedTask; });
            Assert.IsTrue(await updates.ProcessRrUpdateAsync(Row(Outbox.KindRrUpdate, "missing", ""), Payload(), CancellationToken.None));
            Assert.AreEqual(0, calls);
            Assert.AreEqual(0, notifier.Edits.Count);
        }

        [DataTestMethod]
        [DataRow("success")]
        [DataRow("transient")]
        [DataRow("permanent")]
        public async Task ResolvedRrUpdatesStatsAndSentRecap(string outcome)
        {
            try
            {
                SeedMatch(); SeedRecap();
                var handler = new MmrHandler();
                var users = new ConcurrentDictionary<string, BaseValorantUser>();
                users[Player] = SeedUser(handler);
                var notifier = new RecordingNotifier();
                if (outcome == "transient") notifier.OnEdit = (_, _, _) => throw new Exception("temporary");
                if (outcome == "permanent") notifier.OnEdit = (_, _, _) => throw new HttpException(HttpStatusCode.NotFound, null!, DiscordErrorCode.UnknownChannel, "Unknown Channel");
                int notices = 0;
                var updates = new RrUpdates(notifier, NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(Now), () => users,
                    (m, s, u, a, b) => { notices++; return Task.CompletedTask; });
                bool result = await updates.ProcessRrUpdateAsync(Row(Outbox.KindRrUpdate, "rr", ""), Payload(), CancellationToken.None);
                Assert.AreEqual(outcome != "transient", result);
                Assert.AreEqual(18, MatchStatsExtension.GetRow(MatchId, Player)!.Rr_change);
                Assert.AreEqual((byte)22, MatchStatsExtension.GetRow(MatchId, Player)!.New_Tier);
                Assert.AreEqual(1, handler.Calls);
                Assert.AreEqual(1, notices);
                string value = OutboxEmbedPayload.FromJson(OutboxExtension.GetByDedupeKey(RecapKey)!.Payload_json)!.Fields[0].Value;
                Assert.AreEqual(outcome == "transient" ? "RR: ⏳ pending" : "RR: 18", value);
                if (outcome == "success") Assert.AreEqual("RR: 18", notifier.Edits[0].Embed.Fields[0].Value);
            }
            finally { Clean(); }
        }

        [TestMethod]
        public async Task ResolvedRrPreservesStreakLine()
        {
            try
            {
                SeedMatch();
                var embed = new EmbedBuilder().WithTitle("Recap").AddField("Player", "🔥 Win streak: 3\nHeadshot: 10%, RR: ⏳ pending");
                OutboxExtension.InsertRows([Row(Outbox.KindMatchRecap, RecapKey, OutboxEmbedPayload.FromEmbedBuilder(null, embed).ToJson(), Outbox.StatusSent, 123)]);
                var users = new ConcurrentDictionary<string, BaseValorantUser>();
                users[Player] = SeedUser(new MmrHandler());
                var notifier = new RecordingNotifier();
                var updates = new RrUpdates(notifier, NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(Now), () => users,
                    (m, s, u, a, b) => Task.CompletedTask);
                Assert.IsTrue(await updates.ProcessRrUpdateAsync(Row(Outbox.KindRrUpdate, "rr", ""), Payload(), CancellationToken.None));
                Assert.AreEqual("🔥 Win streak: 3\nHeadshot: 10%, RR: 18", notifier.Edits[0].Embed.Fields[0].Value);
            }
            finally { Clean(); }
        }

        [TestMethod]
        public async Task UntrackedPlayerBecomesUnavailableAfter32Minutes()
        {
            try
            {
                SeedMatch(); SeedRecap();
                var notifier = new RecordingNotifier();
                var users = new ConcurrentDictionary<string, BaseValorantUser>();
                var updates = new RrUpdates(notifier, NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(Now), () => users,
                    (m, s, u, a, b) => throw new Exception("unexpected notice"));
                Assert.IsFalse(await updates.ProcessRrUpdateAsync(Row(Outbox.KindRrUpdate, "rr", "", created: Now.AddMinutes(-32)), Payload(), CancellationToken.None));
                Assert.AreEqual("RR: unavailable", notifier.Edits[0].Embed.Fields[0].Value);
                Assert.AreEqual("RR: unavailable", OutboxEmbedPayload.FromJson(OutboxExtension.GetByDedupeKey(RecapKey)!.Payload_json)!.Fields[0].Value);
            }
            finally { Clean(); }
        }

        [DataTestMethod]
        [DataRow("suppressed", 0)]
        [DataRow("allQueued", 0)]
        [DataRow("oneQueued", 1)]
        [DataRow("noneQueued", 1)]
        public async Task RankNoticeHonorsSuppressionAndQueuedChannels(string scenario, int expected)
        {
            try
            {
                SeedMatch();
                var handler = new MmrHandler();
                var users = new ConcurrentDictionary<string, BaseValorantUser>();
                users[Player] = SeedUser(handler);
                var payload = Payload();
                if (scenario == "suppressed") payload.SuppressRankNoticePlayers.Add(Player);
                if (scenario == "allQueued" || scenario == "oneQueued")
                    OutboxExtension.InsertRows([Row(Outbox.KindRankChange, BaseValorantProgram.RankChangeKey(MatchId, Player, Channel), "{}")]);
                if (scenario == "allQueued")
                    OutboxExtension.InsertRows([Row(Outbox.KindRankChange, BaseValorantProgram.RankChangeKey(MatchId, Player, Channel2), "{}")]);
                int calls = 0;
                var updates = new RrUpdates(new RecordingNotifier(), NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(Now), () => users,
                    (m, s, u, a, b) => { calls++; return Task.CompletedTask; });
                Assert.IsTrue(await updates.ProcessRrUpdateAsync(Row(Outbox.KindRrUpdate, "rr", ""), payload, CancellationToken.None));
                Assert.AreEqual(expected, calls);
            }
            finally { Clean(); }
        }

        [TestMethod]
        public async Task ReadsReplacedUsersDictionary()
        {
            try
            {
                SeedMatch();
                var handler = new MmrHandler();
                var user = SeedUser(handler);
                var users = new ConcurrentDictionary<string, BaseValorantUser>();
                var updates = new RrUpdates(new RecordingNotifier(), NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(Now), () => users,
                    (m, s, u, a, b) => Task.CompletedTask);
                users = new ConcurrentDictionary<string, BaseValorantUser>();
                users[Player] = user;
                Assert.IsTrue(await updates.ProcessRrUpdateAsync(Row(Outbox.KindRrUpdate, "rr", ""), Payload(), CancellationToken.None));
                Assert.AreEqual(1, handler.Calls);
            }
            finally { Clean(); }
        }
    }
}
