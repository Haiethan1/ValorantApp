using System.Globalization;
using System.Net;
using System.Net.Http.Headers;

namespace ValorantApp.GenericUtils
{
    public sealed class HenrikRateLimiter
    {
        internal static readonly TimeSpan Window = TimeSpan.FromSeconds(60);
        internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(60);
        internal static readonly TimeSpan DefaultCallBudget = TimeSpan.FromSeconds(30);

        private readonly TimeProvider _clock;
        private readonly int _maxPerMinute;
        private readonly object _lock = new();
        private readonly Queue<long> _timestamps = new();
        private bool _hasPause;
        private long _pauseStartTimestamp;
        private TimeSpan _pauseDuration;

        public HenrikRateLimiter(TimeProvider clock, int maxPerMinute)
        {
            ArgumentNullException.ThrowIfNull(clock);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPerMinute);

            _clock = clock;
            _maxPerMinute = maxPerMinute;
        }

        internal TimeProvider Clock => _clock;

        internal void PauseFor(TimeSpan duration)
        {
            if (duration <= TimeSpan.Zero)
            {
                return;
            }

            if (duration > MaxWait)
            {
                duration = MaxWait;
            }

            lock (_lock)
            {
                long now = _clock.GetTimestamp();
                TimeSpan currentRemaining = GetRemainingPauseLocked(now);
                if (duration > currentRemaining)
                {
                    _hasPause = true;
                    _pauseStartTimestamp = now;
                    _pauseDuration = duration;
                }
            }
        }

        internal async Task<TimeSpan?> AcquireAsync(TimeSpan remainingBudget, CancellationToken cancellationToken)
        {
            TimeSpan totalWaited = TimeSpan.Zero;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                TimeSpan wait;
                lock (_lock)
                {
                    long now = _clock.GetTimestamp();
                    PruneLocked(now);

                    TimeSpan pauseRemaining = GetRemainingPauseLocked(now);
                    TimeSpan windowWait = _timestamps.Count >= _maxPerMinute
                        ? Window - _clock.GetElapsedTime(_timestamps.Peek(), now)
                        : TimeSpan.Zero;
                    if (windowWait < TimeSpan.Zero)
                    {
                        windowWait = TimeSpan.Zero;
                    }

                    wait = pauseRemaining > windowWait ? pauseRemaining : windowWait;
                    if (wait == TimeSpan.Zero)
                    {
                        _timestamps.Enqueue(now);
                        return totalWaited;
                    }
                }

                if (wait > MaxWait)
                {
                    wait = MaxWait;
                }

                if (totalWaited + wait > remainingBudget)
                {
                    return null;
                }

                long delayStart = _clock.GetTimestamp();
                await Task.Delay(wait, _clock, cancellationToken).ConfigureAwait(false);
                TimeSpan actual = _clock.GetElapsedTime(delayStart, _clock.GetTimestamp());
                totalWaited += actual > wait ? actual : wait;
            }
        }

        internal Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
            Task.Delay(delay, _clock, cancellationToken);

        private void PruneLocked(long now)
        {
            while (_timestamps.Count > 0 && _clock.GetElapsedTime(_timestamps.Peek(), now) >= Window)
            {
                _timestamps.Dequeue();
            }
        }

        private TimeSpan GetRemainingPauseLocked(long now)
        {
            if (!_hasPause)
            {
                return TimeSpan.Zero;
            }

            TimeSpan elapsed = _clock.GetElapsedTime(_pauseStartTimestamp, now);
            TimeSpan remaining = _pauseDuration - elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                _hasPause = false;
                return TimeSpan.Zero;
            }

            return remaining;
        }
    }

    public sealed class HenrikRateLimitHandler : DelegatingHandler
    {
        private const int MaxRetries = 2;
        private static readonly TimeSpan[] BackoffDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

        private readonly HenrikRateLimiter _limiter;
        private readonly TimeSpan _callBudget;

        public HenrikRateLimitHandler(HenrikRateLimiter limiter)
            : this(limiter, HenrikRateLimiter.DefaultCallBudget)
        {
        }

        internal HenrikRateLimitHandler(HenrikRateLimiter limiter, TimeSpan callBudget)
        {
            ArgumentNullException.ThrowIfNull(limiter);
            _limiter = limiter;
            _callBudget = callBudget;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            TimeSpan totalWaited = TimeSpan.Zero;

            for (int attempt = 0; attempt <= MaxRetries; attempt++)
            {
                TimeSpan remainingBudget = _callBudget - totalWaited;
                TimeSpan? permitWait = await _limiter.AcquireAsync(remainingBudget, cancellationToken).ConfigureAwait(false);
                if (permitWait is null)
                {
                    return CreateSyntheticTooManyRequests();
                }

                totalWaited += permitWait.Value;

                HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

                int statusCode = (int)response.StatusCode;
                bool is429 = response.StatusCode == HttpStatusCode.TooManyRequests;
                bool is5xx = statusCode >= 500 && statusCode <= 599;

                if (response.IsSuccessStatusCode)
                {
                    if (TryGetRateLimitRemaining(response.Headers, out int remaining) &&
                        remaining == 0 &&
                        TryGetRateLimitReset(response.Headers, out TimeSpan resetWait))
                    {
                        _limiter.PauseFor(CapWait(resetWait));
                    }

                    return response;
                }

                if (!is429 && !is5xx)
                {
                    return response;
                }

                TimeSpan wait = CapWait(ResolveRetryWait(response.Headers, is5xx, attempt));
                if (is429)
                {
                    _limiter.PauseFor(wait);
                }

                if (attempt >= MaxRetries || totalWaited + wait > _callBudget)
                {
                    return response;
                }

                response.Dispose();

                if (wait > TimeSpan.Zero)
                {
                    await _limiter.DelayAsync(wait, cancellationToken).ConfigureAwait(false);
                    totalWaited += wait;
                }
            }

            return CreateSyntheticTooManyRequests();
        }

        private TimeSpan ResolveRetryWait(HttpResponseHeaders headers, bool is5xx, int attempt)
        {
            if (headers.RetryAfter?.Delta is TimeSpan delta && delta >= TimeSpan.Zero)
            {
                return delta;
            }

            if (headers.RetryAfter?.Date is DateTimeOffset date)
            {
                TimeSpan until = date - _limiter.Clock.GetUtcNow();
                if (until >= TimeSpan.Zero)
                {
                    return until;
                }
            }

            bool allowReset = !is5xx || (TryGetRateLimitRemaining(headers, out int remaining) && remaining == 0);
            if (allowReset && TryGetRateLimitReset(headers, out TimeSpan reset))
            {
                return reset;
            }

            return attempt < BackoffDelays.Length ? BackoffDelays[attempt] : BackoffDelays[^1];
        }

        private static TimeSpan CapWait(TimeSpan wait)
        {
            if (wait < TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }

            return wait > HenrikRateLimiter.MaxWait ? HenrikRateLimiter.MaxWait : wait;
        }

        private static bool TryGetRateLimitRemaining(HttpResponseHeaders headers, out int remaining)
        {
            remaining = -1;
            if (!headers.TryGetValues("x-ratelimit-remaining", out IEnumerable<string>? values))
            {
                return false;
            }

            string? raw = values.FirstOrDefault()?.Trim();
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out remaining) && remaining >= 0;
        }

        private static bool TryGetRateLimitReset(HttpResponseHeaders headers, out TimeSpan reset)
        {
            reset = TimeSpan.Zero;
            if (!headers.TryGetValues("x-ratelimit-reset", out IEnumerable<string>? values))
            {
                return false;
            }

            string? raw = values.FirstOrDefault()?.Trim();
            if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds) || seconds < 0)
            {
                return false;
            }

            reset = seconds >= (long)HenrikRateLimiter.MaxWait.TotalSeconds
                ? HenrikRateLimiter.MaxWait
                : TimeSpan.FromSeconds(seconds);
            return true;
        }

        private static HttpResponseMessage CreateSyntheticTooManyRequests() =>
            new(HttpStatusCode.TooManyRequests)
            {
                ReasonPhrase = "Rate limit wait budget exceeded",
                Content = new StringContent(string.Empty),
            };
    }
}
