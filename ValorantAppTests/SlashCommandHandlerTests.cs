using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ValorantApp;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.DiscordBot;
using ValorantApp.HenrikJson;
using ValorantApp.Valorant;
using ValorantApp.Valorant.Enums;

namespace ValorantAppTests
{
    /// <summary>
    /// Handler tests for DiscordBotSlashCommands (option parsing, caller vs target IDs,
    /// embed building, dev-owner/env gating, defer/follow-up routing, and InteractionService loading).
    /// Note: These tests share static DB state (SQLite connection) and AppConfig.Current, so MSTest runs them sequentially.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class SlashCommandHandlerTests
    {
        private const string CallerPuuid = "11111111-2222-3333-4444-000000000001";
        private const string TargetPuuid = "11111111-2222-3333-4444-000000000002";
        private const ulong CallerDiscordId = 100000000000000001UL;
        private const ulong TargetDiscordId = 100000000000000002UL;
        private const ulong OwnerDiscordId = 200000000000000001UL;
        private const ulong TeamOwnerDiscordId = 200000000000000002UL;
        private const ulong NonOwnerDiscordId = 300000000000000001UL;
        private const ulong TestChannelId = 900000000000000001UL;
        private const ulong SecondChannelId = 900000000000000002UL;

        #region Helpers

        private sealed class StubHttpMessageHandler : HttpMessageHandler
        {
            private readonly string? _mmrJson;
            private readonly string? _accountJson;
            private readonly HttpStatusCode _statusCode;

            public string? LastRequestUrl { get; private set; }

            public StubHttpMessageHandler(string? mmrJson = null, string? accountJson = null, HttpStatusCode statusCode = HttpStatusCode.OK)
            {
                _mmrJson = mmrJson;
                _accountJson = accountJson;
                _statusCode = statusCode;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
            {
                string url = req.RequestUri?.ToString() ?? string.Empty;
                LastRequestUrl = url;

                if (_statusCode == HttpStatusCode.OK && _mmrJson != null && url.Contains("v3/by-puuid/mmr/", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(_mmrJson, Encoding.UTF8, "application/json")
                    });
                }

                if (_statusCode == HttpStatusCode.OK && _accountJson != null && url.Contains("v2/account", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(_accountJson, Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(_statusCode == HttpStatusCode.OK ? HttpStatusCode.NotFound : _statusCode)
                {
                    Content = new StringContent("{\"status\":404,\"message\":\"Not Found\"}", Encoding.UTF8, "application/json")
                });
            }
        }

        private sealed class InteractionHarness
        {
            public DiscordBotSlashCommands Module { get; init; } = null!;
            public BaseValorantProgram Program { get; init; } = null!;
            public RecordingNotifier Notifier { get; init; } = null!;
            public Mock<IInteractionContext> ContextMock { get; init; } = null!;
            public Mock<ISlashCommandInteraction> SlashInteractionMock { get; init; } = null!;
            public bool HasResponded { get; set; }
            public int DeferCount { get; set; }
            public int RespondCount { get; set; }
            public int FollowupCount { get; set; }
            public string? LastText { get; set; }
            public Embed? LastEmbed { get; set; }
            public MessageComponent? LastComponents { get; set; }
        }

        private static string LoadFixture(string fixtureName)
        {
            string path = File.Exists(Path.Combine("../../../MockJsonResponse", fixtureName))
                ? Path.Combine("../../../MockJsonResponse", fixtureName)
                : Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse", fixtureName);
            return File.ReadAllText(path);
        }

        private static string CreateAccountJson(string puuid, string name, string tag) =>
            $"{{\"status\":200,\"data\":{{\"puuid\":\"{puuid}\",\"region\":\"na\",\"account_level\":50,\"name\":\"{name}\",\"tag\":\"{tag}\"}}}}";

        private static (Matches Match, MatchStats Stats, string MatchId) CreateTestMatch(
            string puuid,
            DateTime matchTime,
            string customMatchId,
            int rrChange = 18,
            int newTier = 19)
        {
            string raw = LoadFixture("Matches_11_4_2023.json");
            var root = JObject.Parse(raw);
            var metadata = root["data"]![0]!["metadata"]!;
            metadata["matchid"] = customMatchId;
            metadata["game_start"] = new DateTimeOffset(matchTime).ToUnixTimeSeconds();
            metadata["game_start_patched"] = matchTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

            var matchJson = root["data"]![0]!.ToObject<MatchJson>()!;
            // Point the fixture player at the seeded puuid so SetupReport finds the row.
            foreach (var p in matchJson.Players.All_Players)
            {
                if (p.Puuid == matchJson.Players.All_Players[0].Puuid)
                {
                    p.Puuid = puuid;
                    break;
                }
            }

            var mmr = new MmrHistoryJson { Mmr_change_to_last_game = rrChange, Currenttier = newTier };
            var matches = MatchesExtension.CreateFromJson(matchJson)!;
            var stats = MatchStatsExtension.CreateFromJson(matchJson, mmr, puuid)!;
            return (matches, stats, customMatchId);
        }

        private static BaseValorantProgram CreateProgram(
            HttpMessageHandler? handler,
            RecordingNotifier notifier,
            TimeProvider? timeProvider,
            out IHenrikApi henrikApi)
        {
            var httpClient = new HttpClient(new LegacyWireHandler(handler ?? new StubHttpMessageHandler()))
            {
                BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/")
            };
            henrikApi = new HenrikApi(httpClient, NullLogger<BaseValorantProgram>.Instance);

            return new BaseValorantProgram(
                notifier,
                henrikApi,
                NullLogger<BaseValorantProgram>.Instance,
                timeProvider,
                outboxEnabled: false);
        }

        private static IUser MockUser(ulong id, string username)
        {
            var userMock = new Mock<IUser>();
            userMock.SetupGet(u => u.Id).Returns(id);
            userMock.SetupGet(u => u.Username).Returns(username);
            return userMock.Object;
        }

        private static IApplicationCommandInteractionDataOption MockOption(object? value)
        {
            var opt = new Mock<IApplicationCommandInteractionDataOption>();
            opt.SetupGet(o => o.Value).Returns(value);
            return opt.Object;
        }

        private static IApplication MockApplication(ulong? ownerId, ulong? teamOwnerId = null)
        {
            var appMock = new Mock<IApplication>();
            if (ownerId.HasValue)
            {
                appMock.SetupGet(a => a.Owner).Returns(MockUser(ownerId.Value, "BotOwner"));
            }

            if (teamOwnerId.HasValue)
            {
                var teamMock = new Mock<ITeam>();
                teamMock.SetupGet(t => t.OwnerUserId).Returns(teamOwnerId.Value);
                appMock.SetupGet(a => a.Team).Returns(teamMock.Object);
            }

            return appMock.Object;
        }

        private static InteractionHarness CreateHarness(
            ulong callerId = CallerDiscordId,
            string callerUsername = "CallerUser",
            ulong channelId = TestChannelId,
            IReadOnlyCollection<IApplicationCommandInteractionDataOption>? options = null,
            HttpMessageHandler? handler = null,
            TimeProvider? timeProvider = null,
            IApplication? application = null,
            BaseValorantProgram? program = null)
        {
            var notifier = new RecordingNotifier();
            var defaultProgram = CreateProgram(handler, notifier, timeProvider, out var henrikApi);
            if (program != null) defaultProgram.Dispose();
            program ??= defaultProgram;

            var services = new ServiceCollection();
            services.AddSingleton(program);
            services.AddSingleton<ILogger<BaseValorantProgram>>(NullLogger<BaseValorantProgram>.Instance);
            var serviceProvider = services.BuildServiceProvider();

            var linkService = new LinkCommandService(program, henrikApi, serviceProvider, NullLogger<LinkCommandService>.Instance);
            var mmrService = new MmrCommandService(program, NullLogger<MmrCommandService>.Instance);
            var socketClient = new DiscordSocketClient();
            var module = new DiscordBotSlashCommands(socketClient, serviceProvider, NullLogger<global::ValorantApp.ValorantApp>.Instance, linkService, mmrService, new StatsCommandService(program, timeProvider ?? TimeProvider.System), new Last10CommandService());

            var harness = new InteractionHarness
            {
                Module = module,
                Program = program,
                Notifier = notifier,
                ContextMock = new Mock<IInteractionContext>(),
                SlashInteractionMock = new Mock<ISlashCommandInteraction>(),
            };

            var channelMock = new Mock<IMessageChannel>();
            channelMock.SetupGet(c => c.Id).Returns(channelId);

            var clientMock = new Mock<IDiscordClient>();
            clientMock.Setup(c => c.GetApplicationInfoAsync(It.IsAny<RequestOptions>()))
                .ReturnsAsync(application ?? MockApplication(OwnerDiscordId));

            var dataMock = new Mock<IApplicationCommandInteractionData>();
            dataMock.SetupGet(d => d.Options).Returns(options ?? Array.Empty<IApplicationCommandInteractionDataOption>());
            harness.SlashInteractionMock.SetupGet(i => i.Data).Returns(dataMock.Object);

            void WireInteraction<T>(Mock<T> mock) where T : class, IDiscordInteraction
            {
                mock.SetupGet(i => i.HasResponded).Returns(() => harness.HasResponded);
                mock.Setup(i => i.DeferAsync(It.IsAny<bool>(), It.IsAny<RequestOptions>()))
                    .Callback(() =>
                    {
                        harness.DeferCount++;
                        harness.HasResponded = true;
                    })
                    .Returns(Task.CompletedTask);
                mock.Setup(i => i.RespondAsync(
                        It.IsAny<string?>(), It.IsAny<Embed[]?>(), It.IsAny<bool>(), It.IsAny<bool>(),
                        It.IsAny<AllowedMentions?>(), It.IsAny<MessageComponent?>(), It.IsAny<Embed?>(),
                        It.IsAny<RequestOptions?>(), It.IsAny<PollProperties?>(), It.IsAny<MessageFlags>()))
                    .Callback<string?, Embed[]?, bool, bool, AllowedMentions?, MessageComponent?, Embed?, RequestOptions?, PollProperties?, MessageFlags>(
                        (text, _, _, _, _, components, embed, _, _, _) =>
                        {
                            harness.RespondCount++;
                            harness.LastText = text;
                            harness.LastEmbed = embed;
                            harness.LastComponents = components;
                        })
                    .Returns(Task.CompletedTask);
                mock.Setup(i => i.FollowupAsync(
                        It.IsAny<string?>(), It.IsAny<Embed[]?>(), It.IsAny<bool>(), It.IsAny<bool>(),
                        It.IsAny<AllowedMentions?>(), It.IsAny<MessageComponent?>(), It.IsAny<Embed?>(),
                        It.IsAny<RequestOptions?>(), It.IsAny<PollProperties?>(), It.IsAny<MessageFlags>()))
                    .Callback<string?, Embed[]?, bool, bool, AllowedMentions?, MessageComponent?, Embed?, RequestOptions?, PollProperties?, MessageFlags>(
                        (text, _, _, _, _, components, embed, _, _, _) =>
                        {
                            harness.FollowupCount++;
                            harness.LastText = text;
                            harness.LastEmbed = embed;
                            harness.LastComponents = components;
                        })
                    .ReturnsAsync(new Mock<IUserMessage>().Object);
            }

            WireInteraction(harness.SlashInteractionMock);

            harness.ContextMock.SetupGet(c => c.User).Returns(MockUser(callerId, callerUsername));
            harness.ContextMock.SetupGet(c => c.Channel).Returns(channelMock.Object);
            harness.ContextMock.SetupGet(c => c.Client).Returns(clientMock.Object);
            harness.ContextMock.SetupGet(c => c.Interaction).Returns(harness.SlashInteractionMock.Object);

            ((IInteractionModuleBase)module).SetContext(harness.ContextMock.Object);
            return harness;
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

        private static async Task WithEnvAsync(string envValue, Func<Task> action)
        {
            string? previousEnv = Environment.GetEnvironmentVariable(AppConfig.EnvVar);
            bool previousIsProd = AppConfig.Current.IsProduction;
            try
            {
                Environment.SetEnvironmentVariable(AppConfig.EnvVar, envValue);
                AppConfig.Load(new AppOptions { TestMode = true });
                await action();
            }
            finally
            {
                Environment.SetEnvironmentVariable(AppConfig.EnvVar, previousIsProd ? "Production" : "Development");
                AppConfig.Load(new AppOptions { TestMode = true });
                Environment.SetEnvironmentVariable(AppConfig.EnvVar, previousEnv);
            }
        }

        #endregion

        [TestMethod]
        public async Task Today_DefersAndFollowsUp()
        {
            try
            {
                SeedUser(CallerPuuid, "CallerVal", "NA1", CallerDiscordId, TestChannelId);
                var h = CreateHarness();
                await h.Module.Today();
                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.AreEqual(0, h.RespondCount);
                Assert.IsNotNull(h.LastEmbed);
                StringAssert.Contains(h.LastEmbed.Description, "No competitive games");
            }
            finally { CleanupUser(CallerPuuid, CallerDiscordId); }
        }

        [TestMethod]
        public async Task PlayedWith_DefersAndPassesTarget()
        {
            try
            {
                SeedUser(CallerPuuid, "CallerVal", "NA1", CallerDiscordId, TestChannelId);
                var h = CreateHarness(callerId: CallerDiscordId, options: [MockOption(MockUser(CallerDiscordId + 100, "Unlinked target"))]);
                await h.Module.PlayedWith();
                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.AreEqual(0, h.RespondCount);
                StringAssert.Contains(h.LastEmbed!.Description, "Unlinked target");
            }
            finally { CleanupUser(CallerPuuid, CallerDiscordId); }
        }

        [TestMethod]
        public async Task Stack_PassesAllFiveOptionsToService()
        {
            string[] puuids = Enumerable.Range(0, 5).Select(i => $"stack-handler-{i}").ToArray();
            ulong[] ids = Enumerable.Range(0, 5).Select(i => CallerDiscordId + (ulong)i + 100).ToArray();
            try
            {
                for (int i = 0; i < 4; i++) SeedUser(puuids[i], $"Player{i}", "TAG", ids[i], TestChannelId);
                var options = ids.Select((id, i) => MockOption(MockUser(id, $"Discord{i}"))).ToArray();
                var h = CreateHarness(options: options);
                await h.Module.Stack();
                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                StringAssert.Contains(h.LastEmbed!.Description, "Discord4");
            }
            finally
            {
                for (int i = 0; i < 4; i++) CleanupUser(puuids[i], ids[i]);
            }
        }

        [DataTestMethod]
        [DataRow(2)]
        [DataRow(3)]
        public async Task Party_PassesAllOptionsToService(int count)
        {
            string[] puuids = Enumerable.Range(0, count - 1).Select(i => $"party-handler-{i}").ToArray();
            ulong[] ids = Enumerable.Range(0, count).Select(i => CallerDiscordId + (ulong)i + 300).ToArray();
            try
            {
                for (int i = 0; i < puuids.Length; i++) SeedUser(puuids[i], $"Player{i}", "TAG", ids[i], TestChannelId);
                var h = CreateHarness(options: ids.Select((id, i) => MockOption(MockUser(id, $"Discord{i}"))).ToArray());
                await h.Module.Party();
                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                StringAssert.Contains(h.LastEmbed!.Description, $"Discord{count - 1}");
            }
            finally
            {
                for (int i = 0; i < puuids.Length; i++) CleanupUser(puuids[i], ids[i]);
            }
        }

        [TestMethod]
        public async Task Duos_DefersAndFollowsUp()
        {
            var h = CreateHarness();
            await h.Module.Duos();
            Assert.AreEqual(1, h.DeferCount);
            Assert.AreEqual(1, h.FollowupCount);
            Assert.AreEqual(0, h.RespondCount);
            StringAssert.Contains(h.LastEmbed!.Description, "two tracked players");
        }

        [TestMethod]
        public async Task Stats_UsesActOptionAndFollowsUp()
        {
            const string matchId = "stats-handler-match";
            try
            {
                SeedUser(CallerPuuid, "CallerVal", "NA1", CallerDiscordId, TestChannelId);
                var (match, stats, _) = CreateTestMatch(CallerPuuid, new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc), matchId);
                MatchesExtension.InsertRow(match);
                MatchStatsExtension.InsertRow(stats);
                var h = CreateHarness(options: [MockOption(" e26a6 ")]);
                await h.Module.Stats();
                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.IsNotNull(h.LastEmbed);
                Assert.AreEqual("Competitive stats — E26A6", h.LastEmbed.Title);
                StringAssert.Contains(h.LastEmbed.Description, "Games: 1");
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                CleanupUser(CallerPuuid, CallerDiscordId);
            }
        }

        #region /mmr

        [TestMethod]
        public async Task Last10_DefersAndShowsCallerGames()
        {
            try
            {
                SeedUser(CallerPuuid, "CallerVal", "NA1", CallerDiscordId, TestChannelId);
                var h = CreateHarness(callerId: CallerDiscordId);
                await h.Module.Last10();
                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.AreEqual(0, h.RespondCount);
                Assert.IsNotNull(h.LastEmbed);
                Assert.AreEqual("Last 0 competitive games", h.LastEmbed.Title);
                StringAssert.Contains(h.LastEmbed.Description, "No competitive games");
                Assert.AreEqual(0, h.LastEmbed.Fields.Length);
            }
            finally
            {
                CleanupUser(CallerPuuid, CallerDiscordId);
            }
        }

        [TestMethod]
        public async Task Mmr_DefaultsToCaller_BuildsExpectedEmbedAndUsesFollowup()
        {
            var handler = new StubHttpMessageHandler(mmrJson: LoadFixture("MmrV2.json"));
            try
            {
                SeedUser(CallerPuuid, "CallerVal", "NA1", CallerDiscordId, TestChannelId);
                var h = CreateHarness(callerId: CallerDiscordId, callerUsername: "Caller", handler: handler);

                await h.Module.SlashGetMMROfDiscordUser();

                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.AreEqual(0, h.RespondCount);
                Assert.IsNotNull(h.LastEmbed);
                Assert.AreEqual(Color.DarkGreen, h.LastEmbed.Color);
                Assert.AreEqual("FakePlayer#NA1", h.LastEmbed.Author?.Name);
                Assert.AreEqual("Ascendant 2", h.LastEmbed.Title);
                Assert.AreEqual("Current RR: 50", h.LastEmbed.Description);
                Assert.AreEqual("RR Change to last game: 18", h.LastEmbed.Footer?.Text);
                Assert.AreEqual("https://media.valorant-api.com/competitivetiers/03621f52-342b-cf4e-4f86-9350a49c6d04/22/smallicon.png", h.LastEmbed.Thumbnail?.Url);
            }
            finally
            {
                CleanupUser(CallerPuuid, CallerDiscordId);
            }
        }

        [DataTestMethod]
        [DataRow("{\"tier\":18,\"patched_tier\":\"Diamond 3\",\"season\":\"e10a6\"}", true)]
        [DataRow("", false)]
        public async Task Mmr_PeakRankField_OnlyAppearsWhenAvailable(string peak, bool present)
        {
            string peakProperty = peak.Length == 0 ? "" : $",\"highest_rank\":{peak}";
            string json = $"{{\"status\":200,\"data\":{{\"name\":\"FakePlayer\",\"tag\":\"NA1\",\"current_data\":{{\"currenttier\":18,\"currenttierpatched\":\"Diamond 3\"}}{peakProperty}}}}}";
            try
            {
                SeedUser(CallerPuuid, "CallerVal", "NA1", CallerDiscordId, TestChannelId);
                var h = CreateHarness(callerId: CallerDiscordId, handler: new StubHttpMessageHandler(mmrJson: json));

                await h.Module.SlashGetMMROfDiscordUser();

                Assert.IsNotNull(h.LastEmbed);
                Assert.AreEqual(present ? 1 : 0, h.LastEmbed.Fields.Length);
                if (present)
                {
                    Assert.AreEqual("Peak rank", h.LastEmbed.Fields[0].Name);
                    Assert.AreEqual("Diamond 3 (Episode 25 Act 6)", h.LastEmbed.Fields[0].Value);
                }
            }
            finally
            {
                CleanupUser(CallerPuuid, CallerDiscordId);
            }
        }

        [TestMethod]
        public async Task Mmr_OptionUser_QueriesTargetInsteadOfCaller()
        {
            var handler = new StubHttpMessageHandler(mmrJson: LoadFixture("MmrV2.json"));
            try
            {
                SeedUser(CallerPuuid, "CallerVal", "NA1", CallerDiscordId, TestChannelId);
                SeedUser(TargetPuuid, "TargetVal", "NA1", TargetDiscordId, TestChannelId);
                var targetUser = MockUser(TargetDiscordId, "Target");
                var h = CreateHarness(
                    callerId: CallerDiscordId,
                    callerUsername: "Caller",
                    options: [MockOption(targetUser)],
                    handler: handler);

                await h.Module.SlashGetMMROfDiscordUser();

                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.IsNotNull(handler.LastRequestUrl);
                StringAssert.Contains(handler.LastRequestUrl, TargetPuuid);
                Assert.IsNotNull(h.LastEmbed);
                Assert.AreEqual(Color.DarkGreen, h.LastEmbed.Color);
            }
            finally
            {
                CleanupUser(CallerPuuid, CallerDiscordId);
                CleanupUser(TargetPuuid, TargetDiscordId);
            }
        }

        [TestMethod]
        public async Task Mmr_Unranked_SendsDarkRedEmbedViaFollowup()
        {
            string json = "{\"status\":200,\"data\":{\"current_data\":{\"currenttier\":null,\"ranking_in_tier\":null,\"mmr_change_to_last_game\":null,\"elo\":null}}}";
            try
            {
                SeedUser(CallerPuuid, "CallerVal", "NA1", CallerDiscordId, TestChannelId);
                var h = CreateHarness(callerId: CallerDiscordId, callerUsername: "Caller", handler: new StubHttpMessageHandler(mmrJson: json));

                await h.Module.SlashGetMMROfDiscordUser();

                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.AreEqual(0, h.RespondCount);
                Assert.IsNotNull(h.LastEmbed);
                Assert.AreEqual(Color.DarkRed, h.LastEmbed.Color);
                Assert.AreEqual("This account is unranked.", h.LastEmbed.Description);
            }
            finally
            {
                CleanupUser(CallerPuuid, CallerDiscordId);
            }
        }

        [TestMethod]
        public async Task Mmr_ErrorReply_SendsDarkRedEmbedViaFollowup()
        {
            var h = CreateHarness(callerId: CallerDiscordId, callerUsername: "UnlinkedCaller");

            await h.Module.SlashGetMMROfDiscordUser();

            Assert.AreEqual(1, h.DeferCount);
            Assert.AreEqual(1, h.FollowupCount);
            Assert.AreEqual(0, h.RespondCount);
            Assert.IsNotNull(h.LastEmbed);
            Assert.AreEqual(Color.DarkRed, h.LastEmbed.Color);
            Assert.AreEqual("Could not find Valorant User for Discord User UnlinkedCaller", h.LastEmbed.Description);
        }

        #endregion

        #region /addme, /addchannel, /deletechannel, /deleteuser

        [TestMethod]
        public async Task AddUser_PassesOptionsInOrderAndChannelIdToLinkService()
        {
            var handler = new StubHttpMessageHandler(accountJson: CreateAccountJson(CallerPuuid, "MyName", "1234"));
            try
            {
                var h = CreateHarness(
                    callerId: CallerDiscordId,
                    channelId: TestChannelId,
                    options: [MockOption("MyName"), MockOption("1234")],
                    handler: handler);

                await h.Module.AddUser();

                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.AreEqual(0, h.RespondCount);
                Assert.IsNotNull(handler.LastRequestUrl);
                StringAssert.Contains(handler.LastRequestUrl, "v2/account/MyName/1234");
                Assert.IsNotNull(h.LastEmbed);
                Assert.AreEqual(Color.DarkGreen, h.LastEmbed.Color);
                Assert.AreEqual("Valorant User MyName#1234 created!", h.LastEmbed.Description);

                var stored = ValorantUsersExtension.GetRowDiscordId(CallerDiscordId);
                Assert.IsNotNull(stored);
                Assert.AreEqual(CallerPuuid, stored.Val_puuid);
                CollectionAssert.Contains(ValorantChannelMappingsExtension.GetRowDiscordId(CallerPuuid).ToList(), TestChannelId);
            }
            finally
            {
                CleanupUser(CallerPuuid, CallerDiscordId);
            }
        }

        [TestMethod]
        public async Task AddUser_PassesNamedDaysOption()
        {
            var handler = new StubHttpMessageHandler(accountJson: CreateAccountJson(CallerPuuid, "MyName", "1234"));
            var days = new Mock<IApplicationCommandInteractionDataOption>();
            days.SetupGet(o => o.Name).Returns("days");
            days.SetupGet(o => o.Value).Returns(7L);
            try
            {
                var h = CreateHarness(callerId: CallerDiscordId, channelId: TestChannelId,
                    options: [MockOption("MyName"), MockOption("1234"), days.Object], handler: handler);
                await h.Module.AddUser();
                var row = ValorantUsersExtension.GetRow(CallerPuuid)!;
                Assert.IsNotNull(row.Expires_at);
                StringAssert.Contains(h.LastEmbed!.Description, $"<t:{new DateTimeOffset(row.Expires_at.Value).ToUnixTimeSeconds()}:f>");
            }
            finally { CleanupUser(CallerPuuid, CallerDiscordId); }
        }

        [TestMethod]
        public void AddUser_CatalogHasBoundedOptionalDays()
        {
            var option = SlashCommandCatalog.Build(false).Single(c => c.Name == "addme").Options.Single(o => o.Name == "days");
            Assert.AreEqual(ApplicationCommandOptionType.Integer, option.Type);
            Assert.AreEqual(false, option.IsRequired);
            Assert.AreEqual(1d, option.MinValue);
            Assert.AreEqual(30d, option.MaxValue);
        }

        [TestMethod]
        public async Task AddUser_MissingOption_ThrowsNullReferenceLikeSocketOptionCast()
        {
            var h = CreateHarness(options: [MockOption("OnlyUsername")]);

            await Assert.ThrowsExactlyAsync<NullReferenceException>(() => h.Module.AddUser());
            Assert.AreEqual(1, h.DeferCount);
        }

        [TestMethod]
        public async Task AddChannel_UsesCallerId()
        {
            try
            {
                SeedUser(CallerPuuid, "CallerVal", "NA1", CallerDiscordId, TestChannelId);
                SeedUser(TargetPuuid, "TargetVal", "NA1", TargetDiscordId, TestChannelId);
                var h = CreateHarness(callerId: CallerDiscordId, callerUsername: "Caller", channelId: SecondChannelId);

                await h.Module.AddChannel();

                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.AreEqual(0, h.RespondCount);
                Assert.IsNotNull(h.LastEmbed);
                Assert.AreEqual(Color.DarkGreen, h.LastEmbed.Color);
                Assert.AreEqual("Channel is added for Discord User Caller", h.LastEmbed.Description);
                CollectionAssert.Contains(ValorantChannelMappingsExtension.GetRowDiscordId(CallerPuuid).ToList(), SecondChannelId);
                CollectionAssert.DoesNotContain(ValorantChannelMappingsExtension.GetRowDiscordId(TargetPuuid).ToList(), SecondChannelId);
            }
            finally
            {
                CleanupUser(CallerPuuid, CallerDiscordId);
                CleanupUser(TargetPuuid, TargetDiscordId);
            }
        }

        [TestMethod]
        public async Task DeleteChannel_UsesCallerId()
        {
            try
            {
                SeedUser(CallerPuuid, "CallerVal", "NA1", CallerDiscordId, TestChannelId);
                SeedUser(TargetPuuid, "TargetVal", "NA1", TargetDiscordId, TestChannelId);
                var h = CreateHarness(callerId: CallerDiscordId, callerUsername: "Caller", channelId: TestChannelId);

                await h.Module.DeleteChannel();

                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.AreEqual(0, h.RespondCount);
                Assert.IsNotNull(h.LastEmbed);
                Assert.AreEqual(Color.DarkGreen, h.LastEmbed.Color);
                Assert.AreEqual("Discord User Caller is no longer associated to Shamebot.", h.LastEmbed.Description);
                Assert.IsNull(ValorantUsersExtension.GetRowDiscordId(CallerDiscordId));
                Assert.IsNotNull(ValorantUsersExtension.GetRowDiscordId(TargetDiscordId));
            }
            finally
            {
                CleanupUser(CallerPuuid, CallerDiscordId);
                CleanupUser(TargetPuuid, TargetDiscordId);
            }
        }

        [TestMethod]
        public async Task DeleteUser_MissingOption_ReturnsError()
        {
            var h = CreateHarness(options: Array.Empty<IApplicationCommandInteractionDataOption>());

            await h.Module.DeleteUser();

            Assert.AreEqual(1, h.DeferCount);
            Assert.AreEqual(1, h.FollowupCount);
            Assert.AreEqual(0, h.RespondCount);
            Assert.IsNotNull(h.LastEmbed);
            Assert.AreEqual(Color.DarkRed, h.LastEmbed.Color);
            Assert.AreEqual("Invalid Discord User", h.LastEmbed.Description);
        }

        [TestMethod]
        public async Task DeleteUser_UsesTargetIdNotCallerId()
        {
            try
            {
                SeedUser(CallerPuuid, "CallerVal", "NA1", CallerDiscordId, TestChannelId);
                SeedUser(TargetPuuid, "TargetVal", "NA1", TargetDiscordId, TestChannelId);
                var target = MockUser(TargetDiscordId, "Target");
                var h = CreateHarness(
                    callerId: CallerDiscordId,
                    callerUsername: "Caller",
                    channelId: TestChannelId,
                    options: [MockOption(target)]);

                await h.Module.DeleteUser();

                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.AreEqual(0, h.RespondCount);
                Assert.IsNotNull(h.LastEmbed);
                Assert.AreEqual(Color.DarkGreen, h.LastEmbed.Color);
                Assert.AreEqual("Discord User Target is no longer associated to Shamebot.", h.LastEmbed.Description);
                Assert.IsNotNull(ValorantUsersExtension.GetRowDiscordId(CallerDiscordId));
                Assert.IsNull(ValorantUsersExtension.GetRowDiscordId(TargetDiscordId));
            }
            finally
            {
                CleanupUser(CallerPuuid, CallerDiscordId);
                CleanupUser(TargetPuuid, TargetDiscordId);
            }
        }

        #endregion

        #region /devdeletematch

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task DevDeleteMatch_AfterBackfill_RepostsOnlyDeletedMatch(bool outboxEnabled)
        {
            const string matchId = "dev-backfill-repost";
            const string otherMatchId = "dev-backfill-other";
            var now = new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
            MatchJson MakeMatch(string id, string puuid)
            {
                var json = JObject.Parse(LoadFixture("Matches_11_4_2023.json"))["data"]![0]!;
                json["metadata"]!["matchid"] = id;
                json["metadata"]!["mode"] = "Competitive";
                json["metadata"]!["game_start"] = now.AddHours(-7).ToUnixTimeSeconds();
                json["metadata"]!["game_start_patched"] = "2026-11-23 05:00:00";
                json["players"]!["all_players"]![0]!["puuid"] = puuid;
                json["players"]!["all_players"]![0]!["currenttier"] = 15;
                return json.ToObject<MatchJson>()!;
            }

            var match = MakeMatch(matchId, CallerPuuid);
            var other = MakeMatch(otherMatchId, TargetPuuid);
            var api = new Mock<IHenrikApi>();
            api.Setup(x => x.Match(It.IsAny<string>(), CallerPuuid, Modes.Unknown, Maps.Unknown, 10, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HenrikResult<List<MatchJson>>(HenrikStatus.Ok, [match]));
            api.Setup(x => x.Match(It.IsAny<string>(), CallerPuuid, Modes.Unknown, Maps.Unknown, 1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HenrikResult<List<MatchJson>>(HenrikStatus.Ok, [match]));
            api.Setup(x => x.Match(It.IsAny<string>(), TargetPuuid, Modes.Unknown, Maps.Unknown, 1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HenrikResult<List<MatchJson>>(HenrikStatus.Ok, [other]));
            api.Setup(x => x.MmrHistory(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HenrikResult<List<MmrHistoryJson>>(HenrikStatus.Ok,
                    [new MmrHistoryJson { Match_id = matchId, Currenttier = 15, Mmr_change_to_last_game = 20 },
                     new MmrHistoryJson { Match_id = otherMatchId, Currenttier = 15, Mmr_change_to_last_game = 20 }]));
            long? previous = DailyReportStatusExtension.GetLastSuccess();
            await WithEnvAsync("Development", async () =>
            {
                try
                {
                    OutboxExtension.DeleteAllRows();
                    DailyReportStatusExtension.SetLastSuccess(now.ToUnixTimeSeconds());
                    ValorantUsersExtension.InsertRow(new ValorantUsers("Owner", "TEST", "na", CallerPuuid, OwnerDiscordId, last_polled_at: now.UtcDateTime.AddHours(-1)));
                    ValorantUsersExtension.InsertRow(new ValorantUsers("Second", "TEST", "na", TargetPuuid, TargetDiscordId, last_polled_at: now.UtcDateTime));
                    ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(CallerPuuid, TestChannelId));
                    ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(TargetPuuid, TestChannelId));
                    var notifier = new RecordingNotifier();
                    using var program = new BaseValorantProgram(notifier, api.Object, NullLogger<BaseValorantProgram>.Instance, new FixedTimeProvider(now), outboxEnabled);
                    var h = CreateHarness(callerId: OwnerDiscordId, application: MockApplication(OwnerDiscordId), program: program);
                    await program.RunPollTickAsync();
                    Assert.IsNotNull(MatchStatsExtension.GetRow(matchId, CallerPuuid));
                    Assert.AreEqual(0, notifier.Sent.Count);
                    Assert.AreEqual(0, OutboxExtension.GetAllRows().Count(x => x.Kind == Outbox.KindMatchRecap));
                    await h.Module.DevDeleteLastMatch();
                    Assert.IsNull(MatchStatsExtension.GetRow(matchId, CallerPuuid));
                    await program.RunPollTickAsync();
                    Assert.IsNotNull(MatchStatsExtension.GetRow(matchId, CallerPuuid));
                    Assert.IsNotNull(MatchStatsExtension.GetRow(otherMatchId, TargetPuuid));
                    api.Verify(x => x.Match(It.IsAny<string>(), TargetPuuid, Modes.Unknown, Maps.Unknown, 1, It.IsAny<CancellationToken>()), Times.Once);
                    if (outboxEnabled)
                    {
                        var recaps = OutboxExtension.GetAllRows().Where(x => x.Kind == Outbox.KindMatchRecap).ToList();
                        Assert.AreEqual(1, recaps.Count);
                        StringAssert.Contains(recaps[0].Dedupe_key, matchId);
                    }
                    else Assert.AreEqual(1, notifier.Sent.Count);
                }
                finally
                {
                    DevToolsExtension.DeleteMatchEverywhere(matchId);
                    DevToolsExtension.DeleteMatchEverywhere(otherMatchId);
                    CleanupUser(CallerPuuid, OwnerDiscordId);
                    CleanupUser(TargetPuuid, TargetDiscordId);
                    OutboxExtension.DeleteAllRows();
                    if (previous.HasValue) DailyReportStatusExtension.SetLastSuccess(previous.Value);
                    else
                    {
                        using var connection = new SqliteConnection(DbSettings.Sqlite);
                        connection.Open();
                        using var command = connection.CreateCommand();
                        command.CommandText = "DELETE FROM daily_report_status";
                        command.ExecuteNonQuery();
                    }
                }
            });
        }

        [TestMethod]
        public async Task DevDeleteMatch_RefusedInProduction()
        {
            await WithEnvAsync("Production", async () =>
            {
                var h = CreateHarness(callerId: OwnerDiscordId, application: MockApplication(OwnerDiscordId));

                await h.Module.DevDeleteLastMatch();

                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.AreEqual(0, h.RespondCount);
                Assert.IsNotNull(h.LastEmbed);
                Assert.AreEqual(Color.DarkRed, h.LastEmbed.Color);
                Assert.AreEqual("This command is only available on the dev bot.", h.LastEmbed.Description);
            });
        }

        [TestMethod]
        public async Task DevDeleteMatch_RefusedForNonOwner()
        {
            await WithEnvAsync("Development", async () =>
            {
                var h = CreateHarness(callerId: NonOwnerDiscordId, application: MockApplication(OwnerDiscordId, TeamOwnerDiscordId));

                await h.Module.DevDeleteLastMatch();

                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.AreEqual(0, h.RespondCount);
                Assert.IsNotNull(h.LastEmbed);
                Assert.AreEqual(Color.DarkRed, h.LastEmbed.Color);
                Assert.AreEqual("Only the bot owner can use this command.", h.LastEmbed.Description);
            });
        }

        [TestMethod]
        public async Task DevDeleteMatch_TeamOwnerAllowed_NotLinked()
        {
            await WithEnvAsync("Development", async () =>
            {
                var h = CreateHarness(callerId: TeamOwnerDiscordId, application: MockApplication(OwnerDiscordId, TeamOwnerDiscordId));

                await h.Module.DevDeleteLastMatch();

                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.IsNotNull(h.LastEmbed);
                Assert.AreEqual(Color.DarkRed, h.LastEmbed.Color);
                Assert.AreEqual("No Valorant account is linked to you. Use /addme first.", h.LastEmbed.Description);
            });
        }

        [TestMethod]
        public async Task DevDeleteMatch_OwnerWithNoMatch_ReturnsError()
        {
            await WithEnvAsync("Development", async () =>
            {
                try
                {
                    SeedUser(CallerPuuid, "OwnerVal", "NA1", OwnerDiscordId, TestChannelId);
                    var h = CreateHarness(callerId: OwnerDiscordId, application: MockApplication(OwnerDiscordId));

                    await h.Module.DevDeleteLastMatch();

                    Assert.AreEqual(1, h.DeferCount);
                    Assert.AreEqual(1, h.FollowupCount);
                    Assert.IsNotNull(h.LastEmbed);
                    Assert.AreEqual(Color.DarkRed, h.LastEmbed.Color);
                    Assert.AreEqual("No stored match found for your account.", h.LastEmbed.Description);
                }
                finally
                {
                    CleanupUser(CallerPuuid, OwnerDiscordId);
                }
            });
        }

        [TestMethod]
        public async Task DevDeleteMatch_Success_DeletesLatestMatch()
        {
            const string matchId = "dev-delete-match-001";
            await WithEnvAsync("Development", async () =>
            {
                try
                {
                    SeedUser(CallerPuuid, "OwnerVal", "NA1", OwnerDiscordId, TestChannelId);
                    var (match, stats, _) = CreateTestMatch(CallerPuuid, new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc), matchId);
                    MatchesExtension.InsertRow(match);
                    MatchStatsExtension.InsertRow(stats);

                    var h = CreateHarness(callerId: OwnerDiscordId, application: MockApplication(OwnerDiscordId));

                    await h.Module.DevDeleteLastMatch();

                    Assert.AreEqual(1, h.DeferCount);
                    Assert.AreEqual(1, h.FollowupCount);
                    Assert.AreEqual(0, h.RespondCount);
                    Assert.IsNotNull(h.LastEmbed);
                    Assert.AreEqual(Color.DarkGreen, h.LastEmbed.Color);
                    StringAssert.Contains(h.LastEmbed.Description, matchId);
                    Assert.IsNull(DevToolsExtension.GetLatestMatchIdForUser(CallerPuuid));
                }
                finally
                {
                    DevToolsExtension.DeleteMatchEverywhere(matchId);
                    CleanupUser(CallerPuuid, OwnerDiscordId);
                }
            });
        }

        #endregion

        [TestMethod]
        public async Task Headshot_UsesDaysAndDeferredFollowup()
        {
            try
            {
                SeedUser(CallerPuuid, "CallerVal", "NA1", CallerDiscordId);
                var h = CreateHarness();
                await h.Module.SlashHeadshot(7);
                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.AreEqual(0, h.RespondCount);
                StringAssert.Contains(h.LastEmbed!.Description, "7 day");
            }
            finally { CleanupUser(CallerPuuid, CallerDiscordId); }
        }

        [TestMethod]
        public void Headshot_DefaultsToThirtyDays()
        {
            var parameter = typeof(DiscordBotSlashCommands).GetMethod(nameof(DiscordBotSlashCommands.SlashHeadshot))!.GetParameters()[0];
            Assert.AreEqual(30, parameter.DefaultValue);
        }

        #region /devdailyreport

        [TestMethod]
        public async Task DevDailyReport_RefusedInProduction()
        {
            await WithEnvAsync("Production", async () =>
            {
                var h = CreateHarness(callerId: OwnerDiscordId, application: MockApplication(OwnerDiscordId));

                await h.Module.DevDailyReport();

                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.IsNotNull(h.LastEmbed);
                Assert.AreEqual(Color.DarkRed, h.LastEmbed.Color);
                Assert.AreEqual("This command is only available on the dev bot.", h.LastEmbed.Description);
            });
        }

        [TestMethod]
        public async Task DevDailyReport_RefusedForNonOwner()
        {
            await WithEnvAsync("Development", async () =>
            {
                var h = CreateHarness(callerId: NonOwnerDiscordId, application: MockApplication(OwnerDiscordId, TeamOwnerDiscordId));

                await h.Module.DevDailyReport();

                Assert.AreEqual(1, h.DeferCount);
                Assert.AreEqual(1, h.FollowupCount);
                Assert.IsNotNull(h.LastEmbed);
                Assert.AreEqual(Color.DarkRed, h.LastEmbed.Color);
                Assert.AreEqual("Only the bot owner can use this command.", h.LastEmbed.Description);
            });
        }

        [TestMethod]
        public async Task DevDailyReport_TeamOwnerAllowed_ZeroPlayersMessagesForActFalseAndTrue()
        {
            await WithEnvAsync("Development", async () =>
            {
                var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
                var hDaily = CreateHarness(callerId: TeamOwnerDiscordId, application: MockApplication(OwnerDiscordId, TeamOwnerDiscordId), timeProvider: clock);
                await hDaily.Module.DevDailyReport(days: 1, act: false);

                Assert.AreEqual(1, hDaily.DeferCount);
                Assert.AreEqual(1, hDaily.FollowupCount);
                Assert.AreEqual(Color.DarkGreen, hDaily.LastEmbed?.Color);
                Assert.AreEqual("No stored matches in that window, so nothing to report. Try a larger days value.", hDaily.LastEmbed?.Description);

                var hAct = CreateHarness(callerId: TeamOwnerDiscordId, application: MockApplication(OwnerDiscordId, TeamOwnerDiscordId), timeProvider: clock);
                await hAct.Module.DevDailyReport(days: 1, act: true);

                Assert.AreEqual(1, hAct.DeferCount);
                Assert.AreEqual(1, hAct.FollowupCount);
                Assert.AreEqual(Color.DarkGreen, hAct.LastEmbed?.Color);
                Assert.AreEqual("No stored matches in the current act (or no act covers today), so nothing to report.", hAct.LastEmbed?.Description);
            });
        }

        [TestMethod]
        public async Task DevDailyReport_ClampsDaysToOneAndThreeSixtyFive()
        {
            var now = new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
            const string recentMatchId = "dev-daily-recent-001";
            const string oldMatchId = "dev-daily-old-001";

            await WithEnvAsync("Development", async () =>
            {
                try
                {
                    SeedUser(CallerPuuid, "OwnerVal", "NA1", OwnerDiscordId, TestChannelId);
                    var (recentMatch, recentStats, _) = CreateTestMatch(CallerPuuid, now.UtcDateTime.AddHours(-12), recentMatchId);
                    MatchesExtension.InsertRow(recentMatch);
                    MatchStatsExtension.InsertRow(recentStats);

                    var clock = new FixedTimeProvider(now);
                    var hLow = CreateHarness(callerId: OwnerDiscordId, application: MockApplication(OwnerDiscordId), timeProvider: clock);
                    await hLow.Module.DevDailyReport(days: 0, act: false);

                    Assert.AreEqual("Report for 1 player(s) sent, or queued if the outbox is on.", hLow.LastEmbed?.Description);

                    // Replace with a match 400 days old: days=9999 clamped to 365 must exclude it.
                    DevToolsExtension.DeleteMatchEverywhere(recentMatchId);
                    var (oldMatch, oldStats, _) = CreateTestMatch(CallerPuuid, now.UtcDateTime.AddDays(-400), oldMatchId);
                    MatchesExtension.InsertRow(oldMatch);
                    MatchStatsExtension.InsertRow(oldStats);

                    var hHigh = CreateHarness(callerId: OwnerDiscordId, application: MockApplication(OwnerDiscordId), timeProvider: clock);
                    await hHigh.Module.DevDailyReport(days: 9999, act: false);

                    Assert.AreEqual("No stored matches in that window, so nothing to report. Try a larger days value.", hHigh.LastEmbed?.Description);
                }
                finally
                {
                    DevToolsExtension.DeleteMatchEverywhere(recentMatchId);
                    DevToolsExtension.DeleteMatchEverywhere(oldMatchId);
                    CleanupUser(CallerPuuid, OwnerDiscordId);
                }
            });
        }

        #endregion

        #region Framework compatibility

        [TestMethod]
        public async Task InteractionService_LoadsModuleWithExpectedCommandNames()
        {
            var socketClient = new DiscordSocketClient();
            var interactionService = new InteractionService(socketClient);

            var notifier = new RecordingNotifier();
            var program = CreateProgram(null, notifier, null, out var henrikApi);
            var services = new ServiceCollection();
            services.AddSingleton(socketClient);
            services.AddSingleton(program);
            services.AddSingleton<ILogger<global::ValorantApp.ValorantApp>>(NullLogger<global::ValorantApp.ValorantApp>.Instance);
            services.AddSingleton<ILogger<BaseValorantProgram>>(NullLogger<BaseValorantProgram>.Instance);
            services.AddSingleton(new LinkCommandService(program, henrikApi, services.BuildServiceProvider(), NullLogger<LinkCommandService>.Instance));
            services.AddSingleton(new MmrCommandService(program, NullLogger<MmrCommandService>.Instance));
            services.AddSingleton<Last10CommandService>();
            services.AddSingleton(new StatsCommandService(program, TimeProvider.System));
            var serviceProvider = services.BuildServiceProvider();

            var moduleInfo = await interactionService.AddModuleAsync<DiscordBotSlashCommands>(serviceProvider);

            var slashNames = moduleInfo.SlashCommands.Select(c => c.Name).OrderBy(n => n).ToList();
            CollectionAssert.AreEqual(
                new[] { "addchannel", "addme", "deletechannel", "deleteuser", "devdailyreport", "devdeletematch", "duos", "headshot", "help", "last10", "mmr", "party", "playedwith", "rrgraph", "stack", "stats", "today" },
                slashNames);

            CollectionAssert.AreEqual(slashNames, SlashCommandCatalog.Build(false).Select(c => c.Name).OrderBy(n => n).ToList());

            var componentIds = moduleInfo.ComponentCommands.Select(c => c.Name).OrderBy(n => n).ToList();
            Assert.AreEqual(0, componentIds.Count);
        }

        [TestMethod]
        public void SlashCommandCatalog_FiltersDevelopmentCommandsAndPreservesPermissions()
        {
            var production = SlashCommandCatalog.Build(true);
            var development = SlashCommandCatalog.Build(false);
            Assert.IsFalse(production.Any(c => c.Name.StartsWith("dev", StringComparison.Ordinal)));
            Assert.IsTrue(development.Any(c => c.Name == "devdeletematch"));
            Assert.IsTrue(development.Any(c => c.Name == "devdailyreport"));
            Assert.AreEqual(GuildPermission.KickMembers, development.Single(c => c.Name == "deleteuser").DefaultMemberPermissions);
            Assert.AreEqual(GuildPermission.KickMembers, production.Single(c => c.Name == "deleteuser").DefaultMemberPermissions);
        }

        [DataTestMethod]
        [DataRow("Production")]
        [DataRow("Development")]
        public async Task Help_ListsCatalogCommandsWithinEmbedLimit(string environment)
        {
            await WithEnvAsync(environment, async () =>
            {
                var h = CreateHarness();
                await h.Module.Help();

                Assert.AreEqual(0, h.DeferCount);
                Assert.AreEqual(1, h.RespondCount);
                Assert.AreEqual(0, h.FollowupCount);
                Assert.IsNotNull(h.LastEmbed);
                string description = h.LastEmbed.Description;
                Assert.IsNotNull(description);
                Assert.IsTrue(description.Length <= 4096);
                var lines = description.Split('\n');
                var commands = SlashCommandCatalog.Build(AppConfig.Current.IsProduction)
                    .Where(c => c.Name is not "deleteuser").ToList();
                Assert.IsFalse(description.Contains("/heatmap") || description.Contains("/deleteuser"));
                Assert.AreEqual(commands.Count, lines.Length);
                foreach (var command in commands)
                {
                    Assert.IsTrue(lines.Any(line => line.Contains($"/{command.Name}") && line.Contains(command.Description)));
                }
            });
        }

        [TestMethod]
        public async Task DiscordSocketClient_AsIDiscordClient_GetApplicationInfoAsync_IsNotNotSupportedStub()
        {
            using var socketClient = new DiscordSocketClient();
            IDiscordClient client = socketClient;

            try
            {
                await client.GetApplicationInfoAsync();
            }
            catch (NotSupportedException ex)
            {
                Assert.Fail($"IDiscordClient.GetApplicationInfoAsync hit a NotSupportedException stub: {ex.Message}");
            }
            catch (Exception)
            {
                // Expected offline when not logged in (e.g., InvalidOperationException / HttpException).
            }
        }

        #endregion
    }
}
