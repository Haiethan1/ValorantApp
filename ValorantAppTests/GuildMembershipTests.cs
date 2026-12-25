using Discord;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.DiscordBot;

namespace ValorantAppTests
{
    [TestClass]
    [DoNotParallelize]
    public class GuildMembershipTests
    {
        private sealed class Notifier : IDiscordNotifier
        {
            public Func<ulong, bool> Left = _ => false;
            public bool Throw;
            public List<(string? Text, Embed Embed)> Sent = new();
            public int GuildCount => 1;
            public Task<bool> HasLeftGuildAsync(ulong channelId, ulong userId) => Throw
                ? Task.FromException<bool>(new Exception("lookup failed")) : Task.FromResult(Left(userId));
            public Task<ulong?> SendEmbedAsync(ulong channelId, string? text, EmbedBuilder embed)
            {
                Sent.Add((text, embed.Build()));
                return Task.FromResult<ulong?>(42);
            }
            public Task<bool> EditEmbedAsync(ulong channelId, ulong messageId, EmbedBuilder embed) => Task.FromResult(true);
            public Task SetStatusAsync(string text) => Task.CompletedTask;
        }

        private static OutboxEmbedPayload Payload() => new()
        {
            Text = "<@1> <@2> ", Title = "recap",
            Fields = new()
            {
                new() { Name = "one", Value = "one stats", DiscordUserId = 1 },
                new() { Name = "two", Value = "two stats", DiscordUserId = 2 },
                new() { Name = "match", Value = "match stats" }
            }
        };

        [TestMethod]
        public async Task Filter_MixedPlayers_LeavesOriginalUntouched()
        {
            var payload = Payload();
            string original = payload.ToJson();
            var filtered = await payload.FilterDepartedAsync(5, new Notifier { Left = id => id == 1 });
            Assert.IsNotNull(filtered);
            Assert.AreEqual(" <@2> ", filtered.Text);
            Assert.AreEqual(2, filtered.Fields.Count);
            Assert.AreEqual("two", filtered.Fields[0].Name);
            Assert.AreEqual("match", filtered.Fields[1].Name);
            Assert.AreEqual(original, payload.ToJson());
        }

        [TestMethod]
        public async Task Filter_UnknownAndOldPayload_AreUnchanged()
        {
            var payload = Payload();
            string original = payload.ToJson();
            Assert.AreEqual(original, (await payload.FilterDepartedAsync(5, new Notifier { Throw = true }))!.ToJson());
            Assert.AreEqual(original, (await payload.FilterDepartedAsync(5, new Notifier()))!.ToJson());
            foreach (var field in payload.Fields) field.DiscordUserId = null;
            original = payload.ToJson();
            Assert.AreEqual(original, (await payload.FilterDepartedAsync(5, new Notifier { Left = _ => true }))!.ToJson());
        }

        [DataTestMethod]
        [DataRow(Outbox.KindMatchRecap)]
        [DataRow(Outbox.KindRankChange)]
        [DataRow(Outbox.KindDailyReport)]
        public async Task Dispatcher_AllDeparted_KeepsSentRow(string kind)
        {
            string key = "membership-test-" + kind;
            DateTime now = DateTime.UtcNow;
            string timestamp = OutboxExtension.FormatUtc(now);
            var row = new Outbox(kind, 5, Payload().ToJson(), key, Outbox.StatusPending, 0, timestamp, null, timestamp, null);
            var notifier = new Notifier { Left = _ => true };
            try
            {
                Assert.IsTrue(OutboxExtension.InsertRow(row));
                var dispatcher = new OutboxDispatcher(notifier, NullLogger.Instance);
                Assert.AreEqual(1, await dispatcher.DispatchDueAsync());
                Assert.AreEqual(0, notifier.Sent.Count);
                var saved = OutboxExtension.GetByDedupeKey(key);
                Assert.IsNotNull(saved);
                Assert.AreEqual(Outbox.StatusSent, saved.Status);
                Assert.IsNull(saved.Message_id);
                Assert.AreEqual(row.Payload_json, saved.Payload_json);
                Assert.AreEqual(0, await dispatcher.DispatchDueAsync());
            }
            finally { OutboxExtension.DeleteAllRows(); }
        }

        [TestMethod]
        public async Task GuildLookup_PresentMissingThrowsAndNoGuild()
        {
            var guild = new Mock<IGuild>();
            guild.SetupGet(x => x.Id).Returns(5UL);
            Func<ulong, ulong, Task<IGuildUser?>> present = (_, _) => Task.FromResult<IGuildUser?>(Mock.Of<IGuildUser>());
            Func<ulong, ulong, Task<IGuildUser?>> missing = (_, _) => Task.FromResult<IGuildUser?>(null);
            Func<ulong, ulong, Task<IGuildUser?>> throws = (_, _) => Task.FromException<IGuildUser?>(new Exception());
            Assert.IsFalse(await DiscordNotifier.HasLeftGuildAsync(guild.Object, 1, present, NullLogger.Instance));
            Assert.IsTrue(await DiscordNotifier.HasLeftGuildAsync(guild.Object, 1, missing, NullLogger.Instance));
            Assert.IsFalse(await DiscordNotifier.HasLeftGuildAsync(guild.Object, 1, throws, NullLogger.Instance));
            Assert.IsFalse(await DiscordNotifier.HasLeftGuildAsync(null, 1, missing, NullLogger.Instance));
        }
    }
}
