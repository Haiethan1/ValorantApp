using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System;
using System.Collections.Generic;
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
    /// <summary>
    /// Component tests for MmrCommandService (/mmr command logic).
    /// Note: These tests share static DB state (SQLite connection), so MSTest must run them sequentially.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class MmrCommandServiceTests
    {
        private const string TestPuuid = "11111111-2222-3333-4444-555555555555";
        private const ulong TestDiscordId = 123456789012345678UL;
        private const ulong TestChannelId = 987654321098765432UL;

        #region Helpers

        private static string LoadMmrFixture(string fixtureName = "MmrV2.json")
        {
            string path = File.Exists(Path.Combine("../../../MockJsonResponse", fixtureName))
                ? Path.Combine("../../../MockJsonResponse", fixtureName)
                : Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse", fixtureName);
            return File.ReadAllText(path);
        }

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
            private readonly string? _responseJson;
            private readonly HttpStatusCode _statusCode;
            public Exception? Error { get; set; }

            public StubHttpMessageHandler(string? responseJson = null, HttpStatusCode statusCode = HttpStatusCode.OK)
            {
                _responseJson = responseJson;
                _statusCode = statusCode;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
            {
                if (Error != null) throw Error;
                string url = req.RequestUri?.ToString() ?? string.Empty;
                if (_statusCode == HttpStatusCode.OK && _responseJson != null && url.Contains("v3/by-puuid/mmr/", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(_responseJson, System.Text.Encoding.UTF8, "application/json")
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

        private static (MmrCommandService Service, BaseValorantProgram Program) CreateService(HttpMessageHandler? handler = null, ILogger<MmrCommandService>? logger = null, TimeProvider? timeProvider = null)
        {
            var httpClient = new HttpClient(new LegacyWireHandler(handler ?? new StubHttpMessageHandler()))
            {
                BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/")
            };
            var henrikApi = new ValorantApp.HenrikApi(httpClient, NullLogger<BaseValorantProgram>.Instance);

            var program = new BaseValorantProgram(new RecordingNotifier(), henrikApi, NullLogger<BaseValorantProgram>.Instance, timeProvider);
            var service = new MmrCommandService(program, logger ?? NullLogger<MmrCommandService>.Instance);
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

        private static void SeedTodayMatch(string id, DateTime time, bool? won, string? team = null,
            byte? blue = null, byte? red = null, bool? blueWin = null, int rr = 18,
            byte newTier = 19, string mode = "Competitive")
        {
            MatchesExtension.InsertRow(new Matches(id, "Bind", mode, mode.ToLowerInvariant(), 1800, 0, time,
                20, blue ?? 0, red ?? 0, 0, 0, blueWin ?? false, ""));
            MatchStatsExtension.InsertRow(new MatchStats(id, TestPuuid, "Bind", mode, 20, "Jett", rr,
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                1, time, false, 18, team ?? "", newTier, won));
        }

        [DataTestMethod]
        [DataRow(10)]
        [DataRow(12)]
        public void GetToday_UsesMostRecentBoundary(int hour)
        {
            DateTime now = new(2026, 11, 23, hour, 30, 0, DateTimeKind.Utc);
            DateTime boundary = now.Date.AddHours(11).AddDays(hour < 11 ? -1 : 0);
            try
            {
                SeedUser(TestPuuid, "FakePlayer", "NA1", TestDiscordId, TestChannelId);
                SeedTodayMatch("today-before", boundary, true);
                SeedTodayMatch("today-after", boundary.AddSeconds(1), true);
                SeedTodayMatch("today-future", now.AddSeconds(1), true);
                SeedTodayMatch("today-other-mode", boundary.AddSeconds(2), true, mode: "Unrated");
                var (service, _) = CreateService(timeProvider: new FixedTimeProvider(new DateTimeOffset(now)));
                var result = service.GetToday(TestDiscordId, "FakePlayer", TestChannelId);
                Assert.IsTrue(result.Success);
                StringAssert.Contains(result.Data!.Value.Description, "Games played: 1");
                StringAssert.Contains(result.Data.Value.Description, "Time played: 30 minutes");
                StringAssert.Contains(result.Data.Value.Description, "+18 RR");
                StringAssert.Contains(result.Data.Value.Description, "100% (1-0)");
                StringAssert.Contains(result.Data.Value.Description, "since 11:00 UTC");
            }
            finally
            {
                foreach (string id in new[] { "today-before", "today-after", "today-future", "today-other-mode" }) DevToolsExtension.DeleteMatchEverywhere(id);
                CleanupUser(TestPuuid, TestDiscordId);
            }
        }

        [TestMethod]
        public void GetToday_ResultsAndPendingRr()
        {
            DateTime now = new(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);
            try
            {
                SeedUser(TestPuuid, "FakePlayer", "NA1", TestDiscordId, TestChannelId);
                SeedTodayMatch("today-win", now, true, rr: 18);
                SeedTodayMatch("today-loss", now, false, rr: 0);
                SeedTodayMatch("today-unknown", now, null, rr: 99, newTier: 0);
                var (service, _) = CreateService(timeProvider: new FixedTimeProvider(new DateTimeOffset(now)));
                var result = service.GetToday(TestDiscordId, "FakePlayer", TestChannelId);
                StringAssert.Contains(result.Data!.Value.Description, "Games played: 3");
                StringAssert.Contains(result.Data.Value.Description, "+18 RR (1 unknown)");
                StringAssert.Contains(result.Data.Value.Description, "50% (1-1)");
            }
            finally
            {
                foreach (string id in new[] { "today-win", "today-loss", "today-unknown" }) DevToolsExtension.DeleteMatchEverywhere(id);
                CleanupUser(TestPuuid, TestDiscordId);
            }
        }

        [TestMethod]
        public void GetToday_UndecidedAndLegacyResults()
        {
            DateTime now = new(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);
            try
            {
                SeedUser(TestPuuid, "FakePlayer", "NA1", TestDiscordId, TestChannelId);
                SeedTodayMatch("today-undecided", now, null, rr: 99, newTier: 0);
                var (service, _) = CreateService(timeProvider: new FixedTimeProvider(new DateTimeOffset(now)));
                var result = service.GetToday(TestDiscordId, "FakePlayer", TestChannelId);
                StringAssert.Contains(result.Data!.Value.Description, "RR unknown");
                StringAssert.Contains(result.Data.Value.Description, "n/a (0-0)");
                SeedTodayMatch("today-legacy", now, null, "Blue", 13, 8, true);
                result = service.GetToday(TestDiscordId, "FakePlayer", TestChannelId);
                StringAssert.Contains(result.Data!.Value.Description, "100% (1-0)");
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere("today-undecided");
                DevToolsExtension.DeleteMatchEverywhere("today-legacy");
                CleanupUser(TestPuuid, TestDiscordId);
            }
        }

        [TestMethod]
        public void GetToday_WrongChannel_ReturnsError()
        {
            try
            {
                SeedUser(TestPuuid, "FakePlayer", "NA1", TestDiscordId, TestChannelId);
                var (service, _) = CreateService();
                var result = service.GetToday(TestDiscordId, "FakePlayer", 8888888888UL);
                Assert.IsFalse(result.Success);
                Assert.AreEqual("Valorant user must be connected to this channel to use this command.", result.ErrorMessage);
            }
            finally { CleanupUser(TestPuuid, TestDiscordId); }
        }

        [TestMethod]
        public void GetToday_NoGamesAndUnlinked()
        {
            try
            {
                SeedUser(TestPuuid, "FakePlayer", "NA1", TestDiscordId, TestChannelId);
                var (service, _) = CreateService();
                var result = service.GetToday(TestDiscordId, "FakePlayer", TestChannelId);
                Assert.IsTrue(result.Success);
                StringAssert.Contains(result.Data!.Value.Description, "No competitive games");
                result = service.GetToday(9999999999UL, "UnlinkedUser", TestChannelId);
                Assert.IsFalse(result.Success);
                Assert.AreEqual("Could not find Valorant User for Discord User UnlinkedUser", result.ErrorMessage);
            }
            finally { CleanupUser(TestPuuid, TestDiscordId); }
        }

        #region Tests

        [TestMethod]
        public async Task GetMmr_UserNotLinked_ReturnsError()
        {
            var (service, _) = CreateService();

            var result = await service.GetMmr(9999999999UL, "UnlinkedUser", TestChannelId);

            Assert.IsFalse(result.Success);
            Assert.AreEqual("Could not find Valorant User for Discord User UnlinkedUser", result.ErrorMessage);
            Assert.IsNull(result.Data);
        }

        [TestMethod]
        public async Task GetMmr_UserNotInChannel_ReturnsError()
        {
            const ulong wrongChannelId = 8888888888UL;
            try
            {
                SeedUser(TestPuuid, "FakePlayer", "NA1", TestDiscordId, TestChannelId);
                var (service, _) = CreateService();

                var result = await service.GetMmr(TestDiscordId, "FakePlayer", wrongChannelId);

                Assert.IsFalse(result.Success);
                Assert.AreEqual("Valorant user must be connected to this channel to use this command.", result.ErrorMessage);
                Assert.IsNull(result.Data);
            }
            finally
            {
                CleanupUser(TestPuuid, TestDiscordId);
            }
        }

        [TestMethod]
        [DataRow(HttpStatusCode.NotFound, "MMR not found.")]
        [DataRow(HttpStatusCode.TooManyRequests, "API rate limited. Please try again in a minute.")]
        [DataRow(HttpStatusCode.InternalServerError, "API failed to respond.")]
        public async Task GetMmr_ApiFailure_ReportsStatus(HttpStatusCode status, string message)
        {
            try
            {
                SeedUser(TestPuuid, "FakePlayer", "NA1", TestDiscordId, TestChannelId);
                var (service, _) = CreateService(new StubHttpMessageHandler(statusCode: status));
                var result = await service.GetMmr(TestDiscordId, "FakePlayer", TestChannelId);
                Assert.IsFalse(result.Success);
                Assert.AreEqual(message, result.ErrorMessage);
            }
            finally
            {
                CleanupUser(TestPuuid, TestDiscordId);
            }
        }

        [TestMethod]
        public async Task GetMmr_Timeout_ReportsTimeout()
        {
            try
            {
                SeedUser(TestPuuid, "FakePlayer", "NA1", TestDiscordId, TestChannelId);
                var (service, _) = CreateService(new TimeoutHandler());
                var result = await service.GetMmr(TestDiscordId, "FakePlayer", TestChannelId);
                Assert.IsFalse(result.Success);
                Assert.AreEqual("API request timed out. Please try again.", result.ErrorMessage);
            }
            finally
            {
                CleanupUser(TestPuuid, TestDiscordId);
            }
        }

        [TestMethod]
        public async Task GetMmr_ApiReturnsNull_ReturnsError()
        {
            var handler = new StubHttpMessageHandler(statusCode: HttpStatusCode.InternalServerError);
            try
            {
                SeedUser(TestPuuid, "FakePlayer", "NA1", TestDiscordId, TestChannelId);
                var (service, _) = CreateService(handler);

                var result = await service.GetMmr(TestDiscordId, "FakePlayer", TestChannelId);

                Assert.IsFalse(result.Success);
                Assert.AreEqual("API failed to respond.", result.ErrorMessage);
                Assert.IsNull(result.Data);
            }
            finally
            {
                CleanupUser(TestPuuid, TestDiscordId);
            }
        }

        [TestMethod]
        public async Task GetMmr_HttpException_DoesNotLogDetails()
        {
            const string detail = "recognizable MMR HTTP failure";
            var handler = new StubHttpMessageHandler { Error = new HttpRequestException(detail) };
            var logger = new CapturingLogger<MmrCommandService>();
            try
            {
                SeedUser(TestPuuid, "FakePlayer", "NA1", TestDiscordId, TestChannelId);
                var (service, _) = CreateService(handler, logger);

                var result = await service.GetMmr(TestDiscordId, "FakePlayer", TestChannelId);

                Assert.IsFalse(result.Success);
                Assert.AreEqual("API connection failed. Please try again.", result.ErrorMessage);
                Assert.IsTrue(logger.Entries.Count > 0);
                Assert.IsTrue(logger.Entries.All(entry => !entry.Message.Contains(detail) &&
                    !(entry.Exception?.ToString().Contains(detail) ?? false)));
            }
            finally
            {
                CleanupUser(TestPuuid, TestDiscordId);
            }
        }

        [TestMethod]
        public async Task GetMmr_HappyPath_ReturnsExpectedEmbedData()
        {
            string fixtureJson = LoadMmrFixture("MmrV2.json");
            var handler = new StubHttpMessageHandler(fixtureJson);
            try
            {
                SeedUser(TestPuuid, "FakePlayer", "NA1", TestDiscordId, TestChannelId);
                var (service, _) = CreateService(handler);

                var result = await service.GetMmr(TestDiscordId, "FakePlayer", TestChannelId);

                Assert.IsTrue(result.Success);
                Assert.IsNull(result.ErrorMessage);
                Assert.IsNotNull(result.Data);

                var data = result.Data.Value;
                Assert.AreEqual("https://media.valorant-api.com/competitivetiers/03621f52-342b-cf4e-4f86-9350a49c6d04/22/smallicon.png", data.ThumbnailUrl);
                Assert.AreEqual("FakePlayer#NA1", data.AuthorName);
                Assert.AreEqual("Ascendant 2", data.Title);
                Assert.AreEqual("Current RR: 50", data.Description);
                Assert.AreEqual("RR Change to last game: 18", data.FooterText);
            }
            finally
            {
                CleanupUser(TestPuuid, TestDiscordId);
            }
        }

        [DataTestMethod]
        [DataRow("{\"tier\":18,\"patched_tier\":\"Diamond 3\",\"season\":\"e9a3\"}", "Diamond 3 (Episode 9 Act 3)")]
        [DataRow("{\"tier\":18,\"patched_tier\":\"Diamond 3\",\"season\":\"e10a6\"}", "Diamond 3 (Episode 25 Act 6)")]
        [DataRow("{\"tier\":18,\"patched_tier\":\"Diamond 3\",\"season\":\"e11a6\"}", "Diamond 3 (Episode 26 Act 6)")]
        [DataRow("", null)]
        [DataRow("{}", null)]
        [DataRow("{\"tier\":0,\"patched_tier\":\"Diamond 3\"}", null)]
        [DataRow("{\"tier\":null,\"patched_tier\":\"Diamond 3\"}", null)]
        [DataRow("{\"tier\":18,\"patched_tier\":\"  \"}", null)]
        [DataRow("{\"tier\":18,\"patched_tier\":\"Diamond 3\"}", "Diamond 3")]
        [DataRow("{\"tier\":18,\"patched_tier\":\"Diamond 3\",\"season\":\"\"}", "Diamond 3")]
        [DataRow("{\"tier\":18,\"patched_tier\":\"Diamond 3\",\"season\":\"unknown\"}", "Diamond 3 (UNKNOWN)")]
        public async Task GetMmr_PeakRank_FormatsAvailableData(string peak, string? expected)
        {
            string peakProperty = peak.Length == 0 ? "" : $",\"highest_rank\":{peak}";
            string json = $"{{\"status\":200,\"data\":{{\"current_data\":{{\"currenttier\":18}}{peakProperty}}}}}";
            try
            {
                SeedUser(TestPuuid, "FakePlayer", "NA1", TestDiscordId, TestChannelId);
                var (service, _) = CreateService(new StubHttpMessageHandler(json));

                var result = await service.GetMmr(TestDiscordId, "FakePlayer", TestChannelId);

                Assert.IsTrue(result.Success);
                Assert.AreEqual(expected, result.Data!.Value.PeakRank);
            }
            finally
            {
                CleanupUser(TestPuuid, TestDiscordId);
            }
        }

        [TestMethod]
        public async Task GetMmr_NullRankScalars_ReturnsUnranked()
        {
            string json = "{\"status\":200,\"data\":{\"current_data\":{\"currenttier\":null,\"currenttierpatched\":null,\"images\":null,\"ranking_in_tier\":null,\"mmr_change_to_last_game\":null,\"elo\":null,\"games_needed_for_rating\":null,\"old\":null},\"highest_rank\":{\"old\":null,\"tier\":null,\"patched_tier\":null,\"season\":null,\"converted\":null}}}";
            try
            {
                SeedUser(TestPuuid, "FakePlayer", "NA1", TestDiscordId, TestChannelId);
                var (service, _) = CreateService(new StubHttpMessageHandler(json));

                var result = await service.GetMmr(TestDiscordId, "FakePlayer", TestChannelId);

                Assert.IsFalse(result.Success);
                Assert.AreEqual("This account is unranked.", result.ErrorMessage);
                Assert.IsNull(result.Data);
            }
            finally
            {
                CleanupUser(TestPuuid, TestDiscordId);
            }
        }

        [TestMethod]
        [DataRow(0, false)]
        [DataRow(2, false)]
        [DataRow(3, true)]
        public async Task GetMmr_RankTier_UsesRankedBoundary(int tier, bool ranked)
        {
            string json = $"{{\"status\":200,\"data\":{{\"current_data\":{{\"currenttier\":{tier},\"ranking_in_tier\":0,\"mmr_change_to_last_game\":0,\"elo\":0}}}}}}";
            try
            {
                SeedUser(TestPuuid, "FakePlayer", "NA1", TestDiscordId, TestChannelId);
                var (service, _) = CreateService(new StubHttpMessageHandler(json));

                var result = await service.GetMmr(TestDiscordId, "FakePlayer", TestChannelId);

                Assert.AreEqual(ranked, result.Success);
                Assert.AreEqual(ranked ? null : "This account is unranked.", result.ErrorMessage);
                if (ranked) Assert.IsNotNull(result.Data);
                else Assert.IsNull(result.Data);
            }
            finally
            {
                CleanupUser(TestPuuid, TestDiscordId);
            }
        }

        [TestMethod]
        public async Task GetMmr_NullMissingNestedFields_DoesNotThrow()
        {
            string jsonWithNulls = "{\"status\":200,\"data\":{\"name\":\"FakePlayer\",\"tag\":\"NA1\",\"current_data\":{\"currenttier\":22,\"ranking_in_tier\":0,\"mmr_change_to_last_game\":0,\"images\":null,\"currenttierpatched\":null}}}";
            var handler = new StubHttpMessageHandler(jsonWithNulls);
            try
            {
                SeedUser(TestPuuid, "FakePlayer", "NA1", TestDiscordId, TestChannelId);
                var (service, _) = CreateService(handler);

                var result = await service.GetMmr(TestDiscordId, "FakePlayer", TestChannelId);

                Assert.IsTrue(result.Success);
                Assert.IsNull(result.ErrorMessage);
                Assert.IsNotNull(result.Data);

                var data = result.Data.Value;
                Assert.AreEqual(string.Empty, data.ThumbnailUrl);
                Assert.AreEqual("FakePlayer#NA1", data.AuthorName);
                Assert.AreEqual(string.Empty, data.Title);
                Assert.AreEqual("Current RR: 0", data.Description);
                Assert.AreEqual("RR Change to last game: 0", data.FooterText);
            }
            finally
            {
                CleanupUser(TestPuuid, TestDiscordId);
            }
        }

        [TestMethod]
        public async Task GetMmr_NullCurrentData_DoesNotThrow()
        {
            string jsonWithNullCurrentData = "{\"status\":200,\"data\":{\"name\":null,\"tag\":null,\"current_data\":null}}";
            var handler = new StubHttpMessageHandler(jsonWithNullCurrentData);
            try
            {
                SeedUser(TestPuuid, "FakePlayer", "NA1", TestDiscordId, TestChannelId);
                var (service, _) = CreateService(handler);

                var result = await service.GetMmr(TestDiscordId, "FakePlayer", TestChannelId);

                Assert.IsTrue(result.Success);
                Assert.IsNull(result.ErrorMessage);
                Assert.IsNotNull(result.Data);

                var data = result.Data.Value;
                Assert.AreEqual(string.Empty, data.ThumbnailUrl);
                Assert.AreEqual("#", data.AuthorName);
                Assert.AreEqual(string.Empty, data.Title);
            }
            finally
            {
                CleanupUser(TestPuuid, TestDiscordId);
            }
        }

        #endregion
    }
}
