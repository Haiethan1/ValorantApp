using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ValorantAppTests
{
    // #158: a real socket, so the cancellation of the actual network body read is what gets tested.
    [TestClass]
    public class HttpBodyStallTests
    {
        private const string HeadersAndFirstChunk = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n";

        [TestMethod]
        public async Task BodyStalls_RequestTimesOutInsteadOfHanging()
        {
            await WithServer(HeadersAndFirstChunk, TimeSpan.FromSeconds(1), async request =>
            {
                Assert.AreSame(request, await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(15))), "Request hung past HttpClient.Timeout");
                await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => request);
            });
        }

        [TestMethod]
        public async Task BodyCompletes_CallerStillReadsIt()
        {
            await WithServer(HeadersAndFirstChunk + "0\r\n\r\n", TimeSpan.FromSeconds(30), async request =>
            {
                using HttpResponseMessage response = await request;
                Assert.AreEqual("hello", await response.Content.ReadAsStringAsync());
            });
        }

        [TestMethod]
        public async Task SlowBody_IsIncludedInTheLoggedTime()
        {
            var logger = new ListLogger();
            await WithServer(HeadersAndFirstChunk, TimeSpan.FromSeconds(30), async request =>
            {
                using HttpResponseMessage response = await request;
            }, logger, lateRest: "0\r\n\r\n");

            string line = logger.Lines.First();
            int ms = int.Parse(System.Text.RegularExpressions.Regex.Match(line, @" in (\d+)ms").Groups[1].Value);
            Assert.IsTrue(ms >= 500, line);
        }

        private sealed class ListLogger : ILogger<RequestEndOnlyLogger>
        {
            public List<string> Lines { get; } = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => Lines.Add(formatter(state, exception));
        }

        private static async Task WithServer(string reply, TimeSpan timeout, Func<Task<HttpResponseMessage>, Task> assert,
            ILogger<RequestEndOnlyLogger>? logger = null, string? lateRest = null)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Task<TcpClient> server = Task.Run(async () =>
            {
                TcpClient connection = await listener.AcceptTcpClientAsync();
                NetworkStream stream = connection.GetStream();
                await stream.ReadAsync(new byte[4096]);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(reply));
                if (lateRest != null)
                {
                    await Task.Delay(700);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(lateRest));
                }
                return connection; // left open: the client decides when to give up
            });

            var handler = new RequestEndOnlyLogger(logger ?? NullLogger<RequestEndOnlyLogger>.Instance)
            {
                InnerHandler = new SocketsHttpHandler { UseProxy = false }
            };
            using var client = new HttpClient(handler) { Timeout = timeout };
            try
            {
                await assert(client.GetAsync($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/"));
            }
            finally
            {
                listener.Stop(); // first: faults a pending accept, so no connection cannot hang the run
                (await server).Dispose();
            }
        }
    }
}
