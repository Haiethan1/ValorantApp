using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Net;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.Valorant;

namespace ValorantAppTests
{
    [TestClass]
    [DoNotParallelize] // holds the static queue lock
    public class PollWatchdogTests
    {
        private const string Puuid = "watchdog-test-puuid";
        private const ulong DiscordId = 4242;

        [TestMethod]
        public async Task HungTick_FiresWatchdog()
        {
            var requested = new TaskCompletionSource();
            var release = new TaskCompletionSource();
            var stalled = new TaskCompletionSource();
            ValorantUsersExtension.InsertRow(new ValorantUsers("Watchdog", "NA1", "na", Puuid, DiscordId));
            try
            {
                using BaseValorantProgram program = CreateProgram(async () =>
                {
                    requested.TrySetResult();
                    await release.Task;
                });
                program.Start(TimeSpan.Zero, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(1), () => stalled.TrySetResult());
                try
                {
                    await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await stalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.IsFalse(program.IsPollHealthy(TimeSpan.FromMilliseconds(500)), "a stalled tick must fail the probe");
                }
                finally
                {
                    release.TrySetResult();
                    // Waits for the tick to let go of the static queue lock before other tests run.
                    program.UpdateMatchQueueUsers(out _);
                }
            }
            finally
            {
                ValorantUsersExtension.DeleteRow(Puuid, DiscordId);
            }
        }

        [TestMethod]
        public async Task HealthServer_Returns200WhenHealthyAnd503WhenNot()
        {
            int port;
            using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }

            bool healthy = true;
            using var server = new ValorantApp.GenericUtils.HealthServer(port, () => healthy, "localhost");
            server.Start();
            using var client = new HttpClient();

            Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync($"http://localhost:{port}/healthz")).StatusCode);
            healthy = false;
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync($"http://localhost:{port}/healthz")).StatusCode);
        }

        [TestMethod]
        public void ProbeLimit_IsLongerThanTheWatchdogLimit()
        {
            // The watchdog must always act first; the probe is the backstop (#257).
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var watchdog = (TimeSpan)typeof(BaseValorantProgram).GetField("DefaultStallLimit", flags)!.GetValue(null)!;
            var probe = (TimeSpan)typeof(BaseValorantProgram).GetField("HealthStallLimit", flags)!.GetValue(null)!;
            Assert.IsTrue(probe > watchdog);
        }

        [TestMethod]
        public void HealthyBeforeStart_SoStartupIsNotKilled()
        {
            using BaseValorantProgram program = CreateProgram(() => Task.CompletedTask);
            Assert.IsTrue(program.IsPollHealthy(TimeSpan.Zero));
        }

        [TestMethod]
        public async Task HealthyTicks_DoNotFireWatchdog()
        {
            bool stalled = false;
            using BaseValorantProgram program = CreateProgram(() => Task.CompletedTask);
            program.Start(TimeSpan.Zero, TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(2), () => stalled = true);

            await Task.Delay(TimeSpan.FromSeconds(5));

            Assert.IsFalse(stalled);
        }

        private static BaseValorantProgram CreateProgram(Func<Task> beforeResponse)
        {
            var client = new HttpClient(new Handler(beforeResponse)) { BaseAddress = new Uri("http://localhost/") };
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(x => x.CreateClient("HenrikApiClient")).Returns(client);
            return new BaseValorantProgram(new RecordingNotifier(), factory.Object, NullLogger<BaseValorantProgram>.Instance);
        }

        private sealed class Handler(Func<Task> beforeResponse) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                await beforeResponse();
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }
    }
}
