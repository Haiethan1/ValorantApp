using Discord;
using Discord.WebSocket;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.DiscordBot;
using ValorantApp.GenericExtensions;
using ValorantApp.GenericUtils;
using ValorantApp.HenrikJson;
using ValorantApp.Valorant.Enums;
using ValorantApp.Valorant.Helpers;

namespace ValorantApp.Valorant
{
    public class BaseValorantProgram : IDisposable
    {
        private readonly IHenrikApi _henrikApi;
        private readonly IDiscordNotifier _notifier;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger<BaseValorantProgram> Logger;
        private readonly bool _outboxEnabled;
        private readonly OutboxDispatcher _outboxDispatcher;
        private readonly RrUpdates _rrUpdates;
        private readonly PollLoop _pollLoop;
        private readonly RecapEmbeds _recapEmbeds;
        private readonly MatchProcessor _matchProcessor;

        /// <summary>Current UTC time from the injected clock (the system clock in production).</summary>
        internal DateTime NowUtc => _timeProvider.GetUtcNow().UtcDateTime;
        internal void AllowDevMatchRecap(string matchId) => _matchProcessor.AllowDevMatchRecap(matchId);

        // Scraped at /metrics (#176). No names, PUUIDs or channel IDs in labels.
        internal Meter Meter { get; } = new("ValorantApp");
        private readonly Histogram<double> _tickDuration, _recapDelay;
        private readonly Counter<long> _matchesFound, _pollFailures, _sendFailures, _outboxSends;
        private Action? _touchExternalCounters;

        [ActivatorUtilitiesConstructor]
        public BaseValorantProgram(IDiscordNotifier notifier, IHenrikApi henrikApi, ILogger<BaseValorantProgram> logger, TimeProvider? timeProvider = null)
            : this(notifier, henrikApi, logger, timeProvider, AppConfig.Current.OutboxEnabled)
        {
        }

        internal BaseValorantProgram(IDiscordNotifier notifier, IHenrikApi henrikApi, ILogger<BaseValorantProgram> logger, TimeProvider? timeProvider, bool outboxEnabled)
        {
            _henrikApi = henrikApi;
            _notifier = notifier;
            _timeProvider = timeProvider ?? TimeProvider.System;
            Logger = logger;
            _recapEmbeds = new RecapEmbeds(logger);
            _outboxEnabled = outboxEnabled;
            _tickDuration = Meter.CreateHistogram<double>("poll.tick.duration", "s");
            _recapDelay = Meter.CreateHistogram<double>("match.recap.delay", "s");
            _matchesFound = Meter.CreateCounter<long>("matches.found");
            _pollFailures = Meter.CreateCounter<long>("poll.player.failures");
            _sendFailures = Meter.CreateCounter<long>("discord.send.failures");
            _outboxSends = Meter.CreateCounter<long>("outbox.sends");
            _rrUpdates = new RrUpdates(_notifier, Logger, _timeProvider, () => _users, SendOrEnqueueRankChangeAsync);
            _outboxDispatcher = new OutboxDispatcher(_notifier, Logger, _timeProvider, _outboxSends, recapDelayHistogram: _recapDelay, rrUpdateHandler: _rrUpdates.ProcessRrUpdateAsync);

            _pollLoop = new PollLoop(Logger, SendScheduledMessage);
            _matchProcessor = new MatchProcessor(_henrikApi, _notifier, Logger, _timeProvider, _outboxEnabled, _sendFailures, _recapDelay, _pollLoop, _recapEmbeds,
                () => _users, () => _usersLoaded, GetValorantUser, (u, n, p) => PersistPollCursor(u, n, p), UpdateCurrentTierAllUsers, UsersPerTick);

            // Read on the scrape thread, so it keeps rising while the poller is hung.
            Meter.CreateObservableGauge("poll.seconds.since.last.tick", () => _pollLoop.SecondsSinceLastTick());
            Meter.CreateObservableGauge("players.tracked", () => _users.Count);
            // Read from the database so it survives restarts and picks up the CronJob process (#319).
            try
            {
                DailyReportStatusExtension.SeedLastSuccess(_timeProvider.GetUtcNow().ToUnixTimeSeconds());
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Could not seed daily_report_status on startup.");
            }
            Meter.CreateObservableGauge("daily.report.last.success.timestamp", () =>
            {
                try
                {
                    long? v = DailyReportStatusExtension.GetLastSuccess();
                    _dailyLastSuccessReadFailed = false;
                    return v.HasValue ? new[] { new Measurement<long>(v.Value) } : Array.Empty<Measurement<long>>();
                }
                catch (Exception ex)
                {
                    if (!_dailyLastSuccessReadFailed)
                    {
                        _dailyLastSuccessReadFailed = true;
                        Logger.LogWarning(ex, "Could not read daily_report_status.");
                    }
                    return Array.Empty<Measurement<long>>();
                }
            });
            _matchProcessor.LastMatchFoundUnix = MatchesExtension.GetLatestMatchEndUnix() ?? 0;
            Meter.CreateObservableGauge("match.last.found.timestamp", () =>
            {
                long v = _matchProcessor.LastMatchFoundUnix;
                return v > 0 ? new[] { new Measurement<long>(v) } : Array.Empty<Measurement<long>>();
            });
            Meter.CreateObservableGauge("db.size.bytes", () => GetDatabaseSizeBytes(DbSettings.Sqlite), "bytes");
            if (_outboxEnabled)
            {
                Meter.CreateObservableGauge("outbox.pending.count", () => GetPendingStatsCached().PendingCount);
                Meter.CreateObservableGauge("outbox.pending.oldest.age", () => GetPendingStatsCached().OldestPendingAgeSeconds, "s");
            }
            _dailyReports = new DailyReports(_notifier, Logger, _timeProvider, _outboxEnabled, _sendFailures, () => _users, () => _usersLoaded, GetGapUsers, UpdateDiscordBotConfig);
            ReloadUsers();
        }

        /// <summary>
        /// Starts the poll, daily and outbox loops. Called once from <c>ValorantApp.RunBotAsync</c>; the constructor does not
        /// start them, so tests can build the program and drive ticks themselves. Safe to call more than once.
        /// </summary>
        public void Start(TimeSpan? pollInitialDelay = null, TimeSpan? pollInterval = null, TimeSpan? stallLimit = null, Action? onStall = null)
        {
            lock (SendMessageTimerLock)
            {
                if (ScheduledMessageTimer != null || _disposed)
                {
                    return;
                }

                _dailyReports.CatchUpDue = true;
                _pollLoop.SetInterval(pollInterval);
                CancellationToken stopping = _stopping.Token;
                DateTime now = NowUtc;
                DateTime nextDaily = now + TimerUtils.TimeSpanUntilUTC(11, 0, 0, now);
                // Task.Run: with a zero delay the first tick would otherwise run inside this lock.
                ScheduledMessageTimer = Task.Run(() => _pollLoop.PollLoopAsync(pollInitialDelay ?? PollLoop.DefaultPollInitialDelay, stopping));
                DailyCheckTimer = Task.Run(() => DailyLoopAsync(nextDaily, stopping));
                if (_outboxEnabled)
                {
                    OutboxDispatcherTimer = Task.Run(() => OutboxLoopAsync(stopping));
                }

                _pollLoop.StartWatchdog(stallLimit, onStall);
            }
        }

        #region Globals

        private volatile ConcurrentDictionary<string, BaseValorantUser> _users = new();
        private readonly object _reloadLock = new();

        private const int UsersPerTick = 15;

        internal Action<IEnumerable<string>, DateTime, DateTime> PersistPollCursor = ValorantUsersExtension.UpdatePollCursor;

        private readonly SemaphoreSlim _tickGuard = new(1, 1);
        internal TimeSpan TickDeadline { get => _pollLoop.TickDeadline; set => _pollLoop.TickDeadline = value; }

        /// <summary>Time one rr_update attempt may spend on MMR calls, for all its players together. Settable for tests.</summary>
        internal TimeSpan RrUpdateMmrBudget { get => _rrUpdates.RrUpdateMmrBudget; set => _rrUpdates.RrUpdateMmrBudget = value; }

        // Cancelled on shutdown. Never disposed: a loop may still be reading its token, and it holds no timer.
        private readonly CancellationTokenSource _stopping = new();
        private Task? ScheduledMessageTimer, DailyCheckTimer, OutboxDispatcherTimer;
        private readonly object SendMessageTimerLock = new();

        private sealed record PendingStatsSnapshot(long MutationVersion, DateTime NowUtc, long StopwatchTicks, long PendingCount, double OldestPendingAgeSeconds);
        private PendingStatsSnapshot? _pendingStatsCache;
        private readonly object _pendingStatsLock = new();

        private PendingStatsSnapshot GetPendingStatsCached()
        {
            DateTime now = NowUtc;
            long version = OutboxExtension.MutationVersion;
            lock (_pendingStatsLock)
            {
                PendingStatsSnapshot? cached = _pendingStatsCache;
                if (cached != null
                    && cached.MutationVersion == version
                    && (cached.NowUtc == now || ((now - cached.NowUtc).Duration() < TimeSpan.FromMilliseconds(200) && Stopwatch.GetElapsedTime(cached.StopwatchTicks) < TimeSpan.FromMilliseconds(200))))
                {
                    return cached;
                }

                (long count, double oldestAge) = OutboxExtension.GetPendingStats(now);
                PendingStatsSnapshot fresh = new(version, now, Stopwatch.GetTimestamp(), count, oldestAge);
                _pendingStatsCache = fresh;
                return fresh;
            }
        }
        private static readonly TimeSpan DefaultOutboxPollInterval = TimeSpan.FromSeconds(5);

        private bool _disposed;

        private bool _dailyLastSuccessReadFailed;
        private bool _usersLoaded;
        private readonly DailyReports _dailyReports;

        internal static long GetDatabaseSizeBytes(string connectionString)
        {
            try
            {
                string dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
                if (string.IsNullOrWhiteSpace(dataSource) || dataSource == ":memory:")
                {
                    return 0;
                }

                long total = 0;
                foreach (string path in new[] { dataSource, dataSource + "-wal" })
                {
                    try
                    {
                        if (File.Exists(path))
                        {
                            total += new FileInfo(path).Length;
                        }
                    }
                    catch
                    {
                        // Ignore transient file access issues (e.g., WAL checkpointed mid-check).
                    }
                }

                return total;
            }
            catch
            {
                return 0;
            }
        }

        #endregion

        #region Methods

        #region Get

        public BaseValorantUser? GetValorantUser(string puuid)
        {
            if (_users.TryGetValue(puuid, out BaseValorantUser? valorantUser))
            {
                return valorantUser;
            }
            else
            {
                Logger.LogError($"Could not find Valorant user with PUUID: {puuid}");
                return null;
            }
        }

        public bool ContainsValorantUser(string puuid)
        {
            return _users.ContainsKey(puuid);
        }

        #endregion

        #region Delete users

        public async Task<bool> DeleteUser(string puuid)
        {
            BaseValorantUser? valorantUser = GetValorantUser(puuid);
            if (valorantUser == null)
            {
                return false;
            }

            valorantUser.DeleteUser();
            await ReloadFromDB();
            return true;
        }

        #endregion Delete users

        #region Reloads

        public Task ReloadFromDB()
        {
            ReloadUsers();
            return Task.CompletedTask;
        }

        private void ReloadUsers()
        {
            lock (_reloadLock)
            {
                try
                {
                    ValorantUsersExtension.ExpireDue(NowUtc);
                    List<ValorantUsers> allValorantUsers = ValorantUsersExtension.GetAllRows();
                    ConcurrentDictionary<string, BaseValorantUser> next = new();
                    foreach (ValorantUsers user in allValorantUsers.Where(user => user.Expires_at == null || user.Is_active))
                    {
                        next.TryAdd(user.Val_puuid, new BaseValorantUser(user, _henrikApi, Logger));
                    }
                    _users = next;
                    _usersLoaded = true;
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, ex.Message);
                }
            }
        }

        #endregion

        #region Check matches

        /// <summary>
        /// Runs one poll tick on demand (no timer involved). Exceptions propagate, unlike the timer wrapper.
        /// Used by tests.
        /// </summary>
        internal Task RunPollTickAsync(CancellationToken cancellationToken = default) => SendScheduledMessage(cancellationToken);

        internal void SetCounterTouchCallback(Action callback) => _touchExternalCounters = callback;

        internal void TouchCounters()
        {
            _matchesFound.Add(0);
            _pollFailures.Add(0);
            TouchPeriodicCounters();
        }

        private void TouchPeriodicCounters()
        {
            // Zero, so the series exists before the first failure, and stays alive past MetricsExpireAfter (1 day).
            _sendFailures.Add(0, new KeyValuePair<string, object?>("kind", "recap"));
            _sendFailures.Add(0, new KeyValuePair<string, object?>("kind", "daily"));
            if (_outboxEnabled)
            {
                _outboxSends.Add(0, new KeyValuePair<string, object?>("outcome", "sent"));
                _outboxSends.Add(0, new KeyValuePair<string, object?>("outcome", "retry"));
                _outboxSends.Add(0, new KeyValuePair<string, object?>("outcome", "dead"));
                _outboxSends.Add(0, new KeyValuePair<string, object?>("outcome", "skipped"));
            }

            _touchExternalCounters?.Invoke();
        }

        internal async Task SendScheduledMessage(CancellationToken cancellationToken)
        {
            if (!await _tickGuard.WaitAsync(0))
            {
                Logger.LogWarning("Poll tick skipped: previous tick is still running.");
                return;
            }

            try
            {
                long started = Stopwatch.GetTimestamp();
                _matchProcessor._tickPolled = _matchProcessor._tickMatches = _matchProcessor._tickFailed = 0;
                bool aborted = false;
                try
                {
                    await SendNewMatches(cancellationToken);
                }
                catch
                {
                    aborted = true;
                    throw;
                }
                finally
                {
                    _tickDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
                    _matchesFound.Add(_matchProcessor._tickMatches);
                    _pollFailures.Add(_matchProcessor._tickFailed);
                    TouchPeriodicCounters();
                    // The digest counts ticks by this line (tools/digest/digest.py).
                    Logger.LogInformation($"Poll tick finished in {Stopwatch.GetElapsedTime(started).TotalSeconds:0.0}s: {_matchProcessor._tickPolled} players polled, {_matchProcessor._tickMatches} new matches, {_matchProcessor._tickFailed} failed.{(aborted ? " Aborted." : "")}");
                }
            }
            finally
            {
                _tickGuard.Release();
            }
        }

        private async Task SendNewMatches(CancellationToken cancellationToken)
        {
            if (_users.Values.Any(user => user.UserInfo.Expires_at <= NowUtc))
                ReloadUsers();

            List<ValorantUsers> gaps = GetGapUsers();
            if (gaps.Count > 0)
            {
                _dailyReports.CatchUpDue = true;
                try { await _matchProcessor.BackfillAsync(gaps.Take(UsersPerTick), cancellationToken); }
                finally { _matchProcessor.SilentBefore = NowUtc; }
                return;
            }
            if (_dailyReports.CatchUpDue && _outboxEnabled && _usersLoaded)
            {
                try { await _dailyReports.CatchUpReportsAsync(cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex) { Logger.LogWarning("Report catch-up failed ({ErrorType}).", ex.GetType().Name); }
            }

            await _matchProcessor.SendNewMatches(cancellationToken);
        }

        public Task<ConcurrentDictionary<string, BaseValorantMatch>> UpdateMatchQueueUsers(CancellationToken cancellationToken = default) => _matchProcessor.UpdateMatchQueueUsers(cancellationToken);

        private List<ValorantUsers> GetGapUsers() => ValorantUsersExtension.GetAllRows()
            .Where(u => u.Is_active && u.Last_polled_at.HasValue && u.Last_polled_at.Value < NowUtc.AddMinutes(-15))
            .OrderBy(u => u.Last_polled_at).ToList();

        #endregion Check Matches

        #region Check users

        /// <summary>
        /// Updates and send a message to all valorant users if their currentTier changed.
        /// TODO: refactor this to use the setupReport function.
        /// </summary>
        /// <param name="matches"></param>
        /// <param name="channel"></param>
        public async Task<bool> UpdateCurrentTierAllUsers(IReadOnlyCollection<BaseValorantMatch> matches)
        {
            if (matches == null || matches.Count == 0)
            {
                return false;
            }

            foreach (BaseValorantMatch match in matches)
            {
                BaseValorantUser? valorantUser = GetValorantUser(match.UserInfo.Val_puuid);
                if (valorantUser == null)
                {
                    Logger.LogError($"{nameof(UpdateCurrentTierAllUsers)}: Could not find Valorant User {match.UserInfo.Val_username}#{match.UserInfo.Val_tagname}");
                    continue;
                }

                Logger.LogInformation($"{nameof(UpdateCurrentTierAllUsers)}: Valorant user {valorantUser.UserInfo.Val_username}#{valorantUser.UserInfo.Val_tagname} current tier = {valorantUser.CurrentTier ?? 0}, new tier = {match.MatchStats.New_Tier ?? 0}");

                if (valorantUser.UpdateCurrentTier(match.MatchStats, match.Matches, out int previousTier))
                {
                    await SendOrEnqueueRankChangeAsync(match.Matches, match.MatchStats, valorantUser, previousTier, valorantUser.CurrentTier ?? 0);
                }
            }

            return true;
        }

        internal static string RankChangeKey(string matchId, string puuid, ulong channelId) => $"rank_change:{matchId}:{puuid}:{channelId}";

        private async Task SendOrEnqueueRankChangeAsync(Matches match, MatchStats stats, BaseValorantUser valorantUser, int previousTier, int currentTier)
        {
            EpisodeActInfos? currentAct = EpisodeActExtension.GetEpisodeActInfosForDate(NowUtc);
            if (currentAct == null)
            {
                Logger.LogWarning($"{nameof(UpdateCurrentTierAllUsers)}: no act in the table for {NowUtc:O}; add the new year's acts to EpisodeActInfos.cs");
            }
            IEnumerable<BaseValorantMatch> seasonMatchStats = currentAct == null ? Enumerable.Empty<BaseValorantMatch>() : valorantUser.GetBaseValorantMatchBySeason(currentAct);
            (string userUpdated, EmbedBuilder embed) = _recapEmbeds.BuildRankChangeEmbed(valorantUser.UserInfo, previousTier, currentTier, seasonMatchStats);

            OutboxEmbedPayload rankPayload = OutboxEmbedPayload.FromEmbedBuilder(userUpdated, embed);
            rankPayload.Fields[0].DiscordUserId = valorantUser.UserInfo.Disc_id;
            IReadOnlySet<ulong> channelIds = valorantUser.ChannelIds;
            if (_outboxEnabled)
            {
                string nowIso = OutboxExtension.FormatUtc(NowUtc);
                string payloadJson = rankPayload.ToJson();
                List<Outbox> rankRows = channelIds.Select(channelId => new Outbox(
                    kind: Outbox.KindRankChange,
                    target_channel_id: channelId,
                    payload_json: payloadJson,
                    dedupe_key: RankChangeKey(match.Match_Id, valorantUser.UserInfo.Val_puuid, channelId),
                    status: Outbox.StatusPending,
                    attempts: 0,
                    next_attempt_at: nowIso,
                    last_error: null,
                    created_at: nowIso,
                    sent_at: null)).ToList();
                if (rankRows.Count > 0)
                {
                    OutboxExtension.InsertRows(rankRows);
                }
            }
            else
            {
                foreach (ulong channelId in channelIds)
                {
                    OutboxEmbedPayload? filtered = await rankPayload.FilterDepartedAsync(channelId, _notifier);
                    if (filtered != null) await _notifier.SendEmbedAsync(channelId, filtered.Text, filtered.ToEmbedBuilder());
                }
            }
        }

        #endregion Check users

        #region Daily Check

        private async Task DailyLoopAsync(DateTime nextRunUtc, CancellationToken cancellationToken)
        {
            try
            {
                while (true)
                {
                    // A loop, as a delay can wake slightly early. One clock read per pass: a second one could make the delay negative.
                    for (TimeSpan wait = nextRunUtc - NowUtc; wait > TimeSpan.Zero; wait = nextRunUtc - NowUtc)
                    {
                        await Task.Delay(wait, cancellationToken);
                    }

                    await RunDailyStatusTimer();
                    nextRunUtc = TimerUtils.NextDailyRunUtc(NowUtc, nextRunUtc);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Shutting down.
            }
        }

        /// <summary>
        /// Daily status timer function. Reports are sent only by the `daily-report` CronJob.
        /// </summary>
        private async Task RunDailyStatusTimer()
        {
            Logger.LogInformation($"Starting {nameof(RunDailyStatusTimer)}");
            try
            {
                await UpdateDiscordBotConfig();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, $"Error: {nameof(RunDailyStatusTimer)} - {ex.Message}");
            }
        }

        /// <summary>
        /// Runs what happens at 11:00 UTC in one process: the CronJob's reports (posted directly if the outbox is off)
        /// plus the bot's status update. The bot never calls this; used by the test-mode <c>daily</c> command for replays and tests.
        /// </summary>
        internal Task RunDailyCheckAsync() => _dailyReports.RunDailyCheckAsync();

        internal Task<int> RunDailyReportJobAsync() => _dailyReports.RunDailyReportJobAsync();

        internal Task<int> SendDevReport(int days, bool actReport = false) => _dailyReports.SendDevReport(days, actReport);

        /// <summary>
        /// Update discord config.
        /// This should contain any statuses of the bot that are variable.
        /// </summary>
        /// <returns></returns>
        public async Task UpdateDiscordBotConfig()
        {
            int serverCount = _notifier.GuildCount;
            int matchesFound = MatchStatsExtension.MatchTotalCount();
            await _notifier.SetStatusAsync($"Matches Found {matchesFound} | {serverCount} Server{(serverCount == 1 ? string.Empty : "s")}");
        }

        #endregion Daily Check

        #region Timer Utils

        /// <summary>For the /healthz probe (#257). See <see cref="PollLoop.IsPollHealthy"/>.</summary>
        public bool IsPollHealthy(TimeSpan? limit = null) => _pollLoop.IsPollHealthy(limit);

        /// <summary>Runs one outbox dispatch pass on demand. Used by tests.</summary>
        internal Task<int> RunOutboxDispatchAsync(CancellationToken cancellationToken = default) => _outboxDispatcher.DispatchDueAsync(cancellationToken);

        private async Task OutboxLoopAsync(CancellationToken cancellationToken)
        {
            try
            {
                using PeriodicTimer timer = new(DefaultOutboxPollInterval);
                while (await timer.WaitForNextTickAsync(cancellationToken))
                {
                    await SendOutboxTimer(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Shutting down.
            }
        }

        private async Task SendOutboxTimer(CancellationToken cancellationToken)
        {
            try
            {
                await _outboxDispatcher.DispatchDueAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, $"Error: {nameof(SendOutboxTimer)} - {ex.Message}");
            }
        }

        /// <summary>
        /// Graceful shutdown: cancels the HenrikDev calls and waits for running work, so stored matches still get their recap.
        /// Gives up after <paramref name="timeout"/>.
        /// </summary>
        public async Task StopAsync(TimeSpan timeout)
        {
            Task[] loops;
            lock (SendMessageTimerLock)
            {
                loops = new[] { ScheduledMessageTimer, DailyCheckTimer, OutboxDispatcherTimer }.OfType<Task>().ToArray();
            }

            // The watchdog must not exit the process during the wait below.
            _pollLoop.StopWatchdog();
            await _stopping.CancelAsync();
            try
            {
                await Task.WhenAll(loops).WaitAsync(timeout);
                Logger.LogInformation("Shutdown: all running work finished.");
            }
            catch (TimeoutException)
            {
                Logger.LogWarning($"Shutdown: work was still running after {timeout.TotalSeconds:0}s, exiting anyway.");
            }
        }

        /// <summary>
        /// Stops the loops without waiting for them (production shuts down through <see cref="StopAsync"/>).
        /// <see cref="Start"/> does nothing afterwards.
        /// </summary>
        public void Dispose()
        {
            _stopping.Cancel();
            lock (SendMessageTimerLock)
            {
                _disposed = true;
                _pollLoop.StopWatchdog();
                Meter.Dispose();
                ScheduledMessageTimer = DailyCheckTimer = OutboxDispatcherTimer = null;
            }

            GC.SuppressFinalize(this);
        }

        #endregion Timer Utils

        #endregion
    }
}
