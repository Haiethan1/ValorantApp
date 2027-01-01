using Discord;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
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
    public class GuildMembershipE2ETests
    {
        private const string First = "aaaaaaaa-0000-4000-8000-000000000501";
        private const string Second = "aaaaaaaa-0000-4000-8000-000000000542";
        private const ulong FirstDiscord = 210001, SecondDiscord = 210002, Channel = 220001;
        private const string MatchId = "bbbbbbbb-0000-4000-8000-000000000511";
        private string _originalDb = null!;
        private string _dbPath = null!;

        private sealed class Clock : TimeProvider
        {
            public DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
            public override DateTimeOffset GetUtcNow() => Now;
        }

        private sealed class MembershipNotifier : IDiscordNotifier
        {
            public readonly RecordingNotifier Recording = new();
            public int GuildCount => Recording.GuildCount;
            public Task<bool> HasLeftGuildAsync(ulong channelId, ulong userId) => Task.FromResult(userId == FirstDiscord);
            public Task<ulong?> SendEmbedAsync(ulong channelId, string? text, EmbedBuilder embed) => Recording.SendEmbedAsync(channelId, text, embed);
            public Task<bool> EditEmbedAsync(ulong channelId, ulong messageId, EmbedBuilder embed) => Recording.EditEmbedAsync(channelId, messageId, embed);
            public Task SetStatusAsync(string text) => Recording.SetStatusAsync(text);
        }

        private sealed class Handler : HttpMessageHandler
        {
            public bool SecondReady = true;
            public int FirstTier = 22;
            public DateTime MatchTime = new(2026, 12, 22, 11, 30, 0, DateTimeKind.Utc);
            private static JObject Fixture(string name)
            {
                string path = Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse", name);
                return JObject.Parse(File.ReadAllText(path));
            }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string url = request.RequestUri!.ToString();
                JObject? root = null;
                if (url.Contains("v4/by-puuid/matches"))
                {
                    root = Fixture("Matches_11_4_2023.json");
                    var metadata = root["data"]![0]!["metadata"]!;
                    metadata["matchid"] = MatchId;
                    metadata["mode"] = "Competitive";
                    metadata["game_start"] = new DateTimeOffset(MatchTime).ToUnixTimeSeconds();
                    metadata["game_start_patched"] = MatchTime.ToString("dddd, MMMM d, yyyy h:mm tt", CultureInfo.InvariantCulture);
                }
                else if (url.Contains("v2/by-puuid/mmr-history") && (!url.Contains(Second) || SecondReady))
                {
                    root = Fixture("MmrHistory.json");
                    var item = root["data"]![0]!;
                    item["match_id"] = MatchId;
                    item["currenttier"] = url.Contains(Second) ? 16 : FirstTier;
                    item["mmr_change_to_last_game"] = url.Contains(Second) ? 14 : 18;
                }
                return Task.FromResult(root == null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"status\":404}") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(root.ToString(), System.Text.Encoding.UTF8, "application/json") });
            }
        }

        [TestInitialize]
        public void Setup()
        {
            _originalDb = DbSettings.Sqlite;
            _dbPath = Path.Combine(Path.GetTempPath(), $"guild-membership-{Guid.NewGuid():N}.db");
            DbSettings.Sqlite = $"Data Source={_dbPath}";
            Assert.IsTrue(ITable.CreateTables(DbSettings.Sqlite));
        }

        [TestCleanup]
        public void Cleanup()
        {
            DbSettings.Sqlite = _originalDb;
            SqliteConnection.ClearAllPools();
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
        }

        private static void Seed(string puuid, string name, ulong discord)
        {
            ValorantUsersExtension.InsertRow(new ValorantUsers(name, "NA1", "na", puuid, discord));
            ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuid, Channel));
        }

        private static BaseValorantProgram Program(Handler handler, MembershipNotifier notifier, Clock clock, bool outbox)
        {
            var client = new HttpClient(new LegacyWireHandler(handler)) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
            return new BaseValorantProgram(notifier, new ValorantApp.HenrikApi(client, NullLogger<BaseValorantProgram>.Instance), NullLogger<BaseValorantProgram>.Instance, clock, outbox);
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task PollRecap_FiltersDepartedPlayer_WithoutChangingRemainingPlayer(bool outbox)
        {
            Seed(First, "Player01", FirstDiscord);
            Seed(Second, "Player42", SecondDiscord);
            var notifier = new MembershipNotifier();
            using var program = Program(new Handler(), notifier, new Clock(), outbox);
            await program.RunPollTickAsync();
            OutboxEmbedPayload? stored = null;
            string? originalJson = null;
            if (outbox)
            {
                var row = OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindMatchRecap);
                originalJson = row.Payload_json;
                stored = OutboxEmbedPayload.FromJson(originalJson)!;
                Assert.AreEqual(FirstDiscord, stored.Fields[0].DiscordUserId);
                Assert.AreEqual(SecondDiscord, stored.Fields[1].DiscordUserId);
                await program.RunOutboxDispatchAsync();
                Assert.AreEqual(originalJson, OutboxExtension.GetByDedupeKey(row.Dedupe_key)!.Payload_json);
            }
            var sent = notifier.Recording.Sent.Single();
            Assert.IsFalse(sent.Text!.Contains($"<@{FirstDiscord}>"));
            StringAssert.Contains(sent.Text, $"<@{SecondDiscord}>");
            Assert.IsFalse(sent.Embed.Fields.Any(f => f.Name.Contains("Player01")));
            var remaining = sent.Embed.Fields.Single(f => f.Name.Contains("Player42"));
            Assert.AreEqual(2, sent.Embed.Fields.Length);
            if (stored != null)
            {
                Assert.AreEqual(stored.Fields[1].Name, remaining.Name);
                Assert.AreEqual(stored.Fields[1].Value, remaining.Value);
                Assert.AreEqual(stored.Fields.Count - 1, sent.Embed.Fields.Length);
            }
        }

        [TestMethod]
        public async Task RankChange_DepartedPlayer_IsNotSent()
        {
            Seed(First, "Player01", FirstDiscord);
            var notifier = new MembershipNotifier();
            using var program = Program(new Handler { FirstTier = 23 }, notifier, new Clock(), true);
            await program.RunPollTickAsync();
            var row = OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindRankChange);
            Assert.AreEqual(FirstDiscord, OutboxEmbedPayload.FromJson(row.Payload_json)!.Fields[0].DiscordUserId);
            await program.RunOutboxDispatchAsync();
            Assert.AreEqual(0, notifier.Recording.Sent.Count);
            Assert.AreEqual(Outbox.StatusSent, OutboxExtension.GetByDedupeKey(row.Dedupe_key)!.Status);
        }

        [TestMethod]
        public async Task DailyReport_FiltersOnlyDepartedPlayer_AndRetainsDatabaseRows()
        {
            Seed(First, "Player01", FirstDiscord);
            Seed(Second, "Player42", SecondDiscord);
            var clock = new Clock { Now = new DateTimeOffset(2026, 12, 22, 6, 0, 0, TimeSpan.Zero) };
            var handler = new Handler { MatchTime = new DateTime(2026, 12, 22, 5, 0, 0, DateTimeKind.Utc) };
            var notifier = new MembershipNotifier();
            using var program = Program(handler, notifier, clock, true);
            await program.RunPollTickAsync();
            clock.Now = new DateTimeOffset(2026, 12, 22, 11, 30, 0, TimeSpan.Zero);
            await program.RunDailyCheckAsync();
            var row = OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindDailyReport);
            var payload = OutboxEmbedPayload.FromJson(row.Payload_json)!;
            Assert.AreEqual(2, payload.Fields.Count);
            Assert.IsTrue(payload.Fields.Any(f => f.DiscordUserId == FirstDiscord));
            Assert.IsTrue(payload.Fields.Any(f => f.DiscordUserId == SecondDiscord));
            await program.RunOutboxDispatchAsync();
            var report = notifier.Recording.Sent.Single(s => s.Embed.Title.StartsWith("Daily Report"));
            Assert.AreEqual(1, report.Embed.Fields.Length);
            var expected = payload.Fields.Single(f => f.DiscordUserId == SecondDiscord);
            Assert.AreEqual(expected.Name, report.Embed.Fields[0].Name);
            Assert.AreEqual(expected.Value, report.Embed.Fields[0].Value);
            Assert.IsNotNull(ValorantUsersExtension.GetRow(First));
            Assert.IsNotNull(ValorantUsersExtension.GetRow(Second));
            CollectionAssert.Contains(ValorantChannelMappingsExtension.GetRowDiscordId(First).ToArray(), Channel);
            CollectionAssert.Contains(ValorantChannelMappingsExtension.GetRowDiscordId(Second).ToArray(), Channel);
        }

        [TestMethod]
        public async Task RrUpdate_AfterFilteredRecap_UpdatesRemainingPlayerWithoutRestoringDepartedPlayer()
        {
            Seed(First, "Player01", FirstDiscord);
            Seed(Second, "Player42", SecondDiscord);
            var clock = new Clock();
            var handler = new Handler { SecondReady = false };
            var notifier = new MembershipNotifier();
            using var program = Program(handler, notifier, clock, true);
            await program.RunPollTickAsync();
            var recap = OutboxExtension.GetAllRows().Single(r => r.Kind == Outbox.KindMatchRecap);
            var payload = OutboxEmbedPayload.FromJson(recap.Payload_json)!;
            Assert.AreEqual(FirstDiscord, payload.Fields[0].DiscordUserId);
            Assert.AreEqual(SecondDiscord, payload.Fields[1].DiscordUserId);
            await program.RunOutboxDispatchAsync();
            var sent = notifier.Recording.Sent.Single();
            Assert.IsFalse(sent.Embed.Fields.Any(f => f.Name.Contains("Player01")));
            Assert.IsTrue(sent.Embed.Fields.Single(f => f.Name.Contains("Player42")).Value.EndsWith("RR: ⏳ pending"));
            handler.SecondReady = true;
            clock.Now += OutboxDispatcher.RrUpdateFirstDelay;
            await program.RunOutboxDispatchAsync();
            var edit = notifier.Recording.Edits.Single();
            Assert.AreEqual(notifier.Recording.SentMessageIds.Single(), edit.MessageId);
            Assert.IsFalse(edit.Embed.Fields.Any(f => f.Name.Contains("Player01")));
            Assert.IsTrue(edit.Embed.Fields.Single(f => f.Name.Contains("Player42")).Value.EndsWith("RR: 14"));
            Assert.AreEqual(sent.Embed.Fields.Length, edit.Embed.Fields.Length);
        }
    }
}
