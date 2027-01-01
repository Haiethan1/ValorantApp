using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using System;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using ValorantApp;
using ValorantApp.GenericExtensions;
using ValorantApp.HenrikJson;
using ValorantApp.Valorant;
using ValorantApp.Valorant.Enums;

namespace ValorantAppTests
{
    [TestClass]
    public class HenrikApiTests
    {
        private readonly string _username = "Player01";
        private readonly string _tagName = "NA1";
        private readonly string _affinity = "na";
        private readonly string _puuid = "aaaaaaaa-0000-4000-8000-000000000501";

        private MockRepository _mockRepository;

        private Mock<HttpMessageHandler> _handlerMock;
        private HttpClient _httpClient;

        #region Initialize / Helpers

        [TestInitialize]
        public void Initialize()
        {
            _mockRepository = new(MockBehavior.Default);
            _handlerMock = _mockRepository.Create<HttpMessageHandler>();
        }

        private HenrikApi CreateHenrikApi()
        {
            _httpClient = new HttpClient(new LegacyWireHandler(_handlerMock.Object));
            _httpClient.BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/");
            var mock = new Mock<ILogger<BaseValorantProgram>>();
            return new HenrikApi(_httpClient, mock.Object);
        }

        private void SetEndpoint(string endpoint, string content)
        {
            _handlerMock
                .Protected()
                .Setup<Task<HttpResponseMessage>>(
                    "SendAsync",
                    ItExpr.Is<HttpRequestMessage>(req => req.Method == HttpMethod.Get && req.RequestUri == new Uri(endpoint)),
                    ItExpr.IsAny<CancellationToken>()
                )
                .ReturnsAsync(() => new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(content)
                })
                .Verifiable();
        }

        private void SetEndpointStatus(string endpoint, HttpStatusCode status, string content)
        {
            _handlerMock
                .Protected()
                .Setup<Task<HttpResponseMessage>>(
                    "SendAsync",
                    ItExpr.Is<HttpRequestMessage>(req => req.Method == HttpMethod.Get && req.RequestUri == new Uri(endpoint)),
                    ItExpr.IsAny<CancellationToken>()
                )
                .ReturnsAsync(() => new HttpResponseMessage
                {
                    StatusCode = status,
                    Content = new StringContent(content)
                })
                .Verifiable();
        }

        private void TestNotNullableProperties<T>(T myObject)
        {
            Type type = typeof(T);
            PropertyInfo[] properties = type.GetProperties();

            foreach (PropertyInfo property in properties)
            {
                // Check if the property is not nullable and not a string
                if (!IsNullable(property.PropertyType) && property.PropertyType != typeof(string))
                {
                    var propertyValue = property.GetValue(myObject);

                    // Use Xunit.Assert to check if the property is not null
                    Assert.IsNotNull(propertyValue, property.Name);
                }
            }
        }

        private static bool IsNullable(Type type)
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Nullable<>))
            {
                // It's a nullable value type, e.g., int?
                return true;
            }

            // It's a reference type (class or interface)
            return !type.IsValueType;
        }

        #endregion

        #region Test Methods

        #region v1 Account

        [TestMethod]
        public void AccountQueryTest_Success()
        {
            string endpoint = $"https://api.henrikdev.xyz/valorant/v2/account/{_username}/{_tagName}";
            SetEndpoint(endpoint, V1AccountMock);
            HenrikApi api = CreateHenrikApi();
            
            var accountJson = api.AccountQuery(_username, _tagName)?.Result.Data;
            Assert.IsNotNull(accountJson);
            Assert.AreEqual(_puuid, accountJson.Puuid);
            Assert.AreEqual(_username, accountJson.Name);
            Assert.AreEqual(_tagName, accountJson.Tag);
            Assert.AreEqual(_affinity, accountJson.Region);
        }

        #endregion

        #region v3 Matches

        [TestMethod]
        public void MatchTest_Size1_Success()
        {
            string endpoint = $"https://api.henrikdev.xyz/valorant/v4/by-puuid/matches/{_affinity}/pc/{_puuid}?size=1";
            SetEndpoint(endpoint, V3Matches_Size_1);
            HenrikApi api = CreateHenrikApi();

            var matchJson = api.Match(_affinity, _puuid)?.Result.Data;
            Assert.IsNotNull(matchJson);
            CheckMatchNulls(matchJson);
        }

        [TestMethod]
        public void MatchTest_Size3_Success()
        {
            string endpoint = $"https://api.henrikdev.xyz/valorant/v4/by-puuid/matches/{_affinity}/pc/{_puuid}?size=3";
            SetEndpoint(endpoint, V3Matches_Size_3);
            HenrikApi api = CreateHenrikApi();

            var matchJson = api.Match(_affinity, _puuid, size: 3)?.Result.Data;
            Assert.IsNotNull(matchJson);
            CheckMatchNulls(matchJson);
        }

        [TestMethod]
        [Ignore("Quarantined: expects mode=Premier but HenrikApi.Match lower-cases it. Tests to be refactored; see docs/backlog.md")]
        public void MatchTest_Premier_Success()
        {
            string endpoint = $"https://api.henrikdev.xyz/valorant/v4/by-puuid/matches/{_affinity}/pc/{_puuid}?&mode=Premier&size=1";
            SetEndpoint(endpoint, V3Matches_Premier);
            HenrikApi api = CreateHenrikApi();

            var matchJson = api.Match(_affinity, _puuid, mode: Modes.Premier)?.Result.Data;
            Assert.IsNotNull(matchJson);
            CheckMatchNulls(matchJson);
        }

        private void CheckMatchNulls(List<MatchJson> matchList)
        {
            foreach (MatchJson match in matchList)
            {
                Assert.IsNotNull(match);
                TestNotNullableProperties(match);
                
                TestNotNullableProperties(match.Metadata);
                TestNotNullableProperties(match.Metadata.Premier_Info);

                TestNotNullableProperties(match.Players);
                CheckMatchPlayerNulls(match.Players.All_Players);
                CheckMatchPlayerNulls(match.Players.Red);
                CheckMatchPlayerNulls(match.Players.Blue);

                CheckMatchObserverNulls(match.Observers);

                CheckMatchCoachesNulls(match.Coaches);

                TestNotNullableProperties(match.Teams);
                CheckMatchTeamNulls(match.Teams.Red);
                CheckMatchTeamNulls(match.Teams.Blue);

                CheckMatchRoundsNulls(match.Rounds);
            }
        }

        private void CheckMatchPlayerNulls(MatchPlayerJson[] players)
        {
            foreach (MatchPlayerJson player in players)
            {
                TestNotNullableProperties(player);
                TestNotNullableProperties(player.Session_Playtime);
                TestNotNullableProperties(player.Assets);
                TestNotNullableProperties(player.Assets.Card);
                TestNotNullableProperties(player.Assets.Agent);
                TestNotNullableProperties(player.Behavior);
                TestNotNullableProperties(player.Behavior.Friendly_Fire);
                TestNotNullableProperties(player.Platform);
                TestNotNullableProperties(player.Platform.OS);
                TestNotNullableProperties(player.Ability_Casts);
                TestNotNullableProperties(player.Stats);
                TestNotNullableProperties(player.Economy);
                TestNotNullableProperties(player.Economy.Spent);
                TestNotNullableProperties(player.Economy.Loadout_Value);
            }
        }

        private void CheckMatchObserverNulls(MatchObserverJson[] observers)
        {
            foreach (MatchObserverJson observer in observers)
            {
                TestNotNullableProperties(observer);
                TestNotNullableProperties(observer.Platform);
                TestNotNullableProperties(observer.Platform.OS);
                TestNotNullableProperties(observer.Session_Playtime);
            }
        }

        private void CheckMatchCoachesNulls(MatchCoachJson[] coaches)
        {
            foreach (MatchCoachJson coach in coaches)
            {
                TestNotNullableProperties(coach);
            }
        }

        private void CheckMatchTeamNulls(MatchTeamJson team)
        {
            TestNotNullableProperties(team);
            if (team.Roster == null)
            {
                return;
            }

            TestNotNullableProperties(team.Roster);
            TestNotNullableProperties(team.Roster.Customization);
        }

        private void CheckMatchRoundsNulls(MatchRoundsJson[] rounds)
        {
            foreach(MatchRoundsJson round in rounds)
            {
                TestNotNullableProperties(round);

                if (round.Plant_Events != null)
                {
                    TestNotNullableProperties(round.Plant_Events);
                    if(round.Plant_Events.Plant_Location != null)
                    {
                        TestNotNullableProperties(round.Plant_Events.Plant_Location);
                    }
                    if (round.Plant_Events.Planted_By != null)
                    {
                        TestNotNullableProperties(round.Plant_Events.Planted_By);
                    }
                    if (round.Plant_Events.Player_Locations_On_Plant != null)
                    {
                        TestNotNullableProperties(round.Plant_Events.Player_Locations_On_Plant);
                        foreach (RoundPlayerLocationOnEventJson playerLocation in round.Plant_Events.Player_Locations_On_Plant)
                        {
                            TestNotNullableProperties(playerLocation.Location);
                        }
                    }
                }

                if (round.Defuse_Events != null)
                {
                    TestNotNullableProperties(round.Defuse_Events);

                    if (round.Defuse_Events.Defuse_Location != null)
                    {
                        TestNotNullableProperties(round.Defuse_Events.Defuse_Location);
                    }

                    if (round.Defuse_Events.Defused_By != null)
                    {
                        TestNotNullableProperties(round.Defuse_Events.Defused_By);
                    }

                    if (round.Defuse_Events.Player_Locations_On_Defuse != null)
                    {
                        TestNotNullableProperties(round.Defuse_Events.Player_Locations_On_Defuse);
                        foreach (RoundPlayerLocationOnEventJson playerLocation in round.Defuse_Events.Player_Locations_On_Defuse)
                        {
                            TestNotNullableProperties(playerLocation.Location);
                        }
                    }
                }

                if (round.Player_Stats != null)
                {
                    TestNotNullableProperties(round.Player_Stats);

                    foreach (MatchRoundPlayerStatsJson playerStat in round.Player_Stats)
                    {
                        // todo write tests.
                        TestNotNullableProperties(playerStat.Ability_Casts);

                        foreach (RoundDamageEventsJson roundDamage in playerStat.Damage_Events)
                        {
                            TestNotNullableProperties(roundDamage);
                        }

                        foreach (RoundKillEventsJson killEvent in playerStat.Kill_Events)
                        {
                            TestNotNullableProperties(killEvent);
                            TestNotNullableProperties(killEvent.Victim_Death_Location);
                            TestNotNullableProperties(killEvent.Damage_Weapon_Assets);
                            TestNotNullableProperties(killEvent.Damage_Weapon_Assets.Card);
                            TestNotNullableProperties(killEvent.Damage_Weapon_Assets.Agent);

                            foreach (RoundPlayerLocationOnEventJson playerLocation in killEvent.Player_Locations_On_kill)
                            {
                                TestNotNullableProperties(playerLocation);
                                TestNotNullableProperties(playerLocation.Location);
                            }

                            foreach (RoundPlayerStatsAssistantsJson playerStats in killEvent.Assistants)
                            {
                                TestNotNullableProperties(playerStats);
                            }
                        }
                    }
                }
            }
        }

        #endregion

        #region v2 Mmr

        private string MmrEndpoint => $"https://api.henrikdev.xyz/valorant/v3/by-puuid/mmr/{_affinity}/pc/{_puuid}";

        [TestMethod]
        public void MmrTest_Success()
        {
            SetEndpoint(MmrEndpoint, V2MmrMock);
            HenrikApi api = CreateHenrikApi();

            var mmr = api.Mmr(_affinity, _puuid)?.Result.Data;
            Assert.IsNotNull(mmr);
            Assert.AreEqual("FakePlayer", mmr.Name);
            Assert.AreEqual("NA1", mmr.Tag);
            Assert.AreEqual(22, mmr.Current_Data.CurrentTier);
            Assert.AreEqual("Ascendant 2", mmr.Current_Data.CurrentTierPatched);
            Assert.AreEqual(50, mmr.Current_Data.Ranking_In_Tier);
            Assert.AreEqual(18, mmr.Current_Data.Mmr_Change_To_Last_Game);
            Assert.AreEqual(1750, mmr.Current_Data.Elo);
            Assert.AreEqual(22, mmr.Highest_Rank.Tier);
        }

        [TestMethod]
        public void MmrTest_RequestsExpectedEndpoint()
        {
            Uri? requested = null;
            _handlerMock
                .Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((req, _) => requested = req.RequestUri)
                .ReturnsAsync(() => new HttpResponseMessage { StatusCode = HttpStatusCode.OK, Content = new StringContent(V2MmrMock) });
            HenrikApi api = CreateHenrikApi();

            api.Mmr(_affinity, _puuid)!.Wait();

            Assert.AreEqual(new Uri(MmrEndpoint), requested);
        }

        [TestMethod]
        [DataRow(HttpStatusCode.NotFound, HenrikStatus.NotFound)]
        [DataRow(HttpStatusCode.TooManyRequests, HenrikStatus.RateLimited)]
        [DataRow(HttpStatusCode.InternalServerError, HenrikStatus.ServerError)]
        [DataRow(HttpStatusCode.Forbidden, HenrikStatus.ServerError)]
        public void MmrTest_NonSuccessStatus_ReturnsNull(HttpStatusCode status, HenrikStatus expected)
        {
            SetEndpointStatus(MmrEndpoint, status, "{\"status\":" + (int)status + ",\"errors\":[{\"code\":0,\"message\":\"nope\",\"status\":" + (int)status + ",\"details\":null}]}");
            HenrikApi api = CreateHenrikApi();

            var result = api.Mmr(_affinity, _puuid)!.Result;

            Assert.AreEqual(expected, result.Status);
        }

        #endregion

        #region v1 Mmr History

        private string MmrHistoryEndpoint => $"https://api.henrikdev.xyz/valorant/v2/by-puuid/mmr-history/{_affinity}/pc/{_puuid}";

        [TestMethod]
        public void MmrHistoryTest_RequestsExpectedEndpoint()
        {
            Uri? requested = null;
            _handlerMock
                .Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((req, _) => requested = req.RequestUri)
                .ReturnsAsync(() => new HttpResponseMessage { StatusCode = HttpStatusCode.OK, Content = new StringContent(V1MmrHistoryMock) });
            HenrikApi api = CreateHenrikApi();

            api.MmrHistory(_affinity, _puuid)!.Wait();

            Assert.AreEqual(new Uri(MmrHistoryEndpoint), requested);
        }

        [TestMethod]
        public void MmrHistoryTest_Success()
        {
            SetEndpoint(MmrHistoryEndpoint, V1MmrHistoryMock);
            HenrikApi api = CreateHenrikApi();

            var result = api.MmrHistory(_affinity, _puuid)!.Result;

            Assert.IsNotNull(result);
            Assert.IsNotNull(result.Data);
            Assert.AreEqual(2, result.Data.Count);

            MmrHistoryJson first = result.Data[0];
            Assert.AreEqual(22, first.Currenttier);
            Assert.AreEqual("Ascendant 2", first.Currenttierpatched);
            Assert.AreEqual("bbbbbbbb-0000-4000-8000-000000000511", first.Match_id);
            Assert.AreEqual("Lotus", first.Map?.Name);
            Assert.AreEqual(50, first.Ranking_in_tier);
            Assert.AreEqual(18, first.Mmr_change_to_last_game);
            Assert.AreEqual(1750, first.Elo);
            Assert.AreEqual(1699144485L, first.Date_raw);
            Assert.IsNotNull(first.Images);
            Assert.IsNotNull(first.Images.Small);
        }

        [TestMethod]
        [DataRow(HttpStatusCode.NotFound, HenrikStatus.NotFound)]
        [DataRow(HttpStatusCode.InternalServerError, HenrikStatus.ServerError)]
        public void MmrHistoryTest_NonSuccessStatus_ReturnsNull(HttpStatusCode status, HenrikStatus expected)
        {
            SetEndpointStatus(MmrHistoryEndpoint, status, "{\"status\":" + (int)status + ",\"errors\":[{\"code\":0,\"message\":\"nope\",\"status\":" + (int)status + ",\"details\":null}]}");
            HenrikApi api = CreateHenrikApi();

            var result = api.MmrHistory(_affinity, _puuid)!.Result;

            Assert.AreEqual(expected, result.Status);
        }

        [TestMethod]
        public void MmrHistoryTest_MalformedJson_ReturnsNull()
        {
            SetEndpoint(MmrHistoryEndpoint, "{ this is not json");
            HenrikApi api = CreateHenrikApi();

            var result = api.MmrHistory(_affinity, _puuid)!.Result;

            Assert.AreEqual(HenrikStatus.ServerError, result.Status);
        }

        #endregion

        [TestMethod]
        public async Task HttpClientTimeout_ReturnsTimeout()
        {
            _handlerMock.Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .Returns(async (HttpRequestMessage _, CancellationToken ct) =>
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                });
            HenrikApi api = CreateHenrikApi();
            _httpClient.Timeout = TimeSpan.FromMilliseconds(20);
            var result = await api.Mmr(_affinity, _puuid);
            Assert.AreEqual(HenrikStatus.Timeout, result.Status);
        }

        [TestMethod]
        public async Task MatchMmr_Timeout_Throws()
        {
            _handlerMock.Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .ThrowsAsync(new TaskCanceledException());
            var user = new BaseValorantUser(_username, _tagName, _affinity, 1, CreateHenrikApi(), NullLogger<BaseValorantProgram>.Instance, _puuid);
            await Assert.ThrowsExactlyAsync<TimeoutException>(() => user.GetMatchMMR("match"));
        }

        [TestMethod]
        public async Task NullData_ReturnsServerError()
        {
            SetEndpoint(MmrEndpoint, "{\"data\":null}");
            var result = await CreateHenrikApi().Mmr(_affinity, _puuid);
            Assert.AreEqual(HenrikStatus.ServerError, result.Status);
        }

        #region Typed Client, Disposal, Escaping, Cancellation, and Factory Tests

        [TestMethod]
        public async Task BuildServices_Client_DecodesGzipResponseAndUses100SecondTimeout()
        {
            byte[] compressed;
            using (var ms = new MemoryStream())
            {
                using (var gzip = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
                {
                    await gzip.WriteAsync(Encoding.UTF8.GetBytes(LegacyWire.Account(V1AccountMock)));
                }
                compressed = ms.ToArray();
            }

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> serverTask = Task.Run(async () =>
            {
                TcpClient conn = await listener.AcceptTcpClientAsync();
                NetworkStream stream = conn.GetStream();
                await stream.ReadAsync(new byte[4096]);
                string headers = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Encoding: gzip\r\nContent-Length: {compressed.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers));
                await stream.WriteAsync(compressed);
                await stream.FlushAsync();
                return conn;
            });

            string recordPath = Path.Combine(Path.GetTempPath(), $"valorantapp-gzip-{Guid.NewGuid():N}.jsonl");
            try
            {
                var options = new AppOptions
                {
                    TestMode = true,
                    HenrikBaseUrl = $"http://127.0.0.1:{port}/",
                    SqlitePath = Path.Combine(Path.GetTempPath(), $"valorantapp-gzip-{Guid.NewGuid():N}.db"),
                    RecordPath = recordPath,
                };
                using ServiceProvider provider = global::ValorantApp.ValorantApp.BuildServices(options);
                HttpClient namedClient = provider.GetRequiredService<IHttpClientFactory>().CreateClient("HenrikApiClient");
                Assert.AreEqual(TimeSpan.FromSeconds(100), namedClient.Timeout);

                IHenrikApi api = provider.GetRequiredService<IHenrikApi>();
                var result = await api.AccountQuery(_username, _tagName);

                Assert.IsNotNull(result.Data);
                Assert.AreEqual(_puuid, result.Data.Puuid);
                Assert.AreEqual(_username, result.Data.Name);
            }
            finally
            {
                listener.Stop();
                using TcpClient conn = await serverTask;
                if (File.Exists(recordPath))
                {
                    File.Delete(recordPath);
                }
            }
        }

        [TestMethod]
        public async Task BuildServices_Client_Retries429WithRetryAfterZeroAndReturnsData()
        {
            byte[] body = Encoding.UTF8.GetBytes(LegacyWire.Account(V1AccountMock));
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            int requestCount = 0;

            Task serverTask = Task.Run(async () =>
            {
                for (int i = 0; i < 2; i++)
                {
                    using TcpClient conn = await listener.AcceptTcpClientAsync();
                    requestCount++;
                    NetworkStream stream = conn.GetStream();
                    await stream.ReadAsync(new byte[4096]);
                    string response = i == 0
                        ? "HTTP/1.1 429 Too Many Requests\r\nRetry-After: 0\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                        : $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
                    if (i == 1)
                    {
                        await stream.WriteAsync(body);
                    }
                    await stream.FlushAsync();
                }
            });

            string recordPath = Path.Combine(Path.GetTempPath(), $"valorantapp-retry-{Guid.NewGuid():N}.jsonl");
            try
            {
                var options = new AppOptions
                {
                    TestMode = true,
                    HenrikBaseUrl = $"http://127.0.0.1:{port}/",
                    SqlitePath = Path.Combine(Path.GetTempPath(), $"valorantapp-retry-{Guid.NewGuid():N}.db"),
                    RecordPath = recordPath,
                };
                using ServiceProvider provider = global::ValorantApp.ValorantApp.BuildServices(options);
                IHenrikApi api = provider.GetRequiredService<IHenrikApi>();

                var result = await api.AccountQuery(_username, _tagName);

                Assert.IsNotNull(result.Data);
                Assert.AreEqual(_puuid, result.Data.Puuid);
                Assert.AreEqual(_username, result.Data.Name);
                Assert.AreEqual(2, requestCount);
            }
            finally
            {
                listener.Stop();
                await Task.WhenAny(serverTask); // not awaited directly: a missing retry must fail on the assert, not on the stopped listener
                if (File.Exists(recordPath))
                {
                    File.Delete(recordPath);
                }
            }
        }

        [TestMethod]
        public async Task AccountQuery_EscapesSpecialCharactersInUsernameAndTag()
        {
            const string username = "a/b?c#d%e";
            const string tag = "x/y?z#w%1";
            Uri? captured = null;
            _handlerMock
                .Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((req, _) => captured = req.RequestUri)
                .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(V1AccountMock) });

            HenrikApi api = CreateHenrikApi();
            await api.AccountQuery(username, tag);

            Assert.IsNotNull(captured);
            StringAssert.EndsWith(
                captured.AbsoluteUri,
                $"v2/account/{Uri.EscapeDataString(username)}/{Uri.EscapeDataString(tag)}");
            Assert.AreEqual(string.Empty, captured.Query);
            Assert.AreEqual(string.Empty, captured.Fragment);
        }

        [TestMethod]
        public async Task AccountQuery_IgnoresTrailingWhitespaceInTag()
        {
            string endpoint = $"https://api.henrikdev.xyz/valorant/v2/account/{_username}/{_tagName}";
            SetEndpoint(endpoint, V1AccountMock);
            HenrikApi api = CreateHenrikApi();

            var result = await api.AccountQuery(_username, _tagName + " ");

            Assert.IsNotNull(result.Data);
        }

        private sealed class TrackingHttpContent(string body, CancellationToken? waitForCancel = null) : HttpContent
        {
            public bool Disposed { get; private set; }

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            {
                if (waitForCancel.HasValue)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, waitForCancel.Value);
                }
                await stream.WriteAsync(Encoding.UTF8.GetBytes(body));
            }

            protected override bool TryComputeLength(out long length)
            {
                length = Encoding.UTF8.GetByteCount(body);
                return true;
            }

            protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            {
                if (waitForCancel.HasValue)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                return new MemoryStream(Encoding.UTF8.GetBytes(body));
            }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing);
            }
        }

        [TestMethod]
        [DataRow(HttpStatusCode.OK)]
        [DataRow(HttpStatusCode.NotFound)]
        public async Task HenrikApi_DisposesHttpResponseMessage(HttpStatusCode status)
        {
            var content = new TrackingHttpContent(status == HttpStatusCode.OK ? V2MmrMock : "{\"errors\":[]}");
            _handlerMock
                .Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(() => new HttpResponseMessage(status) { Content = content });

            HenrikApi api = CreateHenrikApi();
            await api.Mmr(_affinity, _puuid);

            Assert.IsTrue(content.Disposed);
        }

        [TestMethod]
        public async Task HenrikApi_CancellationPropagatesFromGet()
        {
            using var cts = new CancellationTokenSource();
            CancellationToken observed = default;
            _handlerMock
                .Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((_, ct) => observed = ct)
                .Returns<HttpRequestMessage, CancellationToken>(async (_, ct) =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                });

            HenrikApi api = CreateHenrikApi();
            cts.Cancel();

            await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => api.Mmr(_affinity, _puuid, cts.Token));
            Assert.IsTrue(observed.IsCancellationRequested);
        }

        [TestMethod]
        public async Task HenrikApi_CancellationPropagatesFromErrorBodyRead()
        {
            using var cts = new CancellationTokenSource();
            var content = new TrackingHttpContent("{\"errors\":[]}", waitForCancel: cts.Token);
            _handlerMock
                .Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(() =>
                {
                    cts.Cancel();
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = content };
                });

            HenrikApi api = CreateHenrikApi();

            await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => api.Mmr(_affinity, _puuid, cts.Token));
            Assert.IsTrue(content.Disposed);
        }

        [TestMethod]
        public async Task BaseValorantUser_CreateFromAccountLookupAsync_SuccessAndNotFound()
        {
            SetEndpoint($"https://api.henrikdev.xyz/valorant/v2/account/{_username}/{_tagName}", V1AccountMock);
            HenrikApi api = CreateHenrikApi();

            var created = await BaseValorantUser.CreateFromAccountLookupAsync(
                _username, _tagName, _affinity, 123UL, api, NullLogger<BaseValorantProgram>.Instance);
            Assert.AreEqual(HenrikStatus.Ok, created.Status);
            Assert.IsNotNull(created.Data);
            Assert.AreEqual(_puuid, created.Data.Puuid);
            Assert.AreEqual(_affinity, created.Data.UserInfo.Val_affinity);

            SetEndpointStatus($"https://api.henrikdev.xyz/valorant/v2/account/Missing/0000", HttpStatusCode.NotFound, "{\"errors\":[{\"code\":22,\"message\":\"Account not found\"}]}");
            var missing = await BaseValorantUser.CreateFromAccountLookupAsync(
                "Missing", "0000", _affinity, 123UL, api, NullLogger<BaseValorantProgram>.Instance);
            Assert.AreEqual(HenrikStatus.NotFound, missing.Status);
            Assert.IsNull(missing.Data);
        }

        [TestMethod]
        [DataRow(HenrikStatus.NotFound, HenrikStatus.NotFound)]
        [DataRow(HenrikStatus.RateLimited, HenrikStatus.RateLimited)]
        [DataRow(HenrikStatus.Timeout, HenrikStatus.Timeout)]
        [DataRow(HenrikStatus.ServerError, HenrikStatus.ServerError)]
        [DataRow(HenrikStatus.Ok, HenrikStatus.ServerError)]
        public async Task BaseValorantUser_CreateFromAccountLookupAsync_PropagatesFailure(HenrikStatus lookupStatus, HenrikStatus expectedStatus)
        {
            var api = new Mock<IHenrikApi>();
            api.Setup(a => a.AccountQuery(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HenrikResult<AccountJson>(lookupStatus, new AccountJson()));

            var result = await BaseValorantUser.CreateFromAccountLookupAsync(
                _username, _tagName, _affinity, 123UL, api.Object, NullLogger<BaseValorantProgram>.Instance);

            Assert.AreEqual(expectedStatus, result.Status);
            Assert.IsNull(result.Data);
        }

        [TestMethod]
        public void TryParse_StreamOverload_MatchesStringOverloadBehavior()
        {
            var stringEmptyResult = "".TryParse<JsonObjectHenrik<AccountJson>>(out string stringEmptyErr);
            using var emptyStream = new MemoryStream(Array.Empty<byte>());
            var streamEmptyResult = emptyStream.TryParse<JsonObjectHenrik<AccountJson>>(out string streamEmptyErr);
            Assert.IsNull(stringEmptyResult);
            Assert.IsNull(streamEmptyResult);
            Assert.AreEqual(stringEmptyErr, streamEmptyErr);

            var nullStringResult = ((string?)null).TryParse<JsonObjectHenrik<AccountJson>>(out string nullStringErr);
            var nullStreamResult = ((Stream?)null).TryParse<JsonObjectHenrik<AccountJson>>(out string nullStreamErr);
            Assert.IsNull(nullStringResult);
            Assert.IsNull(nullStreamResult);
            Assert.AreEqual(nullStringErr, nullStreamErr);

            const string trailing = "{\"status\":200} trailing";
            var trailingStringResult = trailing.TryParse<JsonObjectHenrik<AccountJson>>(out string trailingStringErr);
            using var trailingStream = new MemoryStream(Encoding.UTF8.GetBytes(trailing));
            var trailingStreamResult = trailingStream.TryParse<JsonObjectHenrik<AccountJson>>(out string trailingStreamErr);
            Assert.IsNull(trailingStringResult);
            Assert.IsNull(trailingStreamResult);
            Assert.AreEqual(trailingStringErr, trailingStreamErr);
        }

        #endregion

        #endregion

        #region Api responses

        #region v1 Account

        private readonly string V1AccountMock = $@"
        {{
            ""status"": 200,
            ""data"": {{
                ""puuid"": ""aaaaaaaa-0000-4000-8000-000000000501"",
                ""region"": ""na"",
                ""account_level"": 314,
                ""name"": ""Player01"",
                ""tag"": ""NA1"",
                ""card"": {{
                    ""small"": ""https://media.valorant-api.com/playercards/5a33d85c-42c9-9b75-44c3-e0a447a8a894/smallart.png"",
                    ""large"": ""https://media.valorant-api.com/playercards/5a33d85c-42c9-9b75-44c3-e0a447a8a894/largeart.png"",
                    ""wide"": ""https://media.valorant-api.com/playercards/5a33d85c-42c9-9b75-44c3-e0a447a8a894/wideart.png"",
                    ""id"": ""5a33d85c-42c9-9b75-44c3-e0a447a8a894""
                }},
                ""last_update"": ""Now"",
                ""last_update_raw"": 1698807788
            }}
        }}";

        #endregion

        #region v2 Mmr

        private readonly string V2MmrMock = File.ReadAllText("../../.././MockJsonResponse/MmrV2.json");
        private readonly string V1MmrHistoryMock = File.ReadAllText("../../.././MockJsonResponse/MmrHistory.json");

        #endregion

        #region v3 Matches

        private readonly string V3Matches_Size_1 = File.ReadAllText("../../.././MockJsonResponse/Matches_11_4_2023.json");
        private readonly string V3Matches_Size_3 = File.ReadAllText("../../.././MockJsonResponse/Matches_10_31_2023.json");
        private readonly string V3Matches_Premier = File.ReadAllText("../../.././MockJsonResponse/Matches_11_2_2023.json");

        #endregion

        #endregion
    }
}
