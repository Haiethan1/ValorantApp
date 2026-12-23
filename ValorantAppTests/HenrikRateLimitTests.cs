using System.Net;
using System.Net.Http.Headers;
using ValorantApp.GenericUtils;

namespace ValorantAppTests
{
    [TestClass]
    public class HenrikRateLimitTests
    {
        private static HttpResponseMessage Ok() =>
            new(HttpStatusCode.OK) { Content = new StringContent("{}") };

        private static HttpResponseMessage Status(HttpStatusCode code) =>
            new(code) { Content = new StringContent("{}") };

        private static HttpClient CreateClient(HenrikRateLimiter limiter, Func<HttpRequestMessage, int, HttpResponseMessage> responder, out List<long> timestamps, TimeProvider? clock = null)
        {
            var recorded = new List<long>();
            timestamps = recorded;
            var stub = new StubHandler(req =>
            {
                int index;
                lock (recorded)
                {
                    index = recorded.Count;
                    recorded.Add((clock ?? limiter.Clock).GetTimestamp());
                }
                return responder(req, index);
            });
            var handler = new HenrikRateLimitHandler(limiter) { InnerHandler = stub };
            return new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        }

        [TestMethod]
        public async Task TwoHandlersSharingLimiter_NeverExceedMaxPerMinuteInAnyWindow()
        {
            var clock = new AutoAdvancingTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var limiter = new HenrikRateLimiter(clock, maxPerMinute: 3);

            var timestamps = new List<long>();
            var stub = new StubHandler(_ =>
            {
                lock (timestamps)
                {
                    timestamps.Add(clock.GetTimestamp());
                }
                return Ok();
            });
            using var client1 = new HttpClient(new HenrikRateLimitHandler(limiter) { InnerHandler = stub }) { BaseAddress = new Uri("https://example.test/") };
            using var client2 = new HttpClient(new HenrikRateLimitHandler(limiter) { InnerHandler = stub }) { BaseAddress = new Uri("https://example.test/") };

            // First 3 succeed immediately within the same window.
            using var r1 = await client1.GetAsync("a");
            using var r2 = await client2.GetAsync("b");
            using var r3 = await client1.GetAsync("c");
            Assert.AreEqual(HttpStatusCode.OK, r1.StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, r2.StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, r3.StatusCode);
            Assert.AreEqual(0, clock.RecordedDelays.Count);

            // Next 2 exceed the 30s per-call budget while the 60s window is full, so synthetic 429 is returned without sleeping.
            using var r4 = await client2.GetAsync("d");
            Assert.AreEqual(HttpStatusCode.TooManyRequests, r4.StatusCode);
            Assert.AreEqual(0, clock.RecordedDelays.Count);

            // Advance 40s so the remaining window wait is 20s (within the 30s budget).
            clock.Advance(TimeSpan.FromSeconds(40));
            using var r5 = await client2.GetAsync("e");
            using var r6 = await client1.GetAsync("f");
            Assert.AreEqual(HttpStatusCode.OK, r5.StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, r6.StatusCode);

            Assert.AreEqual(5, timestamps.Count);
            for (int i = 3; i < timestamps.Count; i++)
            {
                TimeSpan span = clock.GetElapsedTime(timestamps[i - 3], timestamps[i]);
                Assert.IsTrue(span >= TimeSpan.FromSeconds(60), $"Window violation at index {i}: {span}");
            }
        }

        [TestMethod]
        public async Task RetryAfter_Seconds_WaitsSpecifiedDuration()
        {
            var clock = new AutoAdvancingTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var limiter = new HenrikRateLimiter(clock, maxPerMinute: 10);
            using var client = CreateClient(limiter, (_, i) =>
            {
                if (i == 0)
                {
                    var resp = Status(HttpStatusCode.TooManyRequests);
                    resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(5));
                    return resp;
                }
                return Ok();
            }, out var timestamps, clock);

            using var result = await client.GetAsync("test");

            Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
            Assert.AreEqual(2, timestamps.Count);
            Assert.AreEqual(TimeSpan.FromSeconds(5), clock.RecordedDelays.Single());
        }

        [TestMethod]
        public async Task RetryAfter_Date_WaitsRelativeToClockUtcNow()
        {
            var start = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
            var clock = new AutoAdvancingTimeProvider(start);
            var limiter = new HenrikRateLimiter(clock, maxPerMinute: 10);
            using var client = CreateClient(limiter, (_, i) =>
            {
                if (i == 0)
                {
                    var resp = Status(HttpStatusCode.TooManyRequests);
                    resp.Headers.RetryAfter = new RetryConditionHeaderValue(start.AddSeconds(7));
                    return resp;
                }
                return Ok();
            }, out var timestamps, clock);

            using var result = await client.GetAsync("test");

            Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
            Assert.AreEqual(2, timestamps.Count);
            Assert.AreEqual(TimeSpan.FromSeconds(7), clock.RecordedDelays.Single());
        }

        [TestMethod]
        public async Task RateLimitResetOnly_WaitsSpecifiedSeconds()
        {
            var clock = new AutoAdvancingTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var limiter = new HenrikRateLimiter(clock, maxPerMinute: 10);
            using var client = CreateClient(limiter, (_, i) =>
            {
                if (i == 0)
                {
                    var resp = Status(HttpStatusCode.TooManyRequests);
                    resp.Headers.Add("x-ratelimit-reset", "4");
                    return resp;
                }
                return Ok();
            }, out var timestamps, clock);

            using var result = await client.GetAsync("test");

            Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
            Assert.AreEqual(2, timestamps.Count);
            Assert.AreEqual(TimeSpan.FromSeconds(4), clock.RecordedDelays.Single());
        }

        [TestMethod]
        public async Task NoHeaders_UsesBackoff1sThen2s()
        {
            var clock = new AutoAdvancingTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var limiter = new HenrikRateLimiter(clock, maxPerMinute: 10);
            using var client = CreateClient(limiter, (_, i) => i < 2 ? Status(HttpStatusCode.TooManyRequests) : Ok(), out var timestamps, clock);

            using var result = await client.GetAsync("test");

            Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
            Assert.AreEqual(3, timestamps.Count);
            CollectionAssert.AreEqual(
                new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) },
                clock.RecordedDelays);
        }

        [TestMethod]
        public async Task MalformedAndNegativeHeaders_FallBackToBackoff()
        {
            var clock = new AutoAdvancingTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var limiter = new HenrikRateLimiter(clock, maxPerMinute: 10);
            using var client = CreateClient(limiter, (_, i) =>
            {
                if (i == 0)
                {
                    var resp = Status(HttpStatusCode.TooManyRequests);
                    resp.Headers.TryAddWithoutValidation("Retry-After", "not-a-date-or-int");
                    resp.Headers.TryAddWithoutValidation("x-ratelimit-reset", "-5");
                    return resp;
                }
                if (i == 1)
                {
                    var resp = Status(HttpStatusCode.TooManyRequests);
                    resp.Headers.TryAddWithoutValidation("Retry-After", "-10");
                    resp.Headers.TryAddWithoutValidation("x-ratelimit-reset", "abc");
                    return resp;
                }
                return Ok();
            }, out var timestamps, clock);

            using var result = await client.GetAsync("test");

            Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
            Assert.AreEqual(3, timestamps.Count);
            CollectionAssert.AreEqual(
                new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) },
                clock.RecordedDelays);
        }

        [TestMethod]
        public async Task FiveHundred_RetriedWithResetOnlyWhenRemainingIsZero()
        {
            var clock = new AutoAdvancingTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var limiter = new HenrikRateLimiter(clock, maxPerMinute: 10);
            using var client = CreateClient(limiter, (_, i) =>
            {
                if (i == 0)
                {
                    var resp = Status(HttpStatusCode.InternalServerError);
                    resp.Headers.Add("x-ratelimit-remaining", "5");
                    resp.Headers.Add("x-ratelimit-reset", "9");
                    return resp;
                }
                if (i == 1)
                {
                    var resp = Status(HttpStatusCode.BadGateway);
                    resp.Headers.Add("x-ratelimit-remaining", "0");
                    resp.Headers.Add("x-ratelimit-reset", "6");
                    return resp;
                }
                return Ok();
            }, out var timestamps, clock);

            using var result = await client.GetAsync("test");

            Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
            Assert.AreEqual(3, timestamps.Count);
            CollectionAssert.AreEqual(
                new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(6) },
                clock.RecordedDelays);
        }

        [TestMethod]
        public async Task GivesUpAfterExactlyThreeAttempts()
        {
            var clock = new AutoAdvancingTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var limiter = new HenrikRateLimiter(clock, maxPerMinute: 10);
            using var client = CreateClient(limiter, (_, _) => Status(HttpStatusCode.ServiceUnavailable), out var timestamps, clock);

            using var result = await client.GetAsync("test");

            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, result.StatusCode);
            Assert.AreEqual(3, timestamps.Count);
            CollectionAssert.AreEqual(
                new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) },
                clock.RecordedDelays);
        }

        [TestMethod]
        public async Task WaitLongerThanBudget_Returns429WithoutSleeping()
        {
            var clock = new AutoAdvancingTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var limiter = new HenrikRateLimiter(clock, maxPerMinute: 10);
            using var client = CreateClient(limiter, (_, _) =>
            {
                var resp = Status(HttpStatusCode.TooManyRequests);
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
                return resp;
            }, out var timestamps, clock);

            using var result = await client.GetAsync("test");

            Assert.AreEqual(HttpStatusCode.TooManyRequests, result.StatusCode);
            Assert.AreEqual(1, timestamps.Count);
            Assert.AreEqual(0, clock.RecordedDelays.Count);
        }

        [TestMethod]
        public async Task TooManyRequests_PausesSecondCaller()
        {
            var clock = new AutoAdvancingTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var limiter = new HenrikRateLimiter(clock, maxPerMinute: 10);
            var firstResp = Status(HttpStatusCode.TooManyRequests);
            firstResp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));

            var stub = new StubHandler(_ => firstResp);
            using var client1 = new HttpClient(new HenrikRateLimitHandler(limiter) { InnerHandler = stub }) { BaseAddress = new Uri("https://example.test/") };

            // First caller gets 429 with 45s (> 30s budget), pauses shared limiter for 45s, returns 429 without sleeping.
            using var r1 = await client1.GetAsync("a");
            Assert.AreEqual(HttpStatusCode.TooManyRequests, r1.StatusCode);

            // Second caller sees the shared pause of 45s (> 30s budget) and gets synthetic 429 without sending or sleeping.
            int secondSent = 0;
            using var client2Tracked = new HttpClient(new HenrikRateLimitHandler(limiter)
            {
                InnerHandler = new StubHandler(_ => { secondSent++; return Ok(); })
            })
            { BaseAddress = new Uri("https://example.test/") };

            using var r2 = await client2Tracked.GetAsync("b");
            Assert.AreEqual(HttpStatusCode.TooManyRequests, r2.StatusCode);
            Assert.AreEqual(0, secondSent);

            // After 45s pass, second caller succeeds.
            clock.Advance(TimeSpan.FromSeconds(45));
            using var r3 = await client2Tracked.GetAsync("c");
            Assert.AreEqual(HttpStatusCode.OK, r3.StatusCode);
            Assert.AreEqual(1, secondSent);
        }

        [TestMethod]
        public async Task CancellingMidWait_ThrowsOperationCanceledException()
        {
            var clock = new AutoAdvancingTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
            {
                HoldTimers = true,
            };
            var limiter = new HenrikRateLimiter(clock, maxPerMinute: 10);
            using var client = CreateClient(limiter, (_, _) =>
            {
                var resp = Status(HttpStatusCode.TooManyRequests);
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(10));
                return resp;
            }, out _, clock);

            using var cts = new CancellationTokenSource();
            Task<HttpResponseMessage> call = client.GetAsync("test", cts.Token);
            await clock.TimerCreated.Task;
            cts.Cancel();

            await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => call);
        }

        private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(responder(request));
        }

        private sealed class AutoAdvancingTimeProvider : TimeProvider
        {
            private readonly DateTimeOffset _startUtc;
            private long _ticks;
            private readonly object _lock = new();
            private readonly List<TimeSpan> _recordedDelays = new();

            public AutoAdvancingTimeProvider(DateTimeOffset startUtc)
            {
                _startUtc = startUtc;
            }

            public bool HoldTimers { get; set; }
            public TaskCompletionSource TimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public List<TimeSpan> RecordedDelays
            {
                get
                {
                    lock (_lock)
                    {
                        return _recordedDelays.ToList();
                    }
                }
            }

            public override long TimestampFrequency => TimeSpan.TicksPerSecond;

            public override long GetTimestamp() => Interlocked.Read(ref _ticks);

            public override DateTimeOffset GetUtcNow() => _startUtc + TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

            public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);

            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                var timer = new FakeTimer(this, callback, state);
                timer.Change(dueTime, period);
                return timer;
            }

            private void RecordDelay(TimeSpan dueTime)
            {
                if (dueTime > TimeSpan.Zero)
                {
                    lock (_lock)
                    {
                        _recordedDelays.Add(dueTime);
                    }
                }
            }

            private sealed class FakeTimer(AutoAdvancingTimeProvider owner, TimerCallback callback, object? state) : ITimer
            {
                private bool _disposed;

                public bool Change(TimeSpan dueTime, TimeSpan period)
                {
                    if (_disposed || dueTime == Timeout.InfiniteTimeSpan || dueTime < TimeSpan.Zero)
                    {
                        return true;
                    }

                    owner.RecordDelay(dueTime);

                    if (owner.HoldTimers)
                    {
                        owner.TimerCreated.TrySetResult();
                        return true;
                    }

                    owner.Advance(dueTime);
                    ThreadPool.UnsafeQueueUserWorkItem(_ =>
                    {
                        if (!_disposed)
                        {
                            callback(state);
                        }
                    }, null);
                    return true;
                }

                public void Dispose() => _disposed = true;

                public ValueTask DisposeAsync()
                {
                    _disposed = true;
                    return ValueTask.CompletedTask;
                }
            }
        }
    }
}
