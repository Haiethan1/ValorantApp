using Discord;
using Discord.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Discord.WebSocket;
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.DiscordBot;
using ValorantApp.GenericExtensions;

namespace ValorantAppTests
{
    [TestClass]
    [DoNotParallelize]
    public class OutboxTests
    {
        private sealed class MutableTimeProvider : TimeProvider
        {
            private DateTimeOffset _utcNow;
            public MutableTimeProvider(DateTimeOffset initial) => _utcNow = initial;
            public override DateTimeOffset GetUtcNow() => _utcNow;
            public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
        }

        private sealed class ScriptedNotifier : IDiscordNotifier
        {
            private readonly Func<ulong, Task> _onSend;
            private readonly Func<ulong, ulong?>? _messageIdFor;
            public List<(ulong ChannelId, string? Text, Embed Embed)> Sent { get; } = new();
            public int GuildCount => 1;

            public ScriptedNotifier(Func<ulong, Task> onSend, Func<ulong, ulong?>? messageIdFor = null)
            {
                _onSend = onSend;
                _messageIdFor = messageIdFor;
            }

            public async Task<ulong?> SendEmbedAsync(ulong channelId, string? text, EmbedBuilder embed)
            {
                await _onSend(channelId);
                Sent.Add((channelId, text, embed.Build()));
                return _messageIdFor != null ? _messageIdFor(channelId) : (ulong)Sent.Count;
            }

            public Task<bool> EditEmbedAsync(ulong channelId, ulong messageId, EmbedBuilder embed) => Task.FromResult(false);

            public Task SetStatusAsync(string text) => Task.CompletedTask;
        }

        private static Outbox MakeRow(string dedupeKey, ulong channelId, DateTime nowUtc, string status = Outbox.StatusPending, int attempts = 0, string kind = Outbox.KindMatchRecap)
        {
            string iso = OutboxExtension.FormatUtc(nowUtc);
            string json = OutboxEmbedPayload.FromEmbedBuilder("<@123>", new EmbedBuilder().WithTitle("Test Title")).ToJson();
            return new Outbox(kind, channelId, json, dedupeKey, status, attempts, iso, null, iso, null);
        }

        [TestCleanup]
        public void Cleanup()
        {
            OutboxExtension.DeleteAllRows();
        }

        [TestMethod]
        public void InsertRow_SameDedupeKey_SecondInsertIsNoOp()
        {
            DateTime now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
            Outbox first = MakeRow("match-1:100", 100UL, now);
            Outbox duplicate = MakeRow("match-1:100", 100UL, now.AddSeconds(5));

            Assert.IsTrue(OutboxExtension.InsertRow(first));
            Assert.IsFalse(OutboxExtension.InsertRow(duplicate));

            List<Outbox> rows = OutboxExtension.GetAllRows();
            Assert.AreEqual(1, rows.Count);
            Assert.AreEqual("match-1:100", rows[0].Dedupe_key);
        }

        [TestMethod]
        public async Task DispatchDueAsync_FailingChannelDoesNotBlockAnother()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
            DateTime now = clock.GetUtcNow().UtcDateTime;

            Assert.IsTrue(OutboxExtension.InsertRow(MakeRow("match-1:111", 111UL, now)));
            Assert.IsTrue(OutboxExtension.InsertRow(MakeRow("match-1:222", 222UL, now)));

            var notifier = new ScriptedNotifier(channelId =>
                channelId == 111UL
                    ? Task.FromException(new TimeoutException("Transient Discord timeout"))
                    : Task.CompletedTask);

            var dispatcher = new OutboxDispatcher(notifier, NullLogger.Instance, clock);
            int attempted = await dispatcher.DispatchDueAsync();

            Assert.AreEqual(2, attempted);
            Assert.AreEqual(1, notifier.Sent.Count);
            Assert.AreEqual(222UL, notifier.Sent[0].ChannelId);

            Outbox row111 = OutboxExtension.GetByDedupeKey("match-1:111")!;
            Outbox row222 = OutboxExtension.GetByDedupeKey("match-1:222")!;

            Assert.AreEqual(Outbox.StatusPending, row111.Status);
            Assert.AreEqual(1, row111.Attempts);
            Assert.AreEqual("Transient Discord timeout", row111.Last_error);
            Assert.IsTrue(DateTime.Parse(row111.Next_attempt_at).ToUniversalTime() > now);

            Assert.AreEqual(Outbox.StatusSent, row222.Status);
            Assert.IsNotNull(row222.Sent_at);
        }

        [TestMethod]
        public async Task DispatchDueAsync_TransientFailures_BackOffAndDeadAfterMaxAttempts()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
            Assert.IsTrue(OutboxExtension.InsertRow(MakeRow("match-retry:100", 100UL, clock.GetUtcNow().UtcDateTime)));

            var notifier = new ScriptedNotifier(_ => Task.FromException(new Exception("503 Service Unavailable")));
            var dispatcher = new OutboxDispatcher(notifier, NullLogger.Instance, clock);

            DateTime previousNextAttempt = DateTime.MinValue;
            for (int attempt = 1; attempt <= OutboxDispatcher.DefaultMaxAttempts; attempt++)
            {
                int attempted = await dispatcher.DispatchDueAsync();
                Assert.AreEqual(1, attempted, $"Expected attempt {attempt} to run");

                Outbox row = OutboxExtension.GetByDedupeKey("match-retry:100")!;
                Assert.AreEqual(attempt, row.Attempts);
                Assert.AreEqual("503 Service Unavailable", row.Last_error);

                if (attempt < OutboxDispatcher.DefaultMaxAttempts)
                {
                    Assert.AreEqual(Outbox.StatusPending, row.Status);
                    DateTime nextAttempt = DateTime.Parse(row.Next_attempt_at).ToUniversalTime();
                    Assert.IsTrue(nextAttempt > clock.GetUtcNow().UtcDateTime, "next_attempt_at must be in the future");
                    if (previousNextAttempt != DateTime.MinValue)
                    {
                        Assert.IsTrue(nextAttempt > previousNextAttempt);
                    }
                    previousNextAttempt = nextAttempt;

                    // Not due yet before backoff expires
                    clock.Advance(TimeSpan.FromSeconds(1));
                    Assert.AreEqual(0, await dispatcher.DispatchDueAsync());

                    // Advance past next_attempt_at
                    clock.Advance(nextAttempt - clock.GetUtcNow().UtcDateTime);
                }
                else
                {
                    Assert.AreEqual(Outbox.StatusDead, row.Status);
                }
            }

            // Dead row is never claimed again
            clock.Advance(TimeSpan.FromHours(24));
            Assert.AreEqual(0, await dispatcher.DispatchDueAsync());
        }

        [TestMethod]
        public async Task DispatchDueAsync_NonRetryableError_MarksDeadImmediately()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
            Assert.IsTrue(OutboxExtension.InsertRow(MakeRow("match-404:100", 100UL, clock.GetUtcNow().UtcDateTime)));

            var httpEx = new HttpException(HttpStatusCode.NotFound, null!, DiscordErrorCode.UnknownChannel, "Unknown Channel");
            var notifier = new ScriptedNotifier(_ => Task.FromException(httpEx));
            var dispatcher = new OutboxDispatcher(notifier, NullLogger.Instance, clock);

            int attempted = await dispatcher.DispatchDueAsync();
            Assert.AreEqual(1, attempted);

            Outbox row = OutboxExtension.GetByDedupeKey("match-404:100")!;
            Assert.AreEqual(Outbox.StatusDead, row.Status);
            Assert.AreEqual(1, row.Attempts);
            Assert.IsFalse(string.IsNullOrEmpty(row.Last_error));
        }

        [TestMethod]
        public async Task DispatchDueAsync_StuckSendingRow_IsReclaimedAfterLeaseTimeout()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
            DateTime claimedAt = clock.GetUtcNow().UtcDateTime;
            Assert.IsTrue(OutboxExtension.InsertRow(MakeRow("match-stuck:100", 100UL, claimedAt)));

            // Simulate a worker claiming the row and crashing before marking sent
            Outbox? claimed = OutboxExtension.ClaimNextDueRow(claimedAt, OutboxDispatcher.DefaultLeaseTimeout, OutboxDispatcher.DefaultMaxAttempts);
            Assert.IsNotNull(claimed);
            Assert.AreEqual(Outbox.StatusSending, claimed.Status);

            var notifier = new RecordingNotifier();
            var dispatcher = new OutboxDispatcher(notifier, NullLogger.Instance, clock);

            // Before lease expires (4m 59s): must NOT reclaim
            clock.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
            Assert.AreEqual(0, await dispatcher.DispatchDueAsync());
            Assert.AreEqual(0, notifier.Sent.Count);

            // At lease expiry (5m 00s): MUST reclaim and send
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.AreEqual(1, await dispatcher.DispatchDueAsync());
            Assert.AreEqual(1, notifier.Sent.Count);

            Outbox row = OutboxExtension.GetByDedupeKey("match-stuck:100")!;
            Assert.AreEqual(Outbox.StatusSent, row.Status);
            Assert.AreEqual(2, row.Attempts);
        }

        [TestMethod]
        public async Task DispatchDueAsync_BadRequest400_MarksDeadImmediately()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
            Assert.IsTrue(OutboxExtension.InsertRow(MakeRow("match-400:100", 100UL, clock.GetUtcNow().UtcDateTime)));

            var httpEx = new HttpException(HttpStatusCode.BadRequest, null!, null, "Invalid Form Body");
            var notifier = new ScriptedNotifier(_ => Task.FromException(httpEx));
            var dispatcher = new OutboxDispatcher(notifier, NullLogger.Instance, clock);

            int attempted = await dispatcher.DispatchDueAsync();
            Assert.AreEqual(1, attempted);

            Outbox row = OutboxExtension.GetByDedupeKey("match-400:100")!;
            Assert.AreEqual(Outbox.StatusDead, row.Status);
            Assert.AreEqual(1, row.Attempts);
        }

        [TestMethod]
        public void StaleCompletion_DoesNotOverwriteNewerClaim()
        {
            DateTime now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
            Assert.IsTrue(OutboxExtension.InsertRow(MakeRow("match-stale:100", 100UL, now)));

            // Claim 1
            Outbox claim1 = OutboxExtension.ClaimNextDueRow(now, OutboxDispatcher.DefaultLeaseTimeout, OutboxDispatcher.DefaultMaxAttempts)!;
            Assert.AreEqual(1, claim1.Attempts);

            // Lease expires, Claim 2 takes over
            DateTime later = now.Add(OutboxDispatcher.DefaultLeaseTimeout);
            Outbox claim2 = OutboxExtension.ClaimNextDueRow(later, OutboxDispatcher.DefaultLeaseTimeout, OutboxDispatcher.DefaultMaxAttempts)!;
            Assert.AreEqual(2, claim2.Attempts);

            // Stale worker from Claim 1 tries to mark sent/retry/dead -> must be rejected
            Assert.IsFalse(OutboxExtension.MarkSent(claim1.Id, claim1.Attempts, later));
            Assert.IsFalse(OutboxExtension.MarkRetry(claim1.Id, claim1.Attempts, later.AddSeconds(30), "stale error"));
            Assert.IsFalse(OutboxExtension.MarkDead(claim1.Id, claim1.Attempts, "stale error"));

            Outbox current = OutboxExtension.GetByDedupeKey("match-stale:100")!;
            Assert.AreEqual(Outbox.StatusSending, current.Status);
            Assert.AreEqual(2, current.Attempts);

            // Claim 2 succeeds
            Assert.IsTrue(OutboxExtension.MarkSent(claim2.Id, claim2.Attempts, later));
            Assert.AreEqual(Outbox.StatusSent, OutboxExtension.GetByDedupeKey("match-stale:100")!.Status);
        }

        [TestMethod]
        public void OutboxToString_DoesNotIncludeChannelIdOrDedupeKey()
        {
            DateTime now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
            Outbox row = MakeRow("secret-dedupe-key:999888777", 999888777UL, now);
            string text = row.ToString();

            Assert.IsFalse(text.Contains("999888777"));
            Assert.IsFalse(text.Contains("secret-dedupe-key"));
        }

        [TestMethod]
        public async Task Dispatcher_RecordsSendOutcomeCounter()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
            DateTime now = clock.GetUtcNow().UtcDateTime;
            Assert.IsTrue(OutboxExtension.InsertRow(MakeRow("m:1", 1UL, now)));
            Assert.IsTrue(OutboxExtension.InsertRow(MakeRow("m:2", 2UL, now)));

            using Meter meter = new("TestOutboxMeter");
            Counter<long> counter = meter.CreateCounter<long>("outbox.sends");
            var outcomes = new List<string>();
            using var listener = new MeterListener();
            listener.InstrumentPublished = (i, l) => { if (i.Meter == meter) l.EnableMeasurementEvents(i); };
            listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                foreach (var t in tags)
                {
                    if (t.Key == "outcome") outcomes.Add((string)t.Value!);
                }
            });
            listener.Start();

            var notifier = new ScriptedNotifier(ch => ch == 2UL ? Task.FromException(new Exception("transient")) : Task.CompletedTask);
            var dispatcher = new OutboxDispatcher(notifier, NullLogger.Instance, clock, counter);

            await dispatcher.DispatchDueAsync();

            CollectionAssert.AreEquivalent(new[] { "sent", "retry" }, outcomes);
        }

        [TestMethod]
        public void PruneSent_DeletesOnlyOldSentRows_AndKeepsRecentAndUnfinishedRows()
        {
            DateTime now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
            string oldIso = OutboxExtension.FormatUtc(now.AddDays(-31));
            string recentIso = OutboxExtension.FormatUtc(now.AddDays(-29));
            string json = OutboxEmbedPayload.FromEmbedBuilder("<@1>", new EmbedBuilder().WithTitle("T")).ToJson();

            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 1UL, json, "old-sent", Outbox.StatusSent, 1, oldIso, null, oldIso, oldIso)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 1UL, json, "recent-sent", Outbox.StatusSent, 1, recentIso, null, recentIso, recentIso)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 1UL, json, "old-dead", Outbox.StatusDead, 8, oldIso, "err", oldIso, null)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 1UL, json, "old-pending", Outbox.StatusPending, 0, oldIso, null, oldIso, null)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 1UL, json, "old-sending", Outbox.StatusSending, 1, oldIso, null, oldIso, null)));

            int deleted = OutboxExtension.PruneSent(now, TimeSpan.FromDays(30));

            Assert.AreEqual(1, deleted);
            Assert.IsNull(OutboxExtension.GetByDedupeKey("old-sent"));
            Assert.IsNotNull(OutboxExtension.GetByDedupeKey("recent-sent"));
            Assert.IsNotNull(OutboxExtension.GetByDedupeKey("old-dead"));
            Assert.IsNotNull(OutboxExtension.GetByDedupeKey("old-pending"));
            Assert.IsNotNull(OutboxExtension.GetByDedupeKey("old-sending"));

            // Dedupe still blocks re-inserting a row inside the retention window
            Assert.IsFalse(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 1UL, json, "recent-sent", Outbox.StatusPending, 0, OutboxExtension.FormatUtc(now), null, OutboxExtension.FormatUtc(now), null)));
        }

        [TestMethod]
        public void PruneDead_DeletesOnlyOldDeadRows_AndKeepsEverythingElse()
        {
            DateTime now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
            string oldIso = OutboxExtension.FormatUtc(now.AddDays(-91));
            string recentIso = OutboxExtension.FormatUtc(now.AddDays(-89));
            string json = OutboxEmbedPayload.FromEmbedBuilder("<@1>", new EmbedBuilder().WithTitle("T")).ToJson();

            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 1UL, json, "old-dead", Outbox.StatusDead, 8, oldIso, "err", oldIso, null)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 1UL, json, "recent-dead", Outbox.StatusDead, 8, recentIso, "err", recentIso, null)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 1UL, json, "old-sent", Outbox.StatusSent, 1, oldIso, null, oldIso, oldIso)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 1UL, json, "old-pending", Outbox.StatusPending, 0, oldIso, null, oldIso, null)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 1UL, json, "old-sending", Outbox.StatusSending, 1, oldIso, null, oldIso, null)));

            int deleted = OutboxExtension.PruneDead(now, TimeSpan.FromDays(90));

            Assert.AreEqual(1, deleted);
            Assert.IsNull(OutboxExtension.GetByDedupeKey("old-dead"));
            Assert.IsNotNull(OutboxExtension.GetByDedupeKey("recent-dead"));
            Assert.IsNotNull(OutboxExtension.GetByDedupeKey("old-sent"));
            Assert.IsNotNull(OutboxExtension.GetByDedupeKey("old-pending"));
            Assert.IsNotNull(OutboxExtension.GetByDedupeKey("old-sending"));
        }

        [TestMethod]
        public async Task DispatchDueAsync_PrunesOldDeadRows()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
            DateTime now = clock.GetUtcNow().UtcDateTime;
            string oldIso = OutboxExtension.FormatUtc(now.AddDays(-91));
            string json = OutboxEmbedPayload.FromEmbedBuilder("<@1>", new EmbedBuilder().WithTitle("T")).ToJson();
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 1UL, json, "dead-old", Outbox.StatusDead, 8, oldIso, "err", oldIso, null)));

            var dispatcher = new OutboxDispatcher(new RecordingNotifier(), NullLogger.Instance, clock);
            await dispatcher.DispatchDueAsync();

            Assert.IsNull(OutboxExtension.GetByDedupeKey("dead-old"), "Dead rows older than the retention are pruned by the daily prune");
        }

        [TestMethod]
        public async Task DispatchDueAsync_PrunesAtMostOncePerDay()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
            DateTime now = clock.GetUtcNow().UtcDateTime;
            string oldIso = OutboxExtension.FormatUtc(now.AddDays(-31));
            string json = OutboxEmbedPayload.FromEmbedBuilder("<@1>", new EmbedBuilder().WithTitle("T")).ToJson();

            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 1UL, json, "startup-old", Outbox.StatusSent, 1, oldIso, null, oldIso, oldIso)));

            var dispatcher = new OutboxDispatcher(new RecordingNotifier(), NullLogger.Instance, clock);
            await dispatcher.DispatchDueAsync();
            Assert.IsNull(OutboxExtension.GetByDedupeKey("startup-old"), "Initial dispatch should prune old sent rows");

            // Insert another row that is already past retention; within 24h it must NOT be pruned yet
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 1UL, json, "within-day", Outbox.StatusSent, 1, oldIso, null, oldIso, oldIso)));
            clock.Advance(TimeSpan.FromHours(23));
            await dispatcher.DispatchDueAsync();
            Assert.IsNotNull(OutboxExtension.GetByDedupeKey("within-day"), "Prune must not run more than once per day");

            // After 24h it runs again
            clock.Advance(TimeSpan.FromHours(1));
            await dispatcher.DispatchDueAsync();
            Assert.IsNull(OutboxExtension.GetByDedupeKey("within-day"), "Prune should run again after 24 hours");
        }

        [TestMethod]
        public async Task Dispatcher_RecordsRecapDelayOnlyWhenMatchEndUnixPresentOnMatchRecap()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
            DateTime now = clock.GetUtcNow().UtcDateTime;

            OutboxEmbedPayload withEnd = OutboxEmbedPayload.FromEmbedBuilder("<@1>", new EmbedBuilder().WithTitle("Recap"));
            withEnd.MatchEndUnix = clock.GetUtcNow().ToUnixTimeSeconds() - 120;
            OutboxEmbedPayload legacyNoEnd = OutboxEmbedPayload.FromEmbedBuilder("<@1>", new EmbedBuilder().WithTitle("Legacy"));
            OutboxEmbedPayload rankWithEnd = OutboxEmbedPayload.FromEmbedBuilder("<@1>", new EmbedBuilder().WithTitle("Rank"));
            rankWithEnd.MatchEndUnix = clock.GetUtcNow().ToUnixTimeSeconds() - 60;

            string iso = OutboxExtension.FormatUtc(now);
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 1UL, withEnd.ToJson(), "recap:1", Outbox.StatusPending, 0, iso, null, iso, null)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 1UL, legacyNoEnd.ToJson(), "recap:legacy", Outbox.StatusPending, 0, iso, null, iso, null)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRankChange, 1UL, rankWithEnd.ToJson(), "rank:1", Outbox.StatusPending, 0, iso, null, iso, null)));

            using Meter meter = new("TestRecapDelayMeter");
            Histogram<double> delayHistogram = meter.CreateHistogram<double>("match.recap.delay", "s");
            var recorded = new List<double>();
            using var listener = new MeterListener();
            listener.InstrumentPublished = (i, l) => { if (i.Meter == meter) l.EnableMeasurementEvents(i); };
            listener.SetMeasurementEventCallback<double>((_, v, _, _) => recorded.Add(v));
            listener.Start();

            var dispatcher = new OutboxDispatcher(new RecordingNotifier(), NullLogger.Instance, clock, recapDelayHistogram: delayHistogram);
            Assert.AreEqual(3, await dispatcher.DispatchDueAsync());

            CollectionAssert.AreEqual(new[] { 120.0 }, recorded);
        }

        [TestMethod]
        public void CreateTables_UpgradesOldOutboxSchemaWithoutMessageIdIdempotently()
        {
            string tempDb = Path.Combine(Path.GetTempPath(), $"valorantapp-outbox-migrate-{Guid.NewGuid():N}.db");
            string connStr = $"Data Source={tempDb}";
            DateTime now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
            string iso = OutboxExtension.FormatUtc(now);

            try
            {
                using (var con = new SqliteConnection(connStr))
                {
                    con.Open();
                    using var cmd = con.CreateCommand();
                    cmd.CommandText =
                        $@"CREATE TABLE outbox (
                            id                INTEGER PRIMARY KEY,
                            kind              TEXT NOT NULL,
                            target_channel_id INTEGER NOT NULL,
                            payload_json      TEXT NOT NULL,
                            dedupe_key        TEXT NOT NULL UNIQUE,
                            status            TEXT NOT NULL,
                            attempts          INTEGER NOT NULL DEFAULT 0,
                            next_attempt_at   TEXT NOT NULL,
                            last_error        TEXT,
                            created_at        TEXT NOT NULL,
                            sent_at           TEXT
                        );
                        INSERT INTO outbox (kind, target_channel_id, payload_json, dedupe_key, status, attempts, next_attempt_at, last_error, created_at, sent_at)
                        VALUES ('match_recap', 123, '{{}}', 'legacy-recap:123', 'sent', 1, '{iso}', NULL, '{iso}', '{iso}');";
                    cmd.ExecuteNonQuery();
                }

                Assert.IsTrue(ITable.CreateTables(connStr));
                Assert.IsTrue(ITable.CreateTables(connStr));

                using (var con = new SqliteConnection(connStr))
                {
                    con.Open();
                    using var cmd = con.CreateCommand();
                    cmd.CommandText = "SELECT dedupe_key, message_id FROM outbox WHERE dedupe_key = 'legacy-recap:123';";
                    using var reader = cmd.ExecuteReader();
                    Assert.IsTrue(reader.Read());
                    Assert.AreEqual("legacy-recap:123", reader.GetString(0));
                    Assert.IsTrue(reader.IsDBNull(1));
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(tempDb))
                {
                    File.Delete(tempDb);
                }
            }
        }

        [TestMethod]
        public async Task DispatchDueAsync_StoresMessageIdAndRetriesWhenNotifierReturnsNull()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            DateTime now = clock.GetUtcNow().UtcDateTime;

            Assert.IsTrue(OutboxExtension.InsertRow(MakeRow("msg:with-id", 111UL, now)));
            Assert.IsTrue(OutboxExtension.InsertRow(MakeRow("msg:null-id", 222UL, now)));

            bool retrySucceeds = false;
            var notifier = new ScriptedNotifier(_ => Task.CompletedTask, channelId => channelId == 111UL ? 9876543210123456789UL : retrySucceeds ? 123UL : null);
            using Meter meter = new("TestNullMessageIdMeter");
            Counter<long> counter = meter.CreateCounter<long>("outbox.sends");
            var outcomes = new List<string>();
            using var listener = new MeterListener();
            listener.InstrumentPublished = (i, l) => { if (i.Meter == meter) l.EnableMeasurementEvents(i); };
            listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                foreach (var t in tags)
                    if (t.Key == "outcome") outcomes.Add((string)t.Value!);
            });
            listener.Start();
            var dispatcher = new OutboxDispatcher(notifier, NullLogger.Instance, clock, counter);

            Assert.AreEqual(2, await dispatcher.DispatchDueAsync());

            Outbox withId = OutboxExtension.GetByDedupeKey("msg:with-id")!;
            Outbox nullId = OutboxExtension.GetByDedupeKey("msg:null-id")!;
            Assert.AreEqual(Outbox.StatusSent, withId.Status);
            Assert.AreEqual(9876543210123456789UL, withId.Message_id);
            Assert.AreEqual(Outbox.StatusPending, nullId.Status);
            Assert.AreEqual(1, nullId.Attempts);
            Assert.IsFalse(string.IsNullOrEmpty(nullId.Last_error));
            Assert.IsNull(nullId.Sent_at);
            Assert.IsNull(nullId.Message_id);
            CollectionAssert.AreEquivalent(new[] { "sent", "retry" }, outcomes);

            retrySucceeds = true;
            clock.Advance(DateTime.Parse(nullId.Next_attempt_at).ToUniversalTime() - clock.GetUtcNow().UtcDateTime);
            Assert.AreEqual(1, await dispatcher.DispatchDueAsync());
            Outbox retried = OutboxExtension.GetByDedupeKey("msg:null-id")!;
            Assert.AreEqual(Outbox.StatusSent, retried.Status);
            Assert.AreEqual(123UL, retried.Message_id);
            Assert.IsNotNull(retried.Sent_at);
        }

        [TestMethod]
        public async Task SendToResolvedChannelAsync_SendsToNonSocketMessageChannel()
        {
            var sent = new Mock<IUserMessage>();
            sent.SetupGet(m => m.Id).Returns(123UL);
            var channel = new Mock<IMessageChannel>();
            channel.Setup(c => c.SendMessageAsync("hello", false, It.Is<Embed>(e => e.Title == "Test"),
                null, null, null, null, null, null, MessageFlags.None, null)).ReturnsAsync(sent.Object);
            Assert.IsFalse(channel.Object is ISocketMessageChannel);

            ulong? id = await DiscordExtensions.SendToResolvedChannelAsync(channel.Object, "hello", new EmbedBuilder().WithTitle("Test"));

            Assert.AreEqual(123UL, id);
            channel.VerifyAll();
        }

        [TestMethod]
        public async Task SendToResolvedChannelAsync_NullChannelReturnsNull()
        {
            Assert.IsNull(await DiscordExtensions.SendToResolvedChannelAsync(null, "hello", new EmbedBuilder().WithTitle("Test")));
        }

        [TestMethod]
        public void ClaimNextDueRow_ReturnsMessageId()
        {
            DateTime now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
            string iso = OutboxExtension.FormatUtc(now);
            string json = OutboxEmbedPayload.FromEmbedBuilder("<@1>", new EmbedBuilder().WithTitle("T")).ToJson();
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 100UL, json, "claim-msg-id", Outbox.StatusSending, 1, iso, null, iso, null, message_id: 424242UL)));

            Outbox? claimed = OutboxExtension.ClaimNextDueRow(now, OutboxDispatcher.DefaultLeaseTimeout, OutboxDispatcher.DefaultMaxAttempts);

            Assert.IsNotNull(claimed);
            Assert.AreEqual(424242UL, claimed.Message_id);
        }

        [TestMethod]
        public void ClaimNextDueRow_UsesSeparateAttemptLimitForRrUpdate()
        {
            DateTime now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
            string iso = OutboxExtension.FormatUtc(now);
            string rrJson = new RrUpdatePayload { MatchId = "match-rr" }.ToJson();
            string recapJson = OutboxEmbedPayload.FromEmbedBuilder("<@1>", new EmbedBuilder().WithTitle("T")).ToJson();

            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 100UL, recapJson, "recap-max", Outbox.StatusPending, 8, iso, null, iso, null)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 100UL, rrJson, "rr-pending-20", Outbox.StatusPending, 20, iso, null, iso, null)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 100UL, rrJson, "rr-expired-10", Outbox.StatusSending, 10, iso, null, iso, null)));

            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 100UL, rrJson, "rr-pending-40", Outbox.StatusPending, 40, iso, null, iso, null)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 100UL, rrJson, "rr-expired-40", Outbox.StatusSending, 40, iso, null, iso, null)));

            Outbox? first = OutboxExtension.ClaimNextDueRow(now, OutboxDispatcher.DefaultLeaseTimeout, OutboxDispatcher.DefaultMaxAttempts, OutboxDispatcher.RrUpdateMaxAttempts);
            Outbox? second = OutboxExtension.ClaimNextDueRow(now, OutboxDispatcher.DefaultLeaseTimeout, OutboxDispatcher.DefaultMaxAttempts, OutboxDispatcher.RrUpdateMaxAttempts);
            Outbox? third = OutboxExtension.ClaimNextDueRow(now, OutboxDispatcher.DefaultLeaseTimeout, OutboxDispatcher.DefaultMaxAttempts, OutboxDispatcher.RrUpdateMaxAttempts);

            Assert.IsNotNull(first);
            Assert.IsNotNull(second);
            Assert.IsNull(third);
            CollectionAssert.AreEquivalent(new[] { "rr-pending-20", "rr-expired-10" }, new[] { first.Dedupe_key, second.Dedupe_key });

            Assert.AreEqual(Outbox.StatusPending, OutboxExtension.GetByDedupeKey("recap-max")!.Status);
            Assert.AreNotEqual(Outbox.StatusDead, OutboxExtension.GetByDedupeKey("rr-expired-10")!.Status);
            Assert.AreEqual(Outbox.StatusDead, OutboxExtension.GetByDedupeKey("rr-expired-40")!.Status);
            Assert.AreEqual(Outbox.StatusDead, OutboxExtension.GetByDedupeKey("rr-pending-40")!.Status);
        }

        [TestMethod]
        public void ClaimNextDueRow_OrdersRrUpdateAfterLaterDueMatchRecap()
        {
            DateTime now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
            string earlierIso = OutboxExtension.FormatUtc(now.AddMinutes(-5));
            string laterIso = OutboxExtension.FormatUtc(now.AddSeconds(-1));
            string rrJson = new RrUpdatePayload { MatchId = "match-order" }.ToJson();
            string recapJson = OutboxEmbedPayload.FromEmbedBuilder("<@1>", new EmbedBuilder().WithTitle("T")).ToJson();

            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 100UL, rrJson, "rr-earlier", Outbox.StatusPending, 0, earlierIso, null, earlierIso, null)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 100UL, recapJson, "recap-later", Outbox.StatusPending, 0, laterIso, null, laterIso, null)));

            Outbox? first = OutboxExtension.ClaimNextDueRow(now, OutboxDispatcher.DefaultLeaseTimeout, OutboxDispatcher.DefaultMaxAttempts, OutboxDispatcher.RrUpdateMaxAttempts);
            Outbox? second = OutboxExtension.ClaimNextDueRow(now, OutboxDispatcher.DefaultLeaseTimeout, OutboxDispatcher.DefaultMaxAttempts, OutboxDispatcher.RrUpdateMaxAttempts);

            Assert.AreEqual("recap-later", first?.Dedupe_key);
            Assert.AreEqual("rr-earlier", second?.Dedupe_key);
        }

        [TestMethod]
        public void GetPendingStats_ExcludesRrUpdateFromCountAndOldestAge()
        {
            DateTime now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
            string rrCreated = OutboxExtension.FormatUtc(now.AddHours(-12));
            string recapCreated = OutboxExtension.FormatUtc(now.AddMinutes(-2));
            string rrJson = new RrUpdatePayload { MatchId = "match-stats" }.ToJson();
            string recapJson = OutboxEmbedPayload.FromEmbedBuilder("<@1>", new EmbedBuilder().WithTitle("T")).ToJson();

            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 100UL, rrJson, "rr-old-pending", Outbox.StatusPending, 0, rrCreated, null, rrCreated, null)));

            (long onlyRrCount, double onlyRrAge) = OutboxExtension.GetPendingStats(now);
            Assert.AreEqual(0L, onlyRrCount);
            Assert.AreEqual(0.0, onlyRrAge);

            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindMatchRecap, 100UL, recapJson, "recap-recent-pending", Outbox.StatusPending, 0, recapCreated, null, recapCreated, null)));

            (long count, double oldestAge) = OutboxExtension.GetPendingStats(now);
            Assert.AreEqual(1L, count);
            Assert.AreEqual(120.0, oldestAge, 0.001);
        }

        [TestMethod]
        public void UpdateRrAndTier_ChangesOnlyTargetPlayerRow()
        {
            string matchId = $"rr-update-test-{Guid.NewGuid():N}";
            const string puuidA = "fake-puuid-a";
            const string puuidB = "fake-puuid-b";

            MatchStatsExtension.InsertRow(new MatchStats(
                matchId, puuidA, "Ascent", "Competitive", 24, "Jett", 0,
                0, 0, 0, 0, 10, 0, 10, 0, 5, 50, 20, 2000, 1500,
                1, 1, 1, 1, 0, 0, 1800, DateTime.UtcNow, false, 15, "Red", 15));
            MatchStatsExtension.InsertRow(new MatchStats(
                matchId, puuidB, "Ascent", "Competitive", 24, "Sage", 7,
                0, 0, 0, 0, 12, 0, 8, 0, 6, 40, 25, 2200, 1600,
                1, 1, 1, 1, 0, 0, 1800, DateTime.UtcNow, true, 16, "Red", 16));

            try
            {
                MatchStatsExtension.UpdateRrAndTier(matchId, puuidA, 22, 18);

                MatchStats updatedA = MatchStatsExtension.GetRow(matchId, puuidA)!;
                MatchStats untouchedB = MatchStatsExtension.GetRow(matchId, puuidB)!;
                Assert.AreEqual(22, updatedA.Rr_change);
                Assert.AreEqual((byte)18, updatedA.New_Tier);
                Assert.AreEqual(10, updatedA.Kills);
                Assert.AreEqual(7, untouchedB.Rr_change);
                Assert.AreEqual((byte)16, untouchedB.New_Tier);
            }
            finally
            {
                MatchStatsExtension.DeleteMatch(matchId);
            }
        }

        [TestMethod]
        public void InsertRecaps_OneFailingRow_KeepsOthersAndRrUpdate()
        {
            DateTime now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
            string iso = OutboxExtension.FormatUtc(now);
            const ulong failingChannelId = 999001UL;
            const ulong healthyChannelId = 999002UL;

            using (var conn = new SqliteConnection(DbSettings.Sqlite))
            {
                conn.Open();
                using var cmd = new SqliteCommand(
                    $"CREATE TRIGGER tr_test_fail_recap BEFORE INSERT ON outbox WHEN NEW.target_channel_id = {failingChannelId} AND NEW.kind = '{Outbox.KindMatchRecap}' BEGIN SELECT RAISE(ABORT, 'simulated failure'); END;",
                    conn);
                cmd.ExecuteNonQuery();
            }

            try
            {
                Outbox failing = MakeRow("recap:fail", failingChannelId, now);
                Outbox healthy = MakeRow("recap:ok", healthyChannelId, now);
                Outbox rrUpdate = new(Outbox.KindRrUpdate, 0UL, new RrUpdatePayload { MatchId = "m1" }.ToJson(), "rr_update:m1:hash", Outbox.StatusPending, 0, iso, null, iso, null);

                var failures = OutboxExtension.InsertRecaps(new[] { failing, healthy }, rrUpdate);

                Assert.AreEqual(1, failures.Count);
                Assert.AreEqual("recap:fail", failures[0].Row.Dedupe_key);
                Assert.IsNull(OutboxExtension.GetByDedupeKey("recap:fail"));
                Assert.IsNotNull(OutboxExtension.GetByDedupeKey("recap:ok"));
                Assert.IsNotNull(OutboxExtension.GetByDedupeKey("rr_update:m1:hash"));
            }
            finally
            {
                using var conn = new SqliteConnection(DbSettings.Sqlite);
                conn.Open();
                using var cmd = new SqliteCommand("DROP TRIGGER IF EXISTS tr_test_fail_recap;", conn);
                cmd.ExecuteNonQuery();
            }
        }

        [TestMethod]
        public async Task DispatchDueAsync_RrUpdateAlwaysFalse_BackoffThenHourlyThenDeadAt24Hours()
        {
            DateTime createdAt = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(createdAt));
            string createdIso = OutboxExtension.FormatUtc(createdAt);
            string firstDueIso = OutboxExtension.FormatUtc(createdAt.Add(OutboxDispatcher.RrUpdateFirstDelay));
            string payloadJson = new RrUpdatePayload { MatchId = "m-rr-backoff" }.ToJson();

            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 0UL, payloadJson, "rr_update:m-rr-backoff:1", Outbox.StatusPending, 0, firstDueIso, null, createdIso, null)));

            int calls = 0;
            var dispatcher = new OutboxDispatcher(
                new RecordingNotifier(),
                NullLogger.Instance,
                clock,
                rrUpdateHandler: (_, _, _) => { calls++; return Task.FromResult(false); });

            // First attempt is not due before RrUpdateFirstDelay.
            Assert.AreEqual(0, await dispatcher.DispatchDueAsync());
            Assert.AreEqual(0, calls);

            clock.Advance(OutboxDispatcher.RrUpdateFirstDelay);

            int attempt = 0;
            DateTime? attempt8Time = null;
            DateTime? attempt9Time = null;
            while (true)
            {
                attempt++;
                int attempted = await dispatcher.DispatchDueAsync();
                Assert.AreEqual(1, attempted, $"Expected attempt {attempt} to run");
                Assert.AreEqual(attempt, calls);

                DateTime now = clock.GetUtcNow().UtcDateTime;
                if (attempt == 8) attempt8Time = now;
                if (attempt == 9) attempt9Time = now;

                Outbox row = OutboxExtension.GetByDedupeKey("rr_update:m-rr-backoff:1")!;
                if (row.Status == Outbox.StatusDead)
                {
                    Assert.AreEqual(createdAt.Add(OutboxDispatcher.RrUpdateGiveUpAfter), now);
                    break;
                }

                Assert.AreEqual(Outbox.StatusPending, row.Status);
                DateTime nextAttempt = DateTime.Parse(row.Next_attempt_at).ToUniversalTime();
                Assert.IsTrue(nextAttempt <= createdAt.Add(OutboxDispatcher.RrUpdateGiveUpAfter), "next_attempt_at must never exceed created_at + 24h");
                clock.Advance(nextAttempt - now);
            }

            Assert.AreEqual(createdAt.Add(TimeSpan.FromMinutes(32)), attempt8Time);
            Assert.AreEqual(attempt8Time!.Value.AddHours(1), attempt9Time);

            int callsAtDeath = calls;
            clock.Advance(TimeSpan.FromHours(24));
            Assert.AreEqual(0, await dispatcher.DispatchDueAsync());
            Assert.AreEqual(callsAtDeath, calls);
        }

        [TestMethod]
        public async Task DispatchDueAsync_RrUpdateHandlerThrows_RetriesRow()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            DateTime now = clock.GetUtcNow().UtcDateTime;
            string iso = OutboxExtension.FormatUtc(now);
            string payloadJson = new RrUpdatePayload { MatchId = "m-rr-throw" }.ToJson();

            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 0UL, payloadJson, "rr_update:m-rr-throw:1", Outbox.StatusPending, 0, iso, null, iso, null)));

            int calls = 0;
            var dispatcher = new OutboxDispatcher(
                new RecordingNotifier(),
                NullLogger.Instance,
                clock,
                rrUpdateHandler: (_, _, _) =>
                {
                    calls++;
                    if (calls == 1) throw new InvalidOperationException("temporary failure");
                    return Task.FromResult(true);
                });

            Assert.AreEqual(1, await dispatcher.DispatchDueAsync());
            Outbox afterFail = OutboxExtension.GetByDedupeKey("rr_update:m-rr-throw:1")!;
            Assert.AreEqual(Outbox.StatusPending, afterFail.Status);
            Assert.AreEqual(1, afterFail.Attempts);
            Assert.AreEqual("temporary failure", afterFail.Last_error);

            DateTime nextAttempt = DateTime.Parse(afterFail.Next_attempt_at).ToUniversalTime();
            clock.Advance(nextAttempt - clock.GetUtcNow().UtcDateTime);
            Assert.AreEqual(1, await dispatcher.DispatchDueAsync());
            Assert.AreEqual(Outbox.StatusSent, OutboxExtension.GetByDedupeKey("rr_update:m-rr-throw:1")!.Status);
        }

        [TestMethod]
        public async Task DispatchDueAsync_RrUpdate_NeverRecordsOutcome()
        {
            DateTime createdAt = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
            var clock = new MutableTimeProvider(new DateTimeOffset(createdAt));
            string iso = OutboxExtension.FormatUtc(createdAt);
            string oldIso = OutboxExtension.FormatUtc(createdAt.AddHours(-25));
            string payloadJson = new RrUpdatePayload { MatchId = "m-rr-metrics" }.ToJson();

            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 0UL, payloadJson, "rr_update:ok", Outbox.StatusPending, 0, iso, null, iso, null)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 0UL, payloadJson, "rr_update:retry", Outbox.StatusPending, 0, iso, null, iso, null)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 0UL, payloadJson, "rr_update:giveup", Outbox.StatusPending, 0, iso, null, oldIso, null)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 0UL, "not-json", "rr_update:invalid", Outbox.StatusPending, 0, iso, null, iso, null)));

            using Meter meter = new("TestRrUpdateMetrics");
            Counter<long> counter = meter.CreateCounter<long>("outbox.sends");
            var outcomes = new List<string>();
            using var listener = new MeterListener();
            listener.InstrumentPublished = (i, l) => { if (i.Meter == meter) l.EnableMeasurementEvents(i); };
            listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                foreach (var t in tags)
                {
                    if (t.Key == "outcome") outcomes.Add((string)t.Value!);
                }
            });
            listener.Start();

            var dispatcher = new OutboxDispatcher(
                new RecordingNotifier(),
                NullLogger.Instance,
                clock,
                counter,
                rrUpdateHandler: (row, _, _) => Task.FromResult(row.Dedupe_key == "rr_update:ok"));

            Assert.AreEqual(4, await dispatcher.DispatchDueAsync());
            Assert.AreEqual(0, outcomes.Count);
            Assert.AreEqual(Outbox.StatusSent, OutboxExtension.GetByDedupeKey("rr_update:ok")!.Status);
            Assert.AreEqual(Outbox.StatusPending, OutboxExtension.GetByDedupeKey("rr_update:retry")!.Status);
            Assert.AreEqual(Outbox.StatusDead, OutboxExtension.GetByDedupeKey("rr_update:giveup")!.Status);
            Assert.AreEqual(Outbox.StatusDead, OutboxExtension.GetByDedupeKey("rr_update:invalid")!.Status);
        }

        [TestMethod]
        public void Prune_DeletesFinishedRrUpdateAfter30DaysAndGivenUpAfter90Days()
        {
            DateTime now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
            string d31 = OutboxExtension.FormatUtc(now.AddDays(-31));
            string d29 = OutboxExtension.FormatUtc(now.AddDays(-29));
            string d91 = OutboxExtension.FormatUtc(now.AddDays(-91));
            string d89 = OutboxExtension.FormatUtc(now.AddDays(-89));
            string json = new RrUpdatePayload { MatchId = "m-prune" }.ToJson();

            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 0UL, json, "rr:sent-31", Outbox.StatusSent, 1, d31, null, d31, d31)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 0UL, json, "rr:sent-29", Outbox.StatusSent, 1, d29, null, d29, d29)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 0UL, json, "rr:dead-91", Outbox.StatusDead, 30, d91, "gave up", d91, null)));
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 0UL, json, "rr:dead-89", Outbox.StatusDead, 30, d89, "gave up", d89, null)));

            Assert.AreEqual(1, OutboxExtension.PruneSent(now, OutboxDispatcher.DefaultRetention));
            Assert.IsNull(OutboxExtension.GetByDedupeKey("rr:sent-31"));
            Assert.IsNotNull(OutboxExtension.GetByDedupeKey("rr:sent-29"));
            Assert.IsNotNull(OutboxExtension.GetByDedupeKey("rr:dead-91"));

            Assert.AreEqual(1, OutboxExtension.PruneDead(now, OutboxDispatcher.DeadRetention));
            Assert.IsNull(OutboxExtension.GetByDedupeKey("rr:dead-91"));
            Assert.IsNotNull(OutboxExtension.GetByDedupeKey("rr:dead-89"));
        }

        [TestMethod]
        public async Task DispatchDueAsync_RrUpdateHandlerCancelled_LeavesRowRetryableAndStopsLoop()
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            DateTime now = clock.GetUtcNow().UtcDateTime;
            string iso = OutboxExtension.FormatUtc(now);
            string payloadJson = new RrUpdatePayload { MatchId = "m-rr-cancel" }.ToJson();
            Assert.IsTrue(OutboxExtension.InsertRow(new Outbox(Outbox.KindRrUpdate, 0UL, payloadJson, "rr_update:m-rr-cancel:1", Outbox.StatusPending, 0, iso, null, iso, null)));

            using var cts = new CancellationTokenSource();
            var dispatcher = new OutboxDispatcher(
                new RecordingNotifier(),
                NullLogger.Instance,
                clock,
                rrUpdateHandler: (_, _, ct) =>
                {
                    cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Task.FromResult(true);
                });

            int attempted = await dispatcher.DispatchDueAsync(cts.Token);
            Assert.AreEqual(1, attempted);

            Outbox row = OutboxExtension.GetByDedupeKey("rr_update:m-rr-cancel:1")!;
            Assert.AreEqual(Outbox.StatusPending, row.Status);
        }
    }
}
