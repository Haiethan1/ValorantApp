using Discord;
using Discord.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.DiscordBot;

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
            public List<(ulong ChannelId, string? Text, Embed Embed)> Sent { get; } = new();
            public int GuildCount => 1;

            public ScriptedNotifier(Func<ulong, Task> onSend) => _onSend = onSend;

            public async Task SendEmbedAsync(ulong channelId, string? text, EmbedBuilder embed)
            {
                await _onSend(channelId);
                Sent.Add((channelId, text, embed.Build()));
            }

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
    }
}
