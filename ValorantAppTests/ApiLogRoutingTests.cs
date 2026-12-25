using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net;
using ValorantApp;
using ValorantApp.GenericUtils;
using ValorantApp.Valorant;

namespace ValorantAppTests
{
    [TestClass]
    public class ApiLogRoutingTests
    {
        private sealed record Line(LogLevel Level, string Message, bool ApiLog);

        private sealed class CaptureLogger<T> : ILogger<T>
        {
            public List<Line> Lines { get; } = new();
            private int _apiScopes;

            public IDisposable BeginScope<TState>(TState state) where TState : notnull
            {
                bool api = state is IEnumerable<KeyValuePair<string, object>> properties &&
                    properties.Any(p => p.Key == "ApiLog" && p.Value is true);
                if (api) _apiScopes++;
                return new Scope(() => { if (api) _apiScopes--; });
            }

            public bool IsEnabled(LogLevel level) => true;

            public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                Lines.Add(new Line(level, formatter(state, exception), _apiScopes > 0));

            private sealed class Scope(Action dispose) : IDisposable
            {
                public void Dispose() => dispose();
            }
        }

        private sealed class Stub(Func<HttpResponseMessage> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond());
        }

        private static void AssertSplit(List<Line> lines, LogLevel apiLevel, params string[] details)
        {
            Assert.AreEqual(2, lines.Count);
            var normal = lines.Single(line => !line.ApiLog);
            Assert.AreEqual(LogLevel.Warning, normal.Level);
            Assert.AreEqual("An API request failed. See the API log (apilogs.txt) for details.", normal.Message);
            var api = lines.Single(line => line.ApiLog);
            Assert.AreEqual(apiLevel, api.Level);
            foreach (string detail in details) StringAssert.Contains(api.Message, detail);
        }

        [TestMethod]
        public async Task NonOkResponse_SeparatesWarningFromDetails()
        {
            var logger = new CaptureLogger<RequestEndOnlyLogger>();
            using var client = new HttpClient(new RequestEndOnlyLogger(logger)
            {
                InnerHandler = new Stub(() => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") })
            });
            using var response = await client.GetAsync("http://localhost/valorant/v1/account/example/tag");
            AssertSplit(logger.Lines, LogLevel.Warning, "v1/account/example/tag", "429", "TooManyRequests");
        }

        [TestMethod]
        public async Task NetworkException_SeparatesWarningFromDetails()
        {
            var logger = new CaptureLogger<RequestEndOnlyLogger>();
            using var client = new HttpClient(new RequestEndOnlyLogger(logger)
            {
                InnerHandler = new Stub(() => throw new HttpRequestException("connection refused"))
            });
            await Assert.ThrowsExactlyAsync<HttpRequestException>(() => client.GetAsync("http://localhost/valorant/v1/account/example/tag"));
            AssertSplit(logger.Lines, LogLevel.Error, "v1/account/example/tag", "HttpRequestException", "connection refused");
        }

        [TestMethod]
        public async Task MalformedJson_SeparatesWarningFromDetails()
        {
            var logger = new CaptureLogger<BaseValorantProgram>();
            using var client = new HttpClient(new RequestEndOnlyLogger(Microsoft.Extensions.Logging.Abstractions.NullLogger<RequestEndOnlyLogger>.Instance)
            {
                InnerHandler = new Stub(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{invalid") })
            }) { BaseAddress = new Uri("http://localhost/valorant/") };
            var api = new HenrikApi(client, logger);
            Assert.AreEqual(HenrikStatus.ServerError, (await api.AccountQuery("example", "tag")).Status);
            AssertSplit(logger.Lines, LogLevel.Error, "JSON parse failed", "AccountQuery", "v1/account/example/tag");
        }
    }
}
