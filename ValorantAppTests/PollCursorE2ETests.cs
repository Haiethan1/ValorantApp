using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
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
                if (url.Contains("v4/by-puuid/matches/", StringComparison.OrdinalIgnoreCase))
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
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            int matches = Array.FindIndex(segments, segment => segment.Equals("matches", StringComparison.OrdinalIgnoreCase));
            return matches >= 0 && segments.Length > matches + 3 ? segments[matches + 3] : string.Empty;
        }

        private static (BaseValorantProgram Program, RecordingHttpMessageHandler Handler) CreateProgram(
            TimeProvider timeProvider,
            Func<string, HttpStatusCode>? statusForPuuid = null)
        {
            var handler = new RecordingHttpMessageHandler(statusForPuuid);
            var httpClient = new HttpClient(new LegacyWireHandler(handler))
            {
                BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/")
            };
            var henrikApi = new ValorantApp.HenrikApi(httpClient, NullLogger<BaseValorantProgram>.Instance);

            var program = new BaseValorantProgram(
                new RecordingNotifier(),
                henrikApi,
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
        public async Task TemporaryAccount_ExpiresDuringPollingAndAtStartup()
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
            var temporary = new ValorantUsers("Temp", "NA1", "na", "expiry-tick-74", 740010, expires_at: clock.GetUtcNow().UtcDateTime.AddMinutes(1));
            var permanent = new ValorantUsers("Permanent", "NA1", "na", "expiry-permanent-74", 740011);
            var expiredWhileDown = new ValorantUsers("Old", "NA1", "na", "expiry-down-74", 740012, expires_at: clock.GetUtcNow().UtcDateTime.AddDays(-1));
            ValorantUsersExtension.InsertRow(expiredWhileDown);
            ValorantUsersExtension.InsertRow(temporary);
            ValorantUsersExtension.InsertRow(permanent);
            try
            {
                var (program, handler) = CreateProgram(clock);
                using (program)
                {
                    Assert.IsFalse(program.ContainsValorantUser(expiredWhileDown.Val_puuid));
                    Assert.IsFalse(ValorantUsersExtension.GetRow(expiredWhileDown.Val_puuid)!.Is_active);
                    Assert.IsTrue(program.ContainsValorantUser(temporary.Val_puuid));
                    clock.Set(clock.GetUtcNow().AddMinutes(2));
                    await program.RunPollTickAsync();
                    Assert.IsFalse(program.ContainsValorantUser(temporary.Val_puuid));
                    Assert.IsFalse(ValorantUsersExtension.GetRow(temporary.Val_puuid)!.Is_active);
                    CollectionAssert.DoesNotContain(TakePolled(handler), temporary.Val_puuid);
                    Assert.IsTrue(program.ContainsValorantUser(permanent.Val_puuid));
                    Assert.IsTrue(ValorantUsersExtension.GetRow(permanent.Val_puuid)!.Is_active);
                    clock.Set(clock.GetUtcNow().AddYears(10));
                    await program.RunPollTickAsync();
                    Assert.IsTrue(program.ContainsValorantUser(permanent.Val_puuid));
                    Assert.IsTrue(ValorantUsersExtension.GetRow(permanent.Val_puuid)!.Is_active);
                }
                var (restarted, _) = CreateProgram(clock);
                using (restarted)
                {
                    Assert.IsFalse(restarted.ContainsValorantUser(temporary.Val_puuid));
                    Assert.IsTrue(restarted.ContainsValorantUser(permanent.Val_puuid));
                }
            }
            finally
            {
                CleanupUsers(new[] { temporary, permanent, expiredWhileDown });
            }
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

                    // Tick 3 (t=60s): 11..20, then 01..05 (exact old FIFO wrap order)
                    clock.Set(clock.GetUtcNow().AddSeconds(30));
                    var expectedTick3 = Enumerable.Range(11, 10)
                        .Concat(Enumerable.Range(1, 5))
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
                    await program.ReloadFromDB();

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

        [TestMethod]
        public async Task PollCursor_31Users_FrozenClock_PreservesFifoOver4Ticks()
        {
            var users = SeedUsers("cursor-31", 31);
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));

            try
            {
                var (program, handler) = CreateProgram(clock);
                using (program)
                {
                    var expectedBatches = new[]
                    {
                        Enumerable.Range(1, 15).ToList(),
                        Enumerable.Range(16, 15).ToList(),
                        new[] { 31 }.Concat(Enumerable.Range(1, 14)).ToList(),
                        Enumerable.Range(15, 15).ToList(),
                    };

                    foreach (var expectedNums in expectedBatches)
                    {
                        var expectedPuuids = expectedNums.Select(i => $"cursor-31-puuid-{i:D2}").ToList();
                        CollectionAssert.AreEqual(
                            expectedPuuids,
                            ValorantUsersExtension.GetNextUsersToPoll(15).Select(u => u.Val_puuid).ToList());

                        await program.RunPollTickAsync();
                        var actual = TakePolled(handler);
                        CollectionAssert.AreEquivalent(expectedPuuids, actual);
                    }
                }
            }
            finally
            {
                CleanupUsers(users);
            }
        }

        [TestMethod]
        public async Task PollCursor_EachUserPolledOncePerCycle()
        {
            var users = SeedUsers("cursor-cycle", 31);
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));

            try
            {
                var (program, handler) = CreateProgram(clock);
                using (program)
                {
                    // The HTTP calls inside one tick run concurrently, so the order within a tick is not
                    // fixed: compare per-tick sets, never a slice of the flattened list.
                    var ticks = new List<List<string>>();
                    for (int tick = 0; tick < 3; tick++)
                    {
                        await program.RunPollTickAsync();
                        ticks.Add(TakePolled(handler).ToList());
                        clock.Set(clock.GetUtcNow().AddSeconds(30));
                    }

                    // Ticks 1 and 2 poll 30 different users; tick 3 must start the 31st user before any repeat.
                    var firstTwo = ticks[0].Concat(ticks[1]).ToList();
                    Assert.AreEqual(30, firstTwo.Distinct().Count(), "Every user must be polled once per cycle before any user repeats");
                    var all = users.Select(u => u.Val_puuid).ToList();
                    var remaining = all.Except(firstTwo).ToList();
                    Assert.AreEqual(1, remaining.Count);
                    CollectionAssert.Contains(ticks[2], remaining[0]);
                    Assert.AreEqual(15, ticks[2].Count);
                }
            }
            finally
            {
                CleanupUsers(users);
            }
        }

        [TestMethod]
        public async Task PollCursor_CursorUpdateThrows_RecapIsStillPosted()
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
            DateTime matchTime = clock.GetUtcNow().UtcDateTime.AddMinutes(-30);

            string fixturePath = File.Exists(Path.Combine("../../../MockJsonResponse", "Matches_10_31_2023.json"))
                ? Path.Combine("../../../MockJsonResponse", "Matches_10_31_2023.json")
                : Path.Combine(AppContext.BaseDirectory, "../../../MockJsonResponse", "Matches_10_31_2023.json");
            var root = JObject.Parse(File.ReadAllText(fixturePath));
            var metadata = root["data"]![0]!["metadata"]!;
            string matchId = metadata["matchid"]!.ToString();
            metadata["game_start"] = new DateTimeOffset(matchTime).ToUnixTimeSeconds();
            metadata["game_start_patched"] = matchTime.ToString("dddd, MMMM d, yyyy h:mm tt", CultureInfo.InvariantCulture);
            string fixtureJson = root.ToString(Newtonsoft.Json.Formatting.None);

            const string puuid = "aaaaaaaa-0000-4000-8000-000000000501";
            const ulong discordId = 111222333UL;
            const ulong channelId = 987654321UL;

            ValorantUsersExtension.InsertRow(new ValorantUsers("Player01", "NA1", "na", puuid, discordId));
            ValorantChannelMappingsExtension.InsertRow(new ValorantChannelMappings(puuid, channelId));

            try
            {
                var handler = new MatchesStubHandler(fixtureJson);
                var httpClient = new HttpClient(new LegacyWireHandler(handler)) { BaseAddress = new Uri("https://api.henrikdev.xyz/valorant/") };
                var logger = new ListLogger<BaseValorantProgram>();
                var henrikApi = new ValorantApp.HenrikApi(httpClient, logger);

                var notifier = new RecordingNotifier();
                using var program = new BaseValorantProgram(notifier, henrikApi, logger, clock);
                program.PersistPollCursor = (_, _, _) => throw new SqliteException("database is locked", 5);

                await program.RunPollTickAsync();

                Assert.AreEqual(1, notifier.Sent.Count, "Match recap must still be posted if cursor update fails");
                Assert.IsTrue(MatchesExtension.MatchIdExists(matchId));
                Assert.IsTrue(logger.Lines.Any(l => l.Contains("updating poll cursor") && l.Contains("database is locked")));
            }
            finally
            {
                DevToolsExtension.DeleteMatchEverywhere(matchId);
                ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(puuid, channelId));
                ValorantUsersExtension.DeleteRow(puuid, discordId);
            }
        }

        private sealed class MatchesStubHandler(string matchesJson) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string url = request.RequestUri?.ToString() ?? string.Empty;
                if (url.Contains("v4/by-puuid/matches", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(matchesJson, System.Text.Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{\"status\":404}", System.Text.Encoding.UTF8, "application/json")
                });
            }
        }
    }
}
