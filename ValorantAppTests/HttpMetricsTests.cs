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
        [DataRow("v2/account/Name/Tag", "account")]
        [DataRow("v3/by-puuid/mmr/na/pc/1234", "mmr")]
        [DataRow("v2/by-puuid/mmr-history/na/pc/1234", "mmr-history")]
        [DataRow("v4/by-puuid/matches/na/pc/1234?mode=competitive", "matches")]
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

        private static async Task<List<(string Endpoint, T Value)>> SendInstrumentAsync<T>(string instrumentName, string path, Func<HttpResponseMessage> respond)
            where T : struct
        {
            var seen = new List<(string, T)>();
            using var listener = new MeterListener();
            listener.InstrumentPublished = (i, l) => { if (i.Meter == RequestEndOnlyLogger.HttpMeter && i.Name == instrumentName) l.EnableMeasurementEvents(i); };
            listener.SetMeasurementEventCallback<T>((_, value, tags, _) =>
            {
                string? endpoint = null;
                foreach (var t in tags) { if (t.Key == "endpoint") endpoint = (string?)t.Value; }
                seen.Add((endpoint!, value));
            });
            listener.Start();
            using var client = new HttpClient(new RequestEndOnlyLogger(NullLogger<RequestEndOnlyLogger>.Instance) { InnerHandler = new Stub(respond) });
            try { await client.GetAsync("http://localhost/valorant/" + path); } catch (Exception) { }
            return seen;
        }

        private static async Task<List<(string Endpoint, string Kind)>> SendErrorsAsync(string path, Func<HttpResponseMessage> respond)
        {
            var seen = new List<(string, string)>();
            using var listener = new MeterListener();
            listener.InstrumentPublished = (i, l) => { if (i.Meter == RequestEndOnlyLogger.HttpMeter && i.Name == "http.errors") l.EnableMeasurementEvents(i); };
            listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                string? endpoint = null, kind = null;
                foreach (var t in tags) { if (t.Key == "endpoint") endpoint = (string?)t.Value; if (t.Key == "kind") kind = (string?)t.Value; }
                seen.Add((endpoint!, kind!));
            });
            listener.Start();
            using var client = new HttpClient(new RequestEndOnlyLogger(NullLogger<RequestEndOnlyLogger>.Instance) { InnerHandler = new Stub(respond) });
            try { await client.GetAsync("http://localhost/valorant/" + path); } catch (Exception) { }
            return seen;
        }

        [TestMethod]
        public async Task ResponseBytes_IsRecordedByEndpoint()
        {
            var seen = await SendInstrumentAsync<long>("http.response.bytes", "v3/by-puuid/matches/na/some-puuid",
                () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[]}") });

            Assert.AreEqual(1, seen.Count);
            Assert.AreEqual("matches", seen[0].Endpoint);
            Assert.IsTrue(seen[0].Value >= "{\"data\":[]}".Length);
        }

        [TestMethod]
        public async Task Errors_AreBrokenDownByStatusTimeoutAndNetwork()
        {
            var ok = await SendErrorsAsync("v1/account/Name/Tag", () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
            var httpStatus = await SendErrorsAsync("v3/by-puuid/matches/na/x", () => new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("{}") });
            var timeout = await SendErrorsAsync("v2/by-puuid/mmr/na/x", () => throw new TaskCanceledException("timed out"));
            var network = await SendErrorsAsync("v1/by-puuid/mmr-history/na/x", () => throw new HttpRequestException("refused"));

            Assert.AreEqual(0, ok.Count);
            CollectionAssert.AreEqual(new[] { ("matches", "429") }, httpStatus);
            CollectionAssert.AreEqual(new[] { ("mmr", "timeout") }, timeout);
            CollectionAssert.AreEqual(new[] { ("mmr-history", "network") }, network);
        }

        [TestMethod]
        public async Task RateLimitHeaders_UpdateGauges_AndMalformedHeadersNeverThrow()
        {
            int? remaining = null, limit = null;
            using var listener = new MeterListener();
            listener.InstrumentPublished = (i, l) =>
            {
                if (i.Meter == RequestEndOnlyLogger.HttpMeter &&
                    (i.Name == "http.ratelimit.remaining" || i.Name == "http.ratelimit.limit"))
                {
                    l.EnableMeasurementEvents(i);
                }
            };
            listener.SetMeasurementEventCallback<int>((inst, value, _, _) =>
            {
                if (inst.Name == "http.ratelimit.remaining") remaining = value;
                if (inst.Name == "http.ratelimit.limit") limit = value;
            });
            listener.Start();

            using var client = new HttpClient(new RequestEndOnlyLogger(NullLogger<RequestEndOnlyLogger>.Instance)
            {
                InnerHandler = new Stub(() =>
                {
                    var msg = new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("{}") };
                    msg.Headers.Add("x-ratelimit-remaining", "12");
                    msg.Headers.Add("x-ratelimit-limit", "90");
                    return msg;
                })
            });
            await client.GetAsync("http://localhost/valorant/v1/account/Name/Tag");
            listener.RecordObservableInstruments();
            Assert.AreEqual(12, remaining);
            Assert.AreEqual(90, limit);

            using var badClient = new HttpClient(new RequestEndOnlyLogger(NullLogger<RequestEndOnlyLogger>.Instance)
            {
                InnerHandler = new Stub(() =>
                {
                    var msg = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
                    msg.Headers.Add("x-ratelimit-remaining", "not-a-number");
                    msg.Headers.Add("x-ratelimit-limit", "0");
                    return msg;
                })
            });
            await badClient.GetAsync("http://localhost/valorant/v1/account/Name/Tag");
            listener.RecordObservableInstruments();
            Assert.AreEqual(12, remaining);
            Assert.AreEqual(90, limit);
        }
    }
}
