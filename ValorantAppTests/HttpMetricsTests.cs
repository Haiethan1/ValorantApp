using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;

namespace ValorantAppTests
{
    /// <summary>#235: HenrikDev requests are counted by a fixed endpoint name and status, never by path.</summary>
    [TestClass]
    public class HttpMetricsTests
    {
        [DataTestMethod]
        [DataRow("v1/account/Name/Tag", "account")]
        [DataRow("v2/by-puuid/mmr/na/1234", "mmr")]
        [DataRow("v1/by-puuid/mmr-history/na/1234", "mmr-history")]
        [DataRow("v3/by-puuid/matches/na/1234?mode=competitive", "matches")]
        [DataRow("v9/something/else", "other")]
        [DataRow(null, "other")]
        public void HenrikEndpoint_MapsPathsToFixedNames(string? path, string expected)
        {
            Assert.AreEqual(expected, RequestEndOnlyLogger.HenrikEndpoint(path));
        }

        private sealed class Stub(Func<HttpResponseMessage> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond());
        }

        private static async Task<List<(string Endpoint, string Status)>> SendAsync(string path, Func<HttpResponseMessage> respond)
        {
            var seen = new List<(string, string)>();
            using var listener = new MeterListener();
            listener.InstrumentPublished = (i, l) => { if (i.Meter == RequestEndOnlyLogger.HttpMeter && i.Name == "http.requests") l.EnableMeasurementEvents(i); };
            listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                string? endpoint = null, status = null;
                foreach (var t in tags) { if (t.Key == "endpoint") endpoint = (string?)t.Value; if (t.Key == "status") status = (string?)t.Value; }
                seen.Add((endpoint!, status!));
            });
            listener.Start();
            using var client = new HttpClient(new RequestEndOnlyLogger(NullLogger<RequestEndOnlyLogger>.Instance) { InnerHandler = new Stub(respond) });
            try { await client.GetAsync("http://localhost/valorant/" + path); } catch (HttpRequestException) { }
            return seen;
        }

        [TestMethod]
        public async Task Request_IsCountedByEndpointAndStatus_NotByPath()
        {
            var seen = await SendAsync("v3/by-puuid/matches/na/some-puuid", () => new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("{}") });

            CollectionAssert.AreEqual(new[] { ("matches", "429") }, seen);
        }

        [TestMethod]
        public async Task ThrownRequest_IsCountedAsError()
        {
            var seen = await SendAsync("v1/by-puuid/mmr-history/na/x", () => throw new HttpRequestException("refused"));

            CollectionAssert.AreEqual(new[] { ("mmr-history", "error") }, seen);
        }
    }
}
