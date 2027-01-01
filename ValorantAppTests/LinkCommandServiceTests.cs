using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System;
using System.Collections.Generic;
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
    /// Component tests for LinkCommandService (/addme, /addchannel, /deletechannel, /deleteuser logic).
    /// Note: These tests share static DB state (SQLite connection), so MSTest must run them sequentially.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class LinkCommandServiceTests
    {
        #region Helpers

        private static string CreateAccountJson(string puuid, string name, string tag) =>
            $"{{\"status\":200,\"data\":{{\"puuid\":\"{puuid}\",\"region\":\"na\",\"account_level\":50,\"name\":\"{name}\",\"tag\":\"{tag}\"}}}}";

        private sealed class CapturingLogger<T> : ILogger<T>
        {
            public List<(string Message, Exception? Exception)> Entries { get; } = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => Entries.Add((formatter(state, exception), exception));
        }

        private class StubHttpMessageHandler : HttpMessageHandler
        {
            private readonly string? _accountJson;
            private readonly HttpStatusCode _statusCode;
            public Exception? Error { get; set; }

            public StubHttpMessageHandler(string? accountJson = null, HttpStatusCode statusCode = HttpStatusCode.OK)
            {
                _accountJson = accountJson;
                _statusCode = statusCode;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
            {
                if (Error != null) throw Error;
                string url = req.RequestUri?.ToString() ?? string.Empty;
                if (_statusCode == HttpStatusCode.OK && _accountJson != null && url.Contains("v2/account", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(_accountJson, System.Text.Encoding.UTF8, "application/json")
                    });
                }
                return Task.FromResult(new HttpResponseMessage(_statusCode == HttpStatusCode.OK ? HttpStatusCode.NotFound : _statusCode)
                {
                    Content = new StringContent("{\"status\":404,\"message\":\"Not Found\"}", System.Text.Encoding.UTF8, "application/json")
                });
            }
        }

        private class TimeoutHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromException<HttpResponseMessage>(new TaskCanceledException());
        }

        private static (LinkCommandService Service, BaseValorantProgram Program) CreateService(HttpMessageHandler? handler = null, ILogger<LinkCommandService>? logger = null)
        {
            var httpClient = new HttpClient(new LegacyWireHandler(handler ?? new StubHttpMessageHandler()))
            {
                BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/")
            };
            var henrikApi = new ValorantApp.HenrikApi(httpClient, NullLogger<BaseValorantProgram>.Instance);

            var services = new ServiceCollection();
            services.AddSingleton<ILogger<BaseValorantProgram>>(NullLogger<BaseValorantProgram>.Instance);
            var serviceProvider = services.BuildServiceProvider();

            var program = new BaseValorantProgram(new RecordingNotifier(), henrikApi, NullLogger<BaseValorantProgram>.Instance);
            var service = new LinkCommandService(program, henrikApi, serviceProvider, logger ?? NullLogger<LinkCommandService>.Instance);
            return (service, program);
        }

        private static void SeedUser(string puuid, string username, string tag, ulong discordId, params ulong[] channelIds)
        {
            ValorantUsersExtension.InsertRow(new ValorantUsers(username, tag, "na", puuid, discordId));
            foreach (ulong channelId in channelIds)
            {
                ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuid, channelId));
            }
        }

        private static void CleanupUser(string puuid, ulong discordId)
        {
            foreach (ulong channelId in ValorantChannelMappingsExtension.GetRowDiscordId(puuid).ToList())
            {
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(puuid, channelId));
            }
            ValorantUsersExtension.DeleteRow(puuid, discordId);
        }

        #endregion

        [TestMethod]
        public async Task AddUser_TemporaryExpiryAndLimits()
        {
            const string first = "temporary-account-74";
            const string second = "temporary-account-74-other";
            const ulong discordId = 740001, channel = 740002;
            var (service, _) = CreateService(new StubHttpMessageHandler(CreateAccountJson(first, "Temp", "NA1")));
            try
            {
                Assert.IsFalse((await service.AddUser(discordId, "Temp", "NA1", channel, 0)).Success);
                Assert.IsFalse((await service.AddUser(discordId, "Temp", "NA1", channel, 31)).Success);
                var added = await service.AddUser(discordId, "Temp", "NA1", channel, 3);
                Assert.IsTrue(added.Success);
                var row = ValorantUsersExtension.GetRow(first)!;
                Assert.IsNotNull(row.Expires_at);
                StringAssert.Contains(added.Message, $"<t:{new DateTimeOffset(row.Expires_at.Value).ToUnixTimeSeconds()}:f>");
                var (otherService, _) = CreateService(new StubHttpMessageHandler(CreateAccountJson(second, "Other", "NA1")));
                Assert.IsFalse((await otherService.AddUser(discordId, "Other", "NA1", channel, 2)).Success);
                Assert.IsTrue((await service.AddUser(discordId, "Temp", "NA1", channel)).Success);
                Assert.IsNull(ValorantUsersExtension.GetRow(first)!.Expires_at);
                Assert.IsFalse((await service.AddUser(discordId, "Temp", "NA1", channel, 2)).Success);
            }
            finally
            {
                CleanupUser(first, discordId);
                CleanupUser(second, discordId);
            }
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task AddUser_PermanentAndTemporaryAllowedInEitherOrder(bool permanentFirst)
        {
            const string permanent = "limit-permanent-74", temporary = "limit-temporary-74", third = "limit-third-74";
            const ulong owner = 740050, channel = 740051;
            var (permanentService, _) = CreateService(new StubHttpMessageHandler(CreateAccountJson(permanent, "Perm", "NA1")));
            var (temporaryService, _) = CreateService(new StubHttpMessageHandler(CreateAccountJson(temporary, "Temp", "NA1")));
            var (thirdService, _) = CreateService(new StubHttpMessageHandler(CreateAccountJson(third, "Third", "NA1")));
            try
            {
                if (permanentFirst)
                {
                    Assert.IsTrue((await permanentService.AddUser(owner, "Perm", "NA1", channel)).Success);
                    Assert.IsTrue((await temporaryService.AddUser(owner, "Temp", "NA1", channel, 2)).Success);
                }
                else
                {
                    Assert.IsTrue((await temporaryService.AddUser(owner, "Temp", "NA1", channel, 2)).Success);
                    Assert.IsTrue((await permanentService.AddUser(owner, "Perm", "NA1", channel)).Success);
                }
                Assert.IsFalse((await thirdService.AddUser(owner, "Third", "NA1", channel)).Success);
                Assert.IsFalse((await temporaryService.AddUser(owner, "Temp", "NA1", channel)).Success);
                var permanentRow = ValorantUsersExtension.GetRow(permanent)!;
                Assert.IsFalse((await permanentService.AddUser(owner, "Perm", "NA1", channel, 2)).Success);
                Assert.IsNull(ValorantUsersExtension.GetRow(permanent)!.Expires_at);
                Assert.AreEqual(permanentRow.Is_active, ValorantUsersExtension.GetRow(permanent)!.Is_active);
                ValorantUsersExtension.SetDuration(temporary, DateTime.UtcNow.AddDays(-1), false, DateTime.UtcNow);
                Assert.IsTrue((await thirdService.AddUser(owner, "Third", "NA1", channel, 2)).Success);
            }
            finally
            {
                CleanupUser(permanent, owner);
                CleanupUser(temporary, owner);
                CleanupUser(third, owner);
            }
        }

        [TestMethod]
        public async Task AddUser_ExpiredAccountRequiresOwnerAndResetsCursor()
        {
            const string puuid = "expired-owner-74";
            const ulong owner = 740020, other = 740021, channel = 740022;
            var old = DateTime.UtcNow.AddDays(-20);
            ValorantUsersExtension.InsertRow(new ValorantUsers("Temp", "NA1", "na", puuid, owner,
                next_poll_at: old, last_polled_at: old, is_active: false, expires_at: old));
            var (service, _) = CreateService(new StubHttpMessageHandler(CreateAccountJson(puuid, "Temp", "NA1")));
            try
            {
                Assert.IsFalse((await service.AddUser(other, "Temp", "NA1", channel, 2)).Success);
                Assert.IsTrue((await service.AddUser(owner, "Temp", "NA1", channel, 2)).Success);
                var row = ValorantUsersExtension.GetRow(puuid)!;
                Assert.IsTrue(row.Is_active);
                Assert.IsNull(row.Next_poll_at);
                Assert.IsNull(row.Last_polled_at);
                Assert.IsNotNull(row.Active_since);
                var activeSince = row.Active_since;
                var last = DateTime.UtcNow;
                ValorantUsersExtension.UpdatePollCursor(new[] { puuid }, last, last.AddMinutes(1));
                var next = ValorantUsersExtension.GetRow(puuid)!.Next_poll_at;
                Assert.IsTrue((await service.AddUser(owner, "Temp", "NA1", channel, 4)).Success);
                row = ValorantUsersExtension.GetRow(puuid)!;
                Assert.AreEqual(last, row.Last_polled_at);
                Assert.AreEqual(next, row.Next_poll_at);
                Assert.AreEqual(activeSince, row.Active_since);
            }
            finally { CleanupUser(puuid, owner); }
        }

        [TestMethod]
        public async Task LookupAndChannels_PreferPermanentAndCoverBothAccounts()
        {
            const string temp = "temporary-lookup-74", permanent = "permanent-lookup-74";
            const ulong discordId = 740003, channel = 740004, addedChannel = 740005;
            ValorantUsersExtension.InsertRow(new ValorantUsers("Temp", "NA1", "na", temp, discordId, expires_at: DateTime.UtcNow.AddDays(1)));
            SeedUser(permanent, "Permanent", "NA1", discordId, channel);
            ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(temp, channel));
            var (service, _) = CreateService();
            try
            {
                Assert.AreEqual(permanent, ValorantUsersExtension.GetRowDiscordId(discordId)!.Val_puuid);
                Assert.IsTrue(service.AddChannel(discordId, "User", addedChannel).Success);
                Assert.IsTrue(ValorantChannelMappingsExtension.GetRowDiscordId(temp).Contains(addedChannel));
                Assert.IsTrue(ValorantChannelMappingsExtension.GetRowDiscordId(permanent).Contains(addedChannel));
                Assert.IsTrue((await service.RemoveChannel(discordId, "User", addedChannel)).Success);
                Assert.IsFalse(ValorantChannelMappingsExtension.GetRowDiscordId(temp).Contains(addedChannel));
                Assert.IsFalse(ValorantChannelMappingsExtension.GetRowDiscordId(permanent).Contains(addedChannel));
            }
            finally
            {
                CleanupUser(temp, discordId);
                CleanupUser(permanent, discordId);
            }
        }

        [TestMethod]
        public void Lookup_OnlyTemporaryThenExpired()
        {
            const string puuid = "lookup-only-temp-74";
            const ulong owner = 740060;
            ValorantUsersExtension.InsertRow(new ValorantUsers("Temp", "NA1", "na", puuid, owner, expires_at: DateTime.UtcNow.AddDays(1)));
            try
            {
                Assert.AreEqual(puuid, ValorantUsersExtension.GetRowDiscordId(owner)!.Val_puuid);
                ValorantUsersExtension.SetDuration(puuid, DateTime.UtcNow.AddDays(-1), false, DateTime.UtcNow);
                var (_, program) = CreateService();
                Assert.IsFalse(program.ContainsValorantUser(puuid));
                Assert.IsNull(ValorantUsersExtension.GetRowDiscordId(owner));
            }
            finally { CleanupUser(puuid, owner); }
        }

        [TestMethod]
        public async Task RemoveChannel_RemovesExpiredAccountMapping()
        {
            const string puuid = "expired-channel-74";
            const ulong owner = 740030, channel = 740031, keep = 740032;
            ValorantUsersExtension.InsertRow(new ValorantUsers("Temp", "NA1", "na", puuid, owner,
                is_active: false, expires_at: DateTime.UtcNow.AddDays(-1)));
            ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuid, channel));
            ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuid, keep));
            var (service, _) = CreateService();
            try
            {
                Assert.IsTrue((await service.RemoveChannel(owner, "User", channel)).Success);
                Assert.IsFalse(ValorantChannelMappingsExtension.GetRowDiscordId(puuid).Contains(channel));
                Assert.IsTrue((await service.RemoveChannel(owner, "User", keep)).Success);
                Assert.IsNull(ValorantUsersExtension.GetRow(puuid));
            }
            finally { CleanupUser(puuid, owner); }
        }

        private sealed class ConcurrentAccountHandler : HttpMessageHandler
        {
            private readonly TaskCompletionSource<bool> _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _count;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (Interlocked.Increment(ref _count) == 2) _both.TrySetResult(true);
                await _both.Task;
                string name = request.RequestUri!.AbsolutePath.Contains("First") ? "First" : "Second";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(CreateAccountJson("concurrent-74-" + name, name, "NA1")) };
            }
        }

        [TestMethod]
        public async Task AddUser_ConcurrentTemporaryAccounts_OnlyOneSucceeds()
        {
            const ulong owner = 740090, channel = 740091;
            var handler = new ConcurrentAccountHandler();
            var (first, _) = CreateService(handler);
            var (second, _) = CreateService(handler);
            try
            {
                var results = await Task.WhenAll(first.AddUser(owner, "First", "NA1", channel, 2), second.AddUser(owner, "Second", "NA1", channel, 2));
                Assert.AreEqual(1, results.Count(result => result.Success));
                Assert.AreEqual(1, ValorantUsersExtension.GetAllRows().Count(row => row.Disc_id == owner && row.Is_active));
            }
            finally
            {
                CleanupUser("concurrent-74-First", owner);
                CleanupUser("concurrent-74-Second", owner);
            }
        }

        [TestMethod]
        public async Task RemoveChannel_ExpiredAccountWithAnotherChannel_RemainsAssociated()
        {
            const string puuid = "expired-channel-message-74";
            const ulong owner = 740092, channel = 740093, keep = 740094;
            ValorantUsersExtension.InsertRow(new ValorantUsers("Temp", "NA1", "na", puuid, owner, is_active: false, expires_at: DateTime.UtcNow.AddDays(-1)));
            ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuid, channel));
            ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuid, keep));
            var (service, _) = CreateService();
            try
            {
                var result = await service.RemoveChannel(owner, "User", channel);
                Assert.IsTrue(result.Success);
                Assert.AreEqual("Channel is deleted for Discord User User", result.Message);
                Assert.IsNotNull(ValorantUsersExtension.GetRow(puuid));
            }
            finally { CleanupUser(puuid, owner); }
        }

        #region AddChannel Tests

        [TestMethod]
        public void AddChannel_UnknownUser_ReturnsError()
        {
            var (service, _) = CreateService();
            var result = service.AddChannel(100001UL, "GhostUser", 200001UL);
            Assert.IsFalse(result.Success);
            Assert.AreEqual("Could not find Valorant User for Discord User GhostUser", result.Message);
        }

        [TestMethod]
        public void AddChannel_KnownUser_NewChannel_ReturnsOkAndStoresMapping()
        {
            const string puuid = "10000000-0000-0000-0000-000000000002";
            const ulong discordId = 100002UL, channel1 = 200001UL, channel2 = 200002UL;
            SeedUser(puuid, "TestUser", "NA1", discordId, channel1);
            var (service, _) = CreateService();
            try
            {
                var result = service.AddChannel(discordId, "TestDiscord", channel2);
                Assert.IsTrue(result.Success);
                Assert.AreEqual("Channel is added for Discord User TestDiscord", result.Message);
                Assert.IsTrue(ValorantChannelMappingsExtension.GetRowDiscordId(puuid).ToHashSet().Contains(channel2));
            }
            finally
            {
                CleanupUser(puuid, discordId);
            }
        }

        [TestMethod]
        public void AddChannel_SameChannelAgain_ReturnsError()
        {
            const string puuid = "10000000-0000-0000-0000-000000000003";
            const ulong discordId = 100003UL, channelId = 200003UL;
            SeedUser(puuid, "TestUser", "NA1", discordId, channelId);
            var (service, _) = CreateService();
            try
            {
                var result = service.AddChannel(discordId, "TestDiscord", channelId);
                Assert.IsFalse(result.Success);
                Assert.AreEqual("Channel is already present or could not be added for Discord User TestDiscord", result.Message);
            }
            finally
            {
                CleanupUser(puuid, discordId);
            }
        }

        #endregion

        #region RemoveChannel Tests

        [TestMethod]
        public async Task RemoveChannel_UnknownUser_ReturnsError()
        {
            var (service, _) = CreateService();
            var result = await service.RemoveChannel(100004UL, "GhostUser", 200001UL);
            Assert.IsFalse(result.Success);
            Assert.AreEqual("Could not find Valorant User for Discord User GhostUser", result.Message);
        }

        [TestMethod]
        public async Task RemoveChannel_UserNotInChannel_ReturnsError()
        {
            const string puuid = "10000000-0000-0000-0000-000000000005";
            const ulong discordId = 100005UL, userChannel = 200005UL, nonUserChannel = 200099UL;
            SeedUser(puuid, "TestUser", "NA1", discordId, userChannel);
            var (service, _) = CreateService();
            try
            {
                var result = await service.RemoveChannel(discordId, "TestDiscord", nonUserChannel);
                Assert.IsFalse(result.Success);
                Assert.AreEqual("Channel is not present or could not be removed for Discord User TestDiscord", result.Message);
            }
            finally
            {
                CleanupUser(puuid, discordId);
            }
        }

        [TestMethod]
        public async Task RemoveChannel_UserWithTwoChannels_RemovesOneAndKeepsUser()
        {
            const string puuid = "10000000-0000-0000-0000-000000000006";
            const ulong discordId = 100006UL, channel1 = 200006UL, channel2 = 200007UL;
            SeedUser(puuid, "TestUser", "NA1", discordId, channel1, channel2);
            var (service, program) = CreateService();
            try
            {
                var result = await service.RemoveChannel(discordId, "TestDiscord", channel1);
                Assert.IsTrue(result.Success);
                Assert.AreEqual("Channel is deleted for Discord User TestDiscord", result.Message);
                Assert.IsNotNull(ValorantUsersExtension.GetRow(puuid));
                Assert.IsNotNull(program.GetValorantUser(puuid));
                var remaining = ValorantChannelMappingsExtension.GetRowDiscordId(puuid).ToHashSet();
                Assert.IsFalse(remaining.Contains(channel1));
                Assert.IsTrue(remaining.Contains(channel2));
            }
            finally
            {
                CleanupUser(puuid, discordId);
            }
        }

        [TestMethod]
        public async Task RemoveChannel_UserWithOneChannel_RemovesChannelAndUnlinksUser()
        {
            const string puuid = "10000000-0000-0000-0000-000000000007";
            const ulong discordId = 100007UL, channelId = 200008UL;
            SeedUser(puuid, "TestUser", "NA1", discordId, channelId);
            var (service, program) = CreateService();
            try
            {
                var result = await service.RemoveChannel(discordId, "TestDiscord", channelId);
                Assert.IsTrue(result.Success);
                Assert.AreEqual("Discord User TestDiscord is no longer associated to Shamebot.", result.Message);
                Assert.IsNull(ValorantUsersExtension.GetRow(puuid));
                Assert.IsNull(program.GetValorantUser(puuid));
            }
            finally
            {
                CleanupUser(puuid, discordId);
            }
        }

        #endregion

        #region AddUser Tests

        [TestMethod]
        [DataRow(null, "NA1")]
        [DataRow("", "NA1")]
        [DataRow("TestUser", null)]
        [DataRow("TestUser", "")]
        public async Task AddUser_NullOrEmptyUsernameOrTag_ReturnsError(string? username, string? tagname)
        {
            var (service, _) = CreateService();
            var result = await service.AddUser(100008UL, username, tagname, 200001UL);
            Assert.IsFalse(result.Success);
            Assert.AreEqual("Riot username or tagname cannot be empty", result.Message);
        }

        [TestMethod]
        public async Task AddUser_DiscordUserAlreadyLinked_ReturnsError()
        {
            const string puuid = "10000000-0000-0000-0000-000000000009";
            const ulong discordId = 100009UL, channelId = 200009UL;
            SeedUser(puuid, "OldName", "OldTag", discordId, channelId);
            var (service, _) = CreateService();
            try
            {
                var result = await service.AddUser(discordId, "NewName", "NewTag", channelId);
                Assert.IsFalse(result.Success);
                Assert.AreEqual("Shamebot only accepts one valorant account per discord user!", result.Message);
            }
            finally
            {
                CleanupUser(puuid, discordId);
            }
        }

        [TestMethod]
        public async Task AddUser_HappyPath_CreatesUserAndMapping()
        {
            const string puuid = "10000000-0000-0000-0000-000000000010";
            const ulong discordId = 100010UL, channelId = 200010UL;
            const string username = "NewGamer", tagname = "NA1";
            var handler = new StubHttpMessageHandler(CreateAccountJson(puuid, username, tagname));
            var (service, program) = CreateService(handler);
            try
            {
                var result = await service.AddUser(discordId, username, tagname, channelId);
                Assert.IsTrue(result.Success);
                Assert.AreEqual($"Valorant User {username}#{tagname} created!", result.Message);

                var userRow = ValorantUsersExtension.GetRow(puuid);
                Assert.IsNotNull(userRow);
                Assert.AreEqual(username, userRow.Val_username);
                Assert.AreEqual(tagname, userRow.Val_tagname);
                Assert.AreEqual(discordId, userRow.Disc_id);
                Assert.AreEqual("na", userRow.Val_affinity);

                Assert.IsTrue(ValorantChannelMappingsExtension.GetRowDiscordId(puuid).ToHashSet().Contains(channelId));
                var programUser = program.GetValorantUser(puuid);
                Assert.IsNotNull(programUser);
                Assert.AreEqual(username, programUser.UserInfo.Val_username);
                Assert.AreEqual("na", programUser.UserInfo.Val_affinity);
            }
            finally
            {
                CleanupUser(puuid, discordId);
            }
        }

        [TestMethod]
        public async Task AddUser_CreatesUserWithNaAffinity()
        {
            const string puuid = "10000000-0000-0000-0000-000000000020";
            const ulong discordId = 100020UL, channelId = 200020UL;
            const string username = "AffinityUser", tagname = "NA1";
            var handler = new StubHttpMessageHandler(CreateAccountJson(puuid, username, tagname));
            var (service, program) = CreateService(handler);
            try
            {
                var result = await service.AddUser(discordId, username, tagname, channelId);
                Assert.IsTrue(result.Success);

                var userRow = ValorantUsersExtension.GetRow(puuid);
                Assert.IsNotNull(userRow);
                Assert.AreEqual("na", userRow.Val_affinity);

                var programUser = program.GetValorantUser(puuid);
                Assert.IsNotNull(programUser);
                Assert.AreEqual("na", programUser.UserInfo.Val_affinity);
            }
            finally
            {
                CleanupUser(puuid, discordId);
            }
        }

        [TestMethod]
        public async Task AddUser_PuuidAlreadyLinkedToDifferentDiscordUser_ReturnsError()
        {
            const string puuid = "10000000-0000-0000-0000-000000000011";
            const ulong discordId1 = 100011UL, discordId2 = 100012UL, channelId = 200011UL;
            const string username = "SharedAcc", tagname = "NA1";
            SeedUser(puuid, username, tagname, discordId1, channelId);
            var handler = new StubHttpMessageHandler(CreateAccountJson(puuid, username, tagname));
            var (service, _) = CreateService(handler);
            try
            {
                var result = await service.AddUser(discordId2, username, tagname, channelId);
                Assert.IsFalse(result.Success);
                Assert.AreEqual("Shamebot only accepts one instance of a valorant account! Please ensure no one else is using your account.", result.Message);
                Assert.IsNull(ValorantUsersExtension.GetRowDiscordId(discordId2));
            }
            finally
            {
                CleanupUser(puuid, discordId1);
                CleanupUser(puuid, discordId2);
            }
        }

        [TestMethod]
        public async Task AddUser_HttpException_DoesNotLogDetails()
        {
            const string detail = "recognizable account HTTP failure";
            const ulong discordId = 100013UL, channelId = 200013UL;
            var handler = new StubHttpMessageHandler { Error = new HttpRequestException(detail) };
            var logger = new CapturingLogger<LinkCommandService>();
            var (service, _) = CreateService(handler, logger);

            var result = await service.AddUser(discordId, "NotFoundUser", "0000", channelId);

            Assert.IsFalse(result.Success);
            Assert.AreEqual("API or connection failed. Please try again.", result.Message);
            Assert.IsTrue(logger.Entries.Count > 0);
            Assert.IsTrue(logger.Entries.All(entry => !entry.Message.Contains(detail) &&
                !(entry.Exception?.ToString().Contains(detail) ?? false)));
        }

        [TestMethod]
        public async Task AddUser_AccountLookupFails_ReturnsError()
        {
            const ulong discordId = 100013UL, channelId = 200013UL;
            var handler = new StubHttpMessageHandler(statusCode: HttpStatusCode.NotFound);
            var (service, _) = CreateService(handler);

            var result = await service.AddUser(discordId, "NotFoundUser", "0000", channelId);
            Assert.IsFalse(result.Success);
            Assert.AreEqual("Valorant user not found. Please check the name and tag.", result.Message);
            Assert.IsNull(ValorantUsersExtension.GetRowDiscordId(discordId));
        }

        [TestMethod]
        [DataRow(HttpStatusCode.NotFound, "Valorant user not found. Please check the name and tag.")]
        [DataRow(HttpStatusCode.TooManyRequests, "API rate limited. Please try again in a minute.")]
        [DataRow(HttpStatusCode.InternalServerError, "API failed to respond. Please try again.")]
        public async Task AddUser_ApiFailure_ReportsStatus(HttpStatusCode status, string message)
        {
            var (service, _) = CreateService(new StubHttpMessageHandler(statusCode: status));
            var result = await service.AddUser(100013UL, "Player", "NA1", 200013UL);
            Assert.IsFalse(result.Success);
            Assert.AreEqual(message, result.Message);
        }

        [TestMethod]
        public async Task AddUser_Timeout_ReportsTimeout()
        {
            var (service, _) = CreateService(new TimeoutHandler());
            var result = await service.AddUser(100013UL, "Player", "NA1", 200013UL);
            Assert.IsFalse(result.Success);
            Assert.AreEqual("API request timed out. Please try again.", result.Message);
        }

        #endregion
    }
}
