using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.Valorant;

namespace ValorantAppTests
{
    /// <summary>
    /// Tests for the persisted DB poll cursor (#202): round-robin poll order, restart continuity,
    /// inactive-user skipping, runtime additions, failure non-starvation, and idempotent schema upgrade.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class PollCursorE2ETests
    {
        private sealed class RecordingHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<string, HttpStatusCode>? _statusForPuuid;
            public ConcurrentQueue<string> PolledPuuids { get; } = new();

            public RecordingHttpMessageHandler(Func<string, HttpStatusCode>? statusForPuuid = null)
            {
                _statusForPuuid = statusForPuuid;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string url = request.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("v3/by-puuid/matches/", StringComparison.OrdinalIgnoreCase))
                {
                    string puuid = ExtractPuuid(url);
                    PolledPuuids.Enqueue(puuid);
                    HttpStatusCode code = _statusForPuuid?.Invoke(puuid) ?? HttpStatusCode.NotFound;
                    return Task.FromResult(new HttpResponseMessage(code)
                    {
                        Content = new StringContent("{\"status\":404}", System.Text.Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{\"status\":404}", System.Text.Encoding.UTF8, "application/json")
                });
            }
        }

        private static string ExtractPuuid(string url)
        {
            var path = new Uri(url).AbsolutePath;
            return path.Split('/', StringSplitOptions.RemoveEmptyEntries).Last();
        }

        private static (BaseValorantProgram Program, RecordingHttpMessageHandler Handler) CreateProgram(
            TimeProvider timeProvider,
            Func<string, HttpStatusCode>? statusForPuuid = null)
        {
            var handler = new RecordingHttpMessageHandler(statusForPuuid);
            var httpClient = new HttpClient(handler)
            {
                BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/")
            };
            var factoryMock = new Mock<IHttpClientFactory>();
            factoryMock.Setup(x => x.CreateClient("HenrikApiClient")).Returns(httpClient);

            var program = new BaseValorantProgram(
                new RecordingNotifier(),
                factoryMock.Object,
                NullLogger<BaseValorantProgram>.Instance,
                timeProvider);
            return (program, handler);
        }

        private static List<ValorantUsers> SeedUsers(string prefix, int count, bool isActive = true)
        {
            var users = new List<ValorantUsers>(count);
            for (int i = 1; i <= count; i++)
            {
                var user = new ValorantUsers(
                    $"{prefix}{i:D2}",
                    "NA1",
                    "na",
                    $"{prefix}-puuid-{i:D2}",
                    5000UL + (ulong)i,
                    is_active: isActive);
                users.Add(user);
                ValorantUsersExtension.InsertRow(user);
            }
            return users;
        }

        private static void CleanupUsers(IEnumerable<ValorantUsers> users)
        {
            foreach (var user in users)
            {
                ValorantUsersExtension.DeleteRow(user.Val_puuid, user.Disc_id);
            }
        }

        private static List<string> TakePolled(RecordingHttpMessageHandler handler)
        {
            var list = new List<string>();
            while (handler.PolledPuuids.TryDequeue(out string? puuid))
            {
                list.Add(puuid);
            }
            return list;
        }

        [TestMethod]
        public async Task PollCursor_FixedUserSet_MatchesRoundRobinOrderAcrossTicks()
        {
            var users = SeedUsers("cursor-order", 20);
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));

            try
            {
                var (program, handler) = CreateProgram(clock);
                using (program)
                {
                    // Tick 1 (t=0s): 01..15
                    CollectionAssert.AreEqual(
                        Enumerable.Range(1, 15).Select(i => $"cursor-order-puuid-{i:D2}").ToList(),
                        ValorantUsersExtension.GetNextUsersToPoll(15).Select(u => u.Val_puuid).ToList());
                    await program.RunPollTickAsync();
                    var tick1 = TakePolled(handler);
                    CollectionAssert.AreEquivalent(
                        Enumerable.Range(1, 15).Select(i => $"cursor-order-puuid-{i:D2}").ToList(),
                        tick1);

                    // Verify cycle calculation: ceil(20 / 15) * 30s = 60s
                    var u1 = ValorantUsersExtension.GetRow("cursor-order-puuid-01")!;
                    Assert.AreEqual(clock.GetUtcNow().UtcDateTime, u1.Last_polled_at);
                    Assert.AreEqual(clock.GetUtcNow().UtcDateTime.AddSeconds(60), u1.Next_poll_at);

                    // Tick 2 (t=30s): 16..20 (NULLs first), then 01..10 (oldest next_poll_at + rowid)
                    clock.Set(clock.GetUtcNow().AddSeconds(30));
                    var expectedTick2 = Enumerable.Range(16, 5)
                        .Concat(Enumerable.Range(1, 10))
                        .Select(i => $"cursor-order-puuid-{i:D2}")
                        .ToList();
                    CollectionAssert.AreEqual(
                        expectedTick2,
                        ValorantUsersExtension.GetNextUsersToPoll(15).Select(u => u.Val_puuid).ToList());
                    await program.RunPollTickAsync();
                    var tick2 = TakePolled(handler);
                    CollectionAssert.AreEquivalent(expectedTick2, tick2);

                    // Tick 3 (t=60s): 11..15 (oldest next_poll_at), then 01..10 (next_poll_at t0+90s, tie-broken by rowid)
                    clock.Set(clock.GetUtcNow().AddSeconds(30));
                    var expectedTick3 = Enumerable.Range(11, 5)
                        .Concat(Enumerable.Range(1, 10))
                        .Select(i => $"cursor-order-puuid-{i:D2}")
                        .ToList();
                    CollectionAssert.AreEqual(
                        expectedTick3,
                        ValorantUsersExtension.GetNextUsersToPoll(15).Select(u => u.Val_puuid).ToList());
                    await program.RunPollTickAsync();
                    var tick3 = TakePolled(handler);
                    CollectionAssert.AreEquivalent(expectedTick3, tick3);
                }
            }
            finally
            {
                CleanupUsers(users);
            }
        }

        [TestMethod]
        public async Task PollCursor_Restart_ResumesWherePreviousInstanceStopped()
        {
            var users = SeedUsers("cursor-restart", 30);
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));

            try
            {
                // Instance 1 polls first 15 users
                var (program1, handler1) = CreateProgram(clock);
                using (program1)
                {
                    await program1.RunPollTickAsync();
                    var tick1 = TakePolled(handler1);
                    CollectionAssert.AreEquivalent(
                        Enumerable.Range(1, 15).Select(i => $"cursor-restart-puuid-{i:D2}").ToList(),
                        tick1);
                }

                // Instance 2 (simulated restart on the same DB) resumes with users 16..30
                clock.Set(clock.GetUtcNow().AddSeconds(30));
                var (program2, handler2) = CreateProgram(clock);
                using (program2)
                {
                    await program2.RunPollTickAsync();
                    var tick2 = TakePolled(handler2);
                    CollectionAssert.AreEquivalent(
                        Enumerable.Range(16, 15).Select(i => $"cursor-restart-puuid-{i:D2}").ToList(),
                        tick2);
                }
            }
            finally
            {
                CleanupUsers(users);
            }
        }

        [TestMethod]
        public async Task PollCursor_InactiveUsersAreSkipped_AndRuntimeAddedUserIsDueImmediately()
        {
            var activeUsers = SeedUsers("cursor-active", 2, isActive: true);
            var inactiveUsers = SeedUsers("cursor-inactive", 1, isActive: false);
            var runtimeUser = new ValorantUsers("RuntimeUser", "NA1", "na", "cursor-runtime-puuid-01", 6001UL);
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));

            try
            {
                var (program, handler) = CreateProgram(clock);
                using (program)
                {
                    await program.RunPollTickAsync();
                    var tick1 = TakePolled(handler);
                    CollectionAssert.AreEquivalent(
                        new[] { "cursor-active-puuid-01", "cursor-active-puuid-02" },
                        tick1);

                    var inactiveRow = ValorantUsersExtension.GetRow("cursor-inactive-puuid-01")!;
                    Assert.IsNull(inactiveRow.Last_polled_at, "Inactive user must never be polled");
                    Assert.IsNull(inactiveRow.Next_poll_at, "Inactive user must not have next_poll_at set");

                    // Runtime addition (/addme): next_poll_at is NULL, so due immediately on next tick
                    clock.Set(clock.GetUtcNow().AddSeconds(30));
                    ValorantUsersExtension.InsertRow(runtimeUser);
                    program.ReloadFromDB();

                    Assert.AreEqual("cursor-runtime-puuid-01", ValorantUsersExtension.GetNextUsersToPoll(15)[0].Val_puuid);
                    await program.RunPollTickAsync();
                    var tick2 = TakePolled(handler);
                    CollectionAssert.AreEquivalent(
                        new[] { "cursor-runtime-puuid-01", "cursor-active-puuid-01", "cursor-active-puuid-02" },
                        tick2);
                }
            }
            finally
            {
                CleanupUsers(activeUsers);
                CleanupUsers(inactiveUsers);
                ValorantUsersExtension.DeleteRow(runtimeUser.Val_puuid, runtimeUser.Disc_id);
            }
        }

        [TestMethod]
        public async Task PollCursor_FailingUserStillAdvancesCursor_DoesNotStarveOthers()
        {
            var users = SeedUsers("cursor-fail", 16);
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));

            try
            {
                var (program, handler) = CreateProgram(
                    clock,
                    puuid => puuid == "cursor-fail-puuid-01" ? HttpStatusCode.InternalServerError : HttpStatusCode.NotFound);

                using (program)
                {
                    await program.RunPollTickAsync();
                    var tick1 = TakePolled(handler);
                    Assert.AreEqual(15, tick1.Count);
                    Assert.IsTrue(tick1.Contains("cursor-fail-puuid-01"));

                    var failedRow = ValorantUsersExtension.GetRow("cursor-fail-puuid-01")!;
                    Assert.AreEqual(clock.GetUtcNow().UtcDateTime, failedRow.Last_polled_at);
                    Assert.AreEqual(clock.GetUtcNow().UtcDateTime.AddSeconds(60), failedRow.Next_poll_at);

                    clock.Set(clock.GetUtcNow().AddSeconds(30));
                    await program.RunPollTickAsync();
                    var tick2 = TakePolled(handler);
                    Assert.IsTrue(tick2.Contains("cursor-fail-puuid-16"), "User 16 must be polled on tick 2, not starved by failing user 01");
                }
            }
            finally
            {
                CleanupUsers(users);
            }
        }

        [TestMethod]
        public void CreateTables_UpgradesOldValorantUsersSchemaIdempotently()
        {
            string tempDb = Path.Combine(Path.GetTempPath(), $"valorantapp-migrate-{Guid.NewGuid():N}.db");
            string connStr = $"Data Source={tempDb}";

            try
            {
                using (var con = new SqliteConnection(connStr))
                {
                    con.Open();
                    using var cmd = con.CreateCommand();
                    cmd.CommandText =
                        @"CREATE TABLE ValorantUsers (
                            val_username TEXT NOT NULL,
                            val_tagname TEXT NOT NULL,
                            val_affinity TEXT NOT NULL,
                            val_puuid TEXT NOT NULL,
                            disc_id INTEGER NOT NULL,
                            PRIMARY KEY (val_puuid)
                        );
                        INSERT INTO ValorantUsers (val_username, val_tagname, val_affinity, val_puuid, disc_id)
                        VALUES ('LegacyUser', 'NA1', 'na', 'legacy-puuid-01', 9999);";
                    cmd.ExecuteNonQuery();
                }

                // First call adds missing columns; second call is idempotent.
                Assert.IsTrue(ITable.CreateTables(connStr));
                Assert.IsTrue(ITable.CreateTables(connStr));

                using (var con = new SqliteConnection(connStr))
                {
                    con.Open();
                    using var cmd = con.CreateCommand();
                    cmd.CommandText = "SELECT next_poll_at, last_polled_at, is_active, is_main FROM ValorantUsers WHERE val_puuid = 'legacy-puuid-01';";
                    using var reader = cmd.ExecuteReader();
                    Assert.IsTrue(reader.Read());
                    Assert.IsTrue(reader.IsDBNull(0));
                    Assert.IsTrue(reader.IsDBNull(1));
                    Assert.AreEqual(1L, reader.GetInt64(2));
                    Assert.AreEqual(1L, reader.GetInt64(3));
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (File.Exists(tempDb))
                {
                    File.Delete(tempDb);
                }
            }
        }
    }
}
