using Discord;
using Discord.Net;
using Microsoft.Extensions.Logging;
using System.Diagnostics.Metrics;
using System.Net;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;

namespace ValorantApp.DiscordBot
{
    /// <summary>
    /// Claims due outbox rows, sends them through <see cref="IDiscordNotifier"/>, and records
    /// delivery outcomes with at-least-once semantics, exponential backoff, and dead-lettering.
    /// </summary>
    public sealed class OutboxDispatcher
    {
        public const int DefaultMaxAttempts = 8;
        public static readonly TimeSpan DefaultLeaseTimeout = TimeSpan.FromMinutes(5);
        public static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(30);
        public static readonly TimeSpan DeadRetention = TimeSpan.FromDays(90);
        private static readonly TimeSpan PruneInterval = TimeSpan.FromDays(1);
        private static readonly TimeSpan BaseRetryDelay = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(1);

        private readonly IDiscordNotifier _notifier;
        private readonly ILogger _logger;
        private readonly TimeProvider _timeProvider;
        private readonly Counter<long>? _sendsCounter;
        private readonly Histogram<double>? _recapDelayHistogram;
        private readonly int _maxAttempts;
        private readonly TimeSpan _leaseTimeout;
        private DateTime _lastPruneUtc = DateTime.MinValue;

        public OutboxDispatcher(
            IDiscordNotifier notifier,
            ILogger logger,
            TimeProvider? timeProvider = null,
            Counter<long>? sendsCounter = null,
            int maxAttempts = DefaultMaxAttempts,
            TimeSpan? leaseTimeout = null,
            Histogram<double>? recapDelayHistogram = null)
        {
            _notifier = notifier;
            _logger = logger;
            _timeProvider = timeProvider ?? TimeProvider.System;
            _sendsCounter = sendsCounter;
            _recapDelayHistogram = recapDelayHistogram;
            _maxAttempts = maxAttempts;
            _leaseTimeout = leaseTimeout ?? DefaultLeaseTimeout;
        }

        private DateTime NowUtc => _timeProvider.GetUtcNow().UtcDateTime;

        public static TimeSpan ComputeBackoff(int attempts)
        {
            double seconds = Math.Min(MaxRetryDelay.TotalSeconds, BaseRetryDelay.TotalSeconds * Math.Pow(2, Math.Max(0, attempts - 1)));
            return TimeSpan.FromSeconds(seconds);
        }

        public static bool IsNonRetryable(Exception ex)
        {
            if (ex is HttpException httpEx)
            {
                if (httpEx.DiscordCode is DiscordErrorCode.UnknownChannel
                    or DiscordErrorCode.MissingPermissions
                    or DiscordErrorCode.CannotSendMessageToUser)
                {
                    return true;
                }

                if (httpEx.HttpCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Claims and processes all currently due rows. Returns the number of rows attempted.
        /// </summary>
        public async Task<int> DispatchDueAsync(CancellationToken cancellationToken = default)
        {
            PruneIfDue();
            int attempted = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                Outbox? row = OutboxExtension.ClaimNextDueRow(NowUtc, _leaseTimeout, _maxAttempts);
                if (row == null)
                {
                    break;
                }

                attempted++;
                await ProcessClaimedRowAsync(row);
            }

            return attempted;
        }

        private async Task ProcessClaimedRowAsync(Outbox row)
        {
            if (row.Kind is not (Outbox.KindMatchRecap or Outbox.KindRankChange or Outbox.KindDailyReport))
            {
                string error = $"Unknown outbox kind '{row.Kind}'.";
                OutboxExtension.MarkDead(row.Id, row.Attempts, error);
                RecordOutcome("dead");
                _logger.LogError($"Outbox row {row.Id} marked dead: {error}");
                return;
            }

            OutboxEmbedPayload? payload;
            try
            {
                payload = OutboxEmbedPayload.FromJson(row.Payload_json);
                if (payload == null)
                {
                    throw new InvalidOperationException("Deserialized outbox payload was null.");
                }
            }
            catch (Exception ex)
            {
                OutboxExtension.MarkDead(row.Id, row.Attempts, ex.Message);
                RecordOutcome("dead");
                _logger.LogError(ex, $"Outbox row {row.Id} ({row.Kind}) has invalid payload and was marked dead.");
                return;
            }

            try
            {
                await _notifier.SendEmbedAsync(row.Target_channel_id, payload.Text, payload.ToEmbedBuilder());
                DateTimeOffset sentAt = _timeProvider.GetUtcNow();
                OutboxExtension.MarkSent(row.Id, row.Attempts, sentAt.UtcDateTime);
                RecordOutcome("sent");
                if (row.Kind == Outbox.KindMatchRecap && payload.MatchEndUnix is long matchEndUnix)
                {
                    double delaySeconds = (sentAt - DateTimeOffset.FromUnixTimeSeconds(matchEndUnix)).TotalSeconds;
                    _recapDelayHistogram?.Record(Math.Max(0, delaySeconds));
                }
            }
            catch (Exception ex)
            {
                if (IsNonRetryable(ex) || row.Attempts >= _maxAttempts)
                {
                    OutboxExtension.MarkDead(row.Id, row.Attempts, ex.Message);
                    RecordOutcome("dead");
                    _logger.LogError(ex, $"Outbox row {row.Id} ({row.Kind}) marked dead after {row.Attempts} attempt(s): {ex.Message}");
                }
                else
                {
                    DateTime nextAttempt = NowUtc.Add(ComputeBackoff(row.Attempts));
                    OutboxExtension.MarkRetry(row.Id, row.Attempts, nextAttempt, ex.Message);
                    RecordOutcome("retry");
                    _logger.LogWarning(ex, $"Outbox row {row.Id} ({row.Kind}) failed on attempt {row.Attempts}; retrying at {nextAttempt:O}: {ex.Message}");
                }
            }
        }

        private void PruneIfDue()
        {
            DateTime now = NowUtc;
            if (_lastPruneUtc != DateTime.MinValue && now - _lastPruneUtc < PruneInterval)
            {
                return;
            }

            _lastPruneUtc = now;
            try
            {
                int pruned = OutboxExtension.PruneSent(now, DefaultRetention);
                if (pruned > 0)
                {
                    _logger.LogInformation($"Outbox pruned {pruned} sent row(s) older than {DefaultRetention.TotalDays:0} days.");
                }

                int prunedDead = OutboxExtension.PruneDead(now, DeadRetention);
                if (prunedDead > 0)
                {
                    _logger.LogWarning($"Outbox pruned {prunedDead} dead row(s) older than {DeadRetention.TotalDays:0} days.");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Outbox prune failed: {ex.Message}");
            }
        }

        private void RecordOutcome(string outcome)
        {
            _sendsCounter?.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
        }
    }
}
